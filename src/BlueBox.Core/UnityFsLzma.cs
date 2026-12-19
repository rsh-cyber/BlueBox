using System.Buffers.Binary;

namespace BlueBox.Core;

// UnityFS stores the five LZMA1 properties bytes followed by the range stream.
// The decoded length comes from the bundle table. See the 7-Zip LZMA SDK specification.
internal static class UnityFsLzma
{
    internal const int MinimumBlockBytes=10;

    internal static byte[] Decode(ReadOnlySpan<byte> input,int length,CancellationToken token)
    {
        if(input.Length<MinimumBlockBytes)throw Bad("属性或数据流被截断。");
        byte[] output=new byte[length];
        var decoder=new RangeDecoder(input[5..]);
        DecodeBlock(input[..5],ref decoder,length,0,output,null,token);
        return output;
    }

    internal static void DecodeSlice(Stream input,long length,long offset,Span<byte> output,CancellationToken token)=>
        DecodeStream(input,length,offset,output,null,token);

    internal static void DecodeTo(Stream input,long length,Stream destination,CancellationToken token)=>
        DecodeStream(input,length,0,Span<byte>.Empty,destination,token);

    private static void DecodeStream(Stream input,long length,long offset,Span<byte> output,Stream? destination,CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        long packedLength=input.Length;
        if(packedLength<MinimumBlockBytes)throw Bad("属性或数据流被截断。");
        Span<byte> properties=stackalloc byte[5];
        input.ReadExactly(properties);
        var decoder=new RangeDecoder(input,packedLength-5);
        DecodeBlock(properties,ref decoder,length,offset,output,destination,token);
    }

    internal static void DecodePackedTo(Stream input,long packedLength,ReadOnlySpan<byte> properties,long length,
        Stream destination,CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if(packedLength<5 || properties.Length!=5)throw Bad("属性或数据流被截断。");
        var decoder=new RangeDecoder(input,packedLength);
        DecodeBlock(properties,ref decoder,length,0,Span<byte>.Empty,destination,token);
    }

    // LZMA2 restarts the range coder for each compressed chunk. Dictionary and model resets are independent.
    // Chunk controls follow the LZMA SDK, C/Lzma2Dec.c (Igor Pavlov, public domain).
    internal static void DecodeLzma2To(Stream input,long packedLength,byte dictionaryProperty,long length,
        Stream destination,CancellationToken token)
    {
        if(dictionaryProperty>40 || length<0)throw Bad("LZMA2 字典属性无效。");
        uint dictionary=dictionaryProperty==40?uint.MaxValue:(2u|(uint)(dictionaryProperty&1))<<(dictionaryProperty/2+11);
        var window=new OutputWindow(Span<byte>.Empty,0,length,dictionary,destination);
        var models=new DecoderModels();
        int minimumControl=0xE0;
        Span<byte> raw=stackalloc byte[8192];
        long remaining=packedLength;
        while(true)
        {
            token.ThrowIfCancellationRequested();
            int control=ReadPackedByte(input,ref remaining);
            if(control==0)
            {
                if(remaining!=0 || window.Position!=length)throw Bad("LZMA2 结束标记与声明长度不符。");
                window.Flush();
                return;
            }
            bool compressed=control>=0x80;
            if(compressed)
            {
                if(control<minimumControl)throw Bad("LZMA2 未初始化字典、状态或属性。");
                minimumControl=0;
                if(control>=0xE0)window.ResetDictionary();
            }
            else if(control==1)
            {
                window.ResetDictionary();
                minimumControl=0xC0;
            }
            else if(control!=2 || minimumControl==0xE0)
                throw Bad("LZMA2 未压缩区块的控制字无效。");

            int expandedSize=ReadPackedU16(input,ref remaining)+1;
            if(compressed)expandedSize+=(control&0x1F)<<16;
            if(expandedSize>length-window.Position)throw Bad("LZMA2 区块超出声明的展开长度。");
            if(!compressed)
            {
                if(expandedSize>remaining)throw Bad("LZMA2 未压缩区块被截断。");
                remaining-=expandedSize;
                while(expandedSize>0)
                {
                    int count=Math.Min(raw.Length,expandedSize);
                    input.ReadExactly(raw[..count]);
                    foreach(byte value in raw[..count])window.Push(value);
                    expandedSize-=count;
                }
                continue;
            }

            int packedSize=ReadPackedU16(input,ref remaining)+1;
            if(control>=0xC0)
            {
                int property=ReadPackedByte(input,ref remaining);
                if(property>=225 || property%9+property/9%5>4)throw Bad("LZMA2 区块属性无效。");
                models.Reset(property);
            }
            else if(control>=0xA0)models.Reset(models.Property);

            if(packedSize<5 || packedSize>remaining)throw Bad("LZMA2 压缩区块被截断。");
            remaining-=packedSize;
            var decoder=new RangeDecoder(input,packedSize);
            long stop=window.Position+expandedSize;
            DecodeChunk(ref window,decoder,models,stop,stop,allowsEndMarker:false,token);
        }
    }

    private static int ReadPackedByte(Stream input,ref long remaining)
    {
        if(remaining<=0)throw Bad("LZMA2 数据被截断。");
        int value=input.ReadByte();
        if(value<0)throw Bad("LZMA2 数据被截断。");
        remaining--;
        return value;
    }

    private static int ReadPackedU16(Stream input,ref long remaining) =>
        (ReadPackedByte(input,ref remaining)<<8)|ReadPackedByte(input,ref remaining);

    private static void DecodeBlock(scoped ReadOnlySpan<byte> properties,ref RangeDecoder decoder,long length,long offset,
        scoped Span<byte> output,Stream? destination,CancellationToken token)
    {
        if(properties[0]>=225)throw Bad("属性无效。");
        if(offset<0 || offset>length || output.Length>length-offset)throw Bad("切片超出展开范围。");
        uint dictionary=Math.Max(4096u,BinaryPrimitives.ReadUInt32LittleEndian(properties[1..]));
        long stop=destination==null?offset+output.Length:length;
        var window=new OutputWindow(output,offset,stop,dictionary,destination);
        var models=new DecoderModels();
        models.Reset(properties[0]);
        DecodeChunk(ref window,decoder,models,length,stop,allowsEndMarker:true,token);
        window.Flush();
    }

    private static void DecodeChunk(scoped ref OutputWindow window,scoped RangeDecoder decoder,DecoderModels models,
        long length,long stop,bool allowsEndMarker,CancellationToken token)
    {
        long nextCancellation=0;

        while(true)
        {
            long at=window.Position;
            if(at>=nextCancellation)
            {
                token.ThrowIfCancellationRequested();
                nextCancellation=at+65536;
            }
            if(at==stop && (stop<length || decoder.Finished))break;
            if(at==stop && !allowsEndMarker)throw Bad("LZMA2 区块结束状态与声明长度不符。");

            long contextPosition=window.DictionaryPosition;
            int matchPosition=(int)(contextPosition&(models.MatchPositions-1));
            int matchIndex=models.State*models.MatchPositions+matchPosition;
            if(decoder.Bit(models.Matches,matchIndex)==0)
            {
                if(at==stop)throw Bad("数据流超出声明的展开长度。");
                int context=((int)(contextPosition&models.PositionMask)<<models.LiteralBits)+(window.Previous>>(8-models.LiteralBits));
                int model=768*context;
                int node=1;
                if(models.State>=7)
                {
                    int matchByte=window.Back(models.Distance);
                    for(int shift=7;shift>=0;shift--)
                    {
                        int matchBit=(matchByte>>shift)&1;
                        int bit=decoder.Bit(models.Literals,model+((1+matchBit)<<8)+node);
                        node=(node<<1)|bit;
                        if(bit!=matchBit)break;
                    }
                }
                while(node<256)node=(node<<1)|decoder.Bit(models.Literals,model+node);
                window.Push((byte)(node-256));
                models.State=models.State<4?0:models.State<10?models.State-3:models.State-6;
                continue;
            }

            int count;
            if(decoder.Bit(models.Repeats,models.State)==0)
            {
                int lengthCode=models.MatchLengths.Read(ref decoder,matchPosition);
                int slot=decoder.Tree(models.DistanceSlots,64*Math.Min(lengthCode,3),6);
                (models.Previous3,models.Previous2,models.Previous1)=(models.Previous2,models.Previous1,models.Distance);
                models.Distance=ReadDistance(ref decoder,slot,models.NearDistances,models.DistanceAlignment);
                if(models.Distance==uint.MaxValue)
                {
                    if(!allowsEndMarker || at!=length || !decoder.Finished)throw Bad("结束标记与声明长度不符。");
                    break;
                }
                count=lengthCode+2;
                models.State=models.State<7?7:10;
            }
            else
            {
                bool mostRecent=decoder.Bit(models.RepeatZero,models.State)==0;
                if(mostRecent && decoder.Bit(models.ShortRepeats,matchIndex)==0)
                {
                    count=1;
                    models.State=models.State<7?9:11;
                }
                else
                {
                    if(!mostRecent)
                    {
                        uint selected=models.Previous1;
                        if(decoder.Bit(models.RepeatOne,models.State)!=0)
                        {
                            selected=models.Previous2;
                            if(decoder.Bit(models.RepeatTwo,models.State)!=0)(selected,models.Previous3)=(models.Previous3,models.Previous2);
                            models.Previous2=models.Previous1;
                        }
                        (models.Previous1,models.Distance)=(models.Distance,selected);
                    }
                    count=models.RepeatLengths.Read(ref decoder,matchPosition)+2;
                    models.State=models.State<7?8:11;
                }
            }
            if(count>length-at)throw Bad("回溯超出声明的展开长度。");
            window.Copy(models.Distance,(int)Math.Min(count,stop-at));
        }
    }

    private static uint ReadDistance(ref RangeDecoder decoder,int slot,ushort[] near,ushort[] align)
    {
        if(slot<4)return (uint)slot;
        int extra=(slot>>1)-1;
        uint distance=(uint)(2|(slot&1))<<extra;
        if(slot<14)return distance+decoder.ReversedTree(near,(int)distance-slot-1,extra);
        return distance+(decoder.Direct(extra-4)<<4)+decoder.ReversedTree(align,0,4);
    }

    private sealed class DecoderModels
    {
        internal int Property { get; private set; }
        internal int LiteralBits { get; private set; }
        internal int PositionMask { get; private set; }
        internal int MatchPositions { get; private set; }
        internal ushort[] Literals { get; private set; }=[];
        internal readonly ushort[] Matches=new ushort[12*16],ShortRepeats=new ushort[12*16];
        internal readonly ushort[] Repeats=new ushort[12],RepeatZero=new ushort[12],RepeatOne=new ushort[12],RepeatTwo=new ushort[12];
        internal readonly ushort[] DistanceSlots=new ushort[4*64],NearDistances=new ushort[114],DistanceAlignment=new ushort[16];
        internal readonly MatchLength MatchLengths=new(),RepeatLengths=new();
        internal int State;
        internal uint Distance,Previous1,Previous2,Previous3;

        internal void Reset(int property)
        {
            Property=property;
            LiteralBits=property%9;
            int positionBits=property/9%5;
            PositionMask=(1<<positionBits)-1;
            MatchPositions=1<<(property/45);
            int literalCount=768<<(LiteralBits+positionBits);
            if(Literals.Length<literalCount)Literals=new ushort[literalCount];
            Literals.AsSpan(0,literalCount).Fill(1024);
            Matches.AsSpan(0,12*MatchPositions).Fill(1024);
            ShortRepeats.AsSpan(0,12*MatchPositions).Fill(1024);
            Array.Fill(Repeats,(ushort)1024);
            Array.Fill(RepeatZero,(ushort)1024);
            Array.Fill(RepeatOne,(ushort)1024);
            Array.Fill(RepeatTwo,(ushort)1024);
            Array.Fill(DistanceSlots,(ushort)1024);
            Array.Fill(NearDistances,(ushort)1024);
            Array.Fill(DistanceAlignment,(ushort)1024);
            MatchLengths.Reset(MatchPositions);
            RepeatLengths.Reset(MatchPositions);
            State=0;
            Distance=Previous1=Previous2=Previous3=0;
        }
    }

    private sealed class MatchLength
    {
        private readonly ushort[] choice=new ushort[2];
        private readonly ushort[] low=new ushort[8*16],mid=new ushort[8*16],high=new ushort[256];

        internal void Reset(int positions)
        {
            Array.Fill(choice,(ushort)1024);
            low.AsSpan(0,8*positions).Fill(1024);
            mid.AsSpan(0,8*positions).Fill(1024);
            Array.Fill(high,(ushort)1024);
        }

        internal int Read(ref RangeDecoder decoder,int position)
        {
            if(decoder.Bit(choice,0)==0)return decoder.Tree(low,8*position,3);
            if(decoder.Bit(choice,1)==0)return 8+decoder.Tree(mid,8*position,3);
            return 16+decoder.Tree(high,0,8);
        }
    }

    internal ref struct RangeDecoder
    {
        private readonly ReadOnlySpan<byte> bytes;
        private readonly Stream? stream;
        private readonly long size;
        private long at;
        private uint range=uint.MaxValue;
        private uint code;

        internal RangeDecoder(ReadOnlySpan<byte> bytes)
        {
            this.bytes=bytes;
            size=bytes.Length;
            Initialize();
        }

        internal RangeDecoder(Stream stream,long size)
        {
            this.stream=stream;
            this.size=size;
            Initialize();
        }

        internal readonly bool Finished=>at==size && code==0;

        private void Initialize()
        {
            if(ReadByte()!=0)throw Bad("数据流起始值无效。");
            for(int i=0;i<4;i++)code=(code<<8)|ReadByte();
            if(code==range)throw Bad("数据流起始值无效。");
        }

        internal int Bit(ushort[] models,int index)
        {
            uint probability=models[index];
            uint boundary=(range>>11)*probability;
            int bit;
            if(code<boundary)
            {
                range=boundary;
                models[index]=(ushort)(probability+((2048-probability)>>5));
                bit=0;
            }
            else
            {
                range-=boundary;
                code-=boundary;
                models[index]=(ushort)(probability-(probability>>5));
                bit=1;
            }
            Normalize();
            return bit;
        }

        internal int Tree(ushort[] models,int start,int count)
        {
            int node=1;
            for(int i=0;i<count;i++)node=(node<<1)|Bit(models,start+node);
            return node-(1<<count);
        }

        internal uint ReversedTree(ushort[] models,int start,int count)
        {
            int node=1;
            uint value=0;
            for(int i=0;i<count;i++)
            {
                int bit=Bit(models,start+node);
                node=(node<<1)|bit;
                value|=(uint)bit<<i;
            }
            return value;
        }

        internal uint Direct(int count)
        {
            uint value=0;
            for(int i=0;i<count;i++)
            {
                range>>=1;
                value<<=1;
                if(code>=range)
                {
                    code-=range;
                    value|=1;
                }
                if(code>=range)throw Bad("区间编码超出范围。");
                Normalize();
            }
            return value;
        }

        private void Normalize()
        {
            if(range>=1<<24)return;
            range<<=8;
            code=(code<<8)|ReadByte();
        }

        private byte ReadByte()
        {
            if(at==size)throw Bad("区间编码被截断。");
            int value=stream==null?bytes[(int)at]:stream.ReadByte();
            if(value<0)throw Bad("区间编码被截断。");
            at++;
            return (byte)value;
        }
    }

    private ref struct OutputWindow
    {
        private const int OutputChunkBytes=65536;
        private readonly Span<byte> output;
        private readonly long offset;
        private readonly uint dictionary;
        private readonly byte[]? history;
        private readonly Stream? destination;
        private int head;
        private int written;
        private long dictionaryStart;
        internal long Position{get;private set;}
        internal readonly long DictionaryPosition=>Position-dictionaryStart;
        internal readonly byte Previous=>DictionaryPosition==0?(byte)0:Back(0);

        internal void ResetDictionary()=>dictionaryStart=Position;

        internal OutputWindow(Span<byte> output,long offset,long stop,uint dictionary,Stream? destination)
        {
            this.output=output;
            this.offset=offset;
            this.dictionary=dictionary;
            this.destination=destination;
            if(offset!=0 || destination!=null)history=new byte[(int)Math.Min(Math.Min(dictionary,LegacyCompression.MaxOutput),stop)];
        }

        internal readonly byte Back(uint distance)
        {
            int delta=GetDistance(distance);
            if(history==null)return output[(int)Position-delta];
            int index=head-delta;
            return history[index<0?index+history.Length:index];
        }

        internal void Push(byte value)
        {
            if(history!=null)
            {
                history[head++]=value;
                if(destination!=null && (head-written==OutputChunkBytes || head==history.Length))Flush();
                if(head==history.Length)
                {
                    head=0;
                    written=0;
                }
            }
            if(destination==null && Position>=offset)output[(int)(Position-offset)]=value;
            Position++;
        }

        internal void Copy(uint distance,int count)
        {
            int delta=GetDistance(distance);
            if(history==null)
            {
                int at=(int)Position;
                int from=at-delta;
                for(int i=0;i<count;i++)output[at+i]=output[from+i];
                Position+=count;
                return;
            }
            int read=head-delta;
            if(read<0)read+=history.Length;
            for(int i=0;i<count;i++)
            {
                Push(history[read++]);
                if(read==history.Length)read=0;
            }
        }

        private readonly int GetDistance(uint distance)
        {
            if(distance>=DictionaryPosition || distance>=dictionary || (history!=null && distance>=history.Length))
                throw Bad("回溯位置超出字典范围。");
            return (int)distance+1;
        }

        internal void Flush()
        {
            if(destination==null || written==head)return;
            destination.Write(history.AsSpan(written,head-written));
            written=head;
        }
    }

    private static InvalidDataException Bad(string message)=>new("LZMA "+message);
}
