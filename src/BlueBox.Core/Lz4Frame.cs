using System.Buffers.Binary;
using System.Numerics;

namespace BlueBox.Core;

internal static class Lz4Frame
{
    private const uint Marker=0x184d2204;
    internal static bool HasMarker(ReadOnlySpan<byte> head) => head.Length>=4 && U32(head)==Marker;

    internal static byte[] Decode(ReadOnlySpan<byte> input,int limit,CancellationToken token)
    {
        if(input.Length<11 || !HasMarker(input))throw Bad("帧标记不符。");
        int flags=input[4],sizeCode=input[5]>>4;
        if((flags&0xc2)!=0x40 || (input[5]&0x8f)!=0 || sizeCode is <4 or >7)
            throw Bad("帧版本或分块标志待支持。");
        if((flags&1)!=0)throw Bad("需要外部字典。");
        int blockSize=1<<(8+2*sizeCode);
        bool independent=(flags&32)!=0;
        bool blockChecksum=(flags&16)!=0;
        bool contentChecksum=(flags&4)!=0;
        int p=6,declared=-1;
        if((flags&8)!=0)
        {
            if(input.Length-p<9)throw Bad("内容长度字段被截断。");
            ulong length=BinaryPrimitives.ReadUInt64LittleEndian(input[p..]);
            if(length>(ulong)limit)throw Bad("展开长度超出上限。");
            declared=(int)length;
            p+=8;
        }
        if(input[p]!=(byte)(Hash32(input.Slice(4,p-4))>>8))throw Bad("帧头校验不符。");
        p++;

        byte[] output=declared>=0?new byte[declared]:[];
        int written=0;
        while(true)
        {
            token.ThrowIfCancellationRequested();
            uint word=Word(input,ref p);
            if(word==0)break;
            bool stored=(word&0x80000000)!=0;
            int length=(int)(word&0x7fffffff);
            if(length>blockSize || length>input.Length-p)throw Bad("分块长度越界。");
            var block=input.Slice(p,length);
            p+=length;
            if(blockChecksum && Word(input,ref p)!=Hash32(block))throw Bad("分块校验不符。");
            int cap=Math.Min(stored?length:blockSize,(declared>=0?declared:limit)-written);
            if(stored && cap!=length)throw Bad("原始分块超出展开范围。");
            if(output.Length-written<cap)
            {
                int capacity=Math.Max(written+cap,Math.Min(limit,output.Length*2));
                Array.Resize(ref output,capacity);
            }
            if(stored)
            {
                block.CopyTo(output.AsSpan(written,cap));
                written+=length;
            }
            else written=ExpandBlock(block,ref output,written,written+cap,independent?written:0,token);
        }
        if(declared>=0 && written!=declared)throw Bad("实际内容长度与帧头不符。");
        if(contentChecksum && Word(input,ref p)!=Hash32(output.AsSpan(0,written)))
            throw Bad("内容校验不符。");
        if(p!=input.Length)throw Bad("帧末还有未解析内容。");
        if(output.Length!=written)Array.Resize(ref output,written);
        return output;
    }

    internal static byte[] DecodeBlock(ReadOnlySpan<byte> input,int length,CancellationToken token,
                                       ReadOnlySpan<byte> dictionary=default)
    {
        if(length<=0 || length>LegacyCompression.MaxOutput)throw Bad("分块展开长度超出范围。");
        if(dictionary.Length>65535)throw Bad("引用字典超出范围。");
        int end=length+dictionary.Length;
        var result=new byte[end];
        dictionary.CopyTo(result);
        if(ExpandBlock(input,ref result,dictionary.Length,end,0,token)!=end)throw Bad("分块展开长度与目录不符。");
        return dictionary.IsEmpty?result:result[dictionary.Length..];
    }

    internal static int ExpandBlock(ReadOnlySpan<byte> source,ref byte[] output,int written,int end,int windowStart,CancellationToken token)
    {
        int p=0,start=written,lastMatch=-1;
        while(p<source.Length)
        {
            token.ThrowIfCancellationRequested();
            int tag=source[p++];
            int literal=Length(source,ref p,tag>>4,end-written);
            if(literal>source.Length-p)throw Bad("字面量越过分块边界。");
            Reserve(ref output,written+literal,end);
            source.Slice(p,literal).CopyTo(output.AsSpan(written,literal));
            p+=literal;
            written+=literal;
            if(p==source.Length)
            {
                if(lastMatch>=0 && (literal<5 || written-lastMatch<12))
                    throw Bad("最后一个游程与字面量边界不符。");
                return written;
            }

            if(source.Length-p<2)throw Bad("回溯位置被截断。");
            int offset=BinaryPrimitives.ReadUInt16LittleEndian(source[p..]);
            p+=2;
            int length=4+Length(source,ref p,tag&15,end-written-4);
            if(offset==0 || offset>written-windowStart)throw Bad("回溯超出展开范围。");
            Reserve(ref output,written+length,end);
            lastMatch=written;
            int from=written-offset;
            for(int i=0;i<length;i++)output[written++]=output[from++];
        }
        if(source.IsEmpty && written==start)return written;
        throw Bad("缺少末尾字面量。");
    }

    private static void Reserve(ref byte[] output,int required,int limit)
    {
        if(required>output.Length)
            Array.Resize(ref output,Math.Max(required,Math.Min(limit,Math.Max(4096,output.Length*2))));
    }

    private static int Length(ReadOnlySpan<byte> source,ref int p,int length,int limit)
    {
        if(length>limit)throw Bad("游程长度超出展开范围。");
        if(length<15)return length;
        int next;
        do
        {
            if(p==source.Length)throw Bad("游程长度被截断。");
            next=source[p++];
            if(next>limit-length)throw Bad("游程长度超出展开范围。");
            length+=next;
        }while(next==255);
        return length;
    }

    private static uint Word(ReadOnlySpan<byte> input,ref int p)
    {
        if(input.Length-p<4)throw Bad("分块或校验值被截断。");
        uint value=U32(input[p..]);
        p+=4;
        return value;
    }

    private static uint U32(ReadOnlySpan<byte> bytes)=>BinaryPrimitives.ReadUInt32LittleEndian(bytes);
    private static InvalidDataException Bad(string detail)=>new("LZ4 "+detail);

    internal static uint Hash32(ReadOnlySpan<byte> input,uint seed=0)
    {
        const uint p1=2654435761,p2=2246822519,p3=3266489917,p4=668265263,p5=374761393;
        static uint Lane(uint state,uint word)=>unchecked(BitOperations.RotateLeft(state+word*p2,13)*p1);
        unchecked
        {
            int at=0;
            uint h=seed+p5;
            if(input.Length>=16)
            {
                uint a=seed+p1+p2,b=seed+p2,c=seed,d=seed-p1;
                for(;at<=input.Length-16;at+=16)
                {
                    a=Lane(a,U32(input[at..]));
                    b=Lane(b,U32(input[(at+4)..]));
                    c=Lane(c,U32(input[(at+8)..]));
                    d=Lane(d,U32(input[(at+12)..]));
                }
                h=BitOperations.RotateLeft(a,1)+BitOperations.RotateLeft(b,7)+
                    BitOperations.RotateLeft(c,12)+BitOperations.RotateLeft(d,18);
            }
            h+=(uint)input.Length;
            for(;at<=input.Length-4;at+=4)h=BitOperations.RotateLeft(h+U32(input[at..])*p3,17)*p4;
            for(;at<input.Length;at++)h=BitOperations.RotateLeft(h+input[at]*p5,11)*p1;
            h=(h^(h>>15))*p2;
            h=(h^(h>>13))*p3;
            return h^(h>>16);
        }
    }
}
