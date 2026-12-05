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

    private static void DecodeBlock(scoped ReadOnlySpan<byte> properties,ref RangeDecoder decoder,long length,long offset,
        scoped Span<byte> output,Stream? destination,CancellationToken token)
    {
        if(properties[0]>=225)throw Bad("属性无效。");
        if(offset<0 || offset>length || output.Length>length-offset)throw Bad("切片超出展开范围。");
        int literalBits=properties[0]%9,positionBits=properties[0]/9%5,matchPositionBits=properties[0]/45;
        int positionMask=(1<<positionBits)-1,matchPositions=1<<matchPositionBits;
        uint dictionary=Math.Max(4096u,BinaryPrimitives.ReadUInt32LittleEndian(properties[1..]));
        long stop=destination==null?offset+output.Length:length;
        var window=new OutputWindow(output,offset,stop,dictionary,destination);

        ushort[] literals=Probabilities(768<<(literalBits+positionBits));
        ushort[] matches=Probabilities(12*matchPositions),shortRepeats=Probabilities(12*matchPositions);
        ushort[] repeats=Probabilities(12),repeatZero=Probabilities(12),repeatOne=Probabilities(12),repeatTwo=Probabilities(12);
        ushort[] distanceSlots=Probabilities(4*64),nearDistances=Probabilities(114),distanceAlignment=Probabilities(16);
        var matchLengths=new MatchLength(matchPositions);
        var repeatLengths=new MatchLength(matchPositions);
        int state=0;
        uint distance=0,previous1=0,previous2=0,previous3=0;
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

            int matchPosition=(int)(at&(matchPositions-1));
            int matchIndex=state*matchPositions+matchPosition;
            if(decoder.Bit(matches,matchIndex)==0)
            {
                if(at==stop)throw Bad("数据流超出声明的展开长度。");
                int context=((int)(at&positionMask)<<literalBits)+(window.Previous>>(8-literalBits));
                int model=768*context;
                int node=1;
                if(state>=7)
                {
                    int matchByte=window.Back(distance);
                    for(int shift=7;shift>=0;shift--)
                    {
                        int matchBit=(matchByte>>shift)&1;
                        int bit=decoder.Bit(literals,model+((1+matchBit)<<8)+node);
                        node=(node<<1)|bit;
                        if(bit!=matchBit)break;
                    }
                }
                while(node<256)node=(node<<1)|decoder.Bit(literals,model+node);
                window.Push((byte)(node-256));
                state=state<4?0:state<10?state-3:state-6;
                continue;
            }

            int count;
            if(decoder.Bit(repeats,state)==0)
            {
                int lengthCode=matchLengths.Read(ref decoder,matchPosition);
                int slot=decoder.Tree(distanceSlots,64*Math.Min(lengthCode,3),6);
                (previous3,previous2,previous1)=(previous2,previous1,distance);
                distance=ReadDistance(ref decoder,slot,nearDistances,distanceAlignment);
                if(distance==uint.MaxValue)
                {
                    if(at!=length || !decoder.Finished)throw Bad("结束标记与声明长度不符。");
                    break;
                }
                count=lengthCode+2;
                state=state<7?7:10;
            }
            else
            {
                bool mostRecent=decoder.Bit(repeatZero,state)==0;
                if(mostRecent && decoder.Bit(shortRepeats,matchIndex)==0)
                {
                    count=1;
                    state=state<7?9:11;
                }
                else
                {
                    if(!mostRecent)
                    {
                        uint selected=previous1;
                        if(decoder.Bit(repeatOne,state)!=0)
                        {
                            selected=previous2;
                            if(decoder.Bit(repeatTwo,state)!=0)(selected,previous3)=(previous3,previous2);
                            previous2=previous1;
                        }
                        (previous1,distance)=(distance,selected);
                    }
                    count=repeatLengths.Read(ref decoder,matchPosition)+2;
                    state=state<7?8:11;
                }
            }
            if(count>length-at)throw Bad("回溯超出声明的展开长度。");
            window.Copy(distance,(int)Math.Min(count,stop-at));
        }
        window.Flush();
    }

    private static uint ReadDistance(ref RangeDecoder decoder,int slot,ushort[] near,ushort[] align)
    {
        if(slot<4)return (uint)slot;
        int extra=(slot>>1)-1;
        uint distance=(uint)(2|(slot&1))<<extra;
        if(slot<14)return distance+decoder.ReversedTree(near,(int)distance-slot-1,extra);
        return distance+(decoder.Direct(extra-4)<<4)+decoder.ReversedTree(align,0,4);
    }

    private static ushort[] Probabilities(int count)
    {
        var result=new ushort[count];
        Array.Fill(result,(ushort)1024);
        return result;
    }

    private sealed class MatchLength(int positions)
    {
        private readonly ushort[] choice=Probabilities(2);
        private readonly ushort[] low=Probabilities(8*positions),mid=Probabilities(8*positions),high=Probabilities(256);

        internal int Read(ref RangeDecoder decoder,int position)
        {
            if(decoder.Bit(choice,0)==0)return decoder.Tree(low,8*position,3);
            if(decoder.Bit(choice,1)==0)return 8+decoder.Tree(mid,8*position,3);
            return 16+decoder.Tree(high,0,8);
        }
    }

    private ref struct RangeDecoder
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
        internal long Position{get;private set;}
        internal readonly byte Previous=>Position==0?(byte)0:Back(0);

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
            if(distance>=Position || distance>=dictionary || (history!=null && distance>=history.Length))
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

    private static InvalidDataException Bad(string message)=>new("UnityFS LZMA "+message);
}
