using System.Buffers.Binary;

namespace BlueBox.Core;

internal static partial class LegacyPictures
{
    internal static bool SpdHeader(ReadOnlySpan<byte> source,out int w,out int h,out int depth,out int mode)
    {
        w=h=depth=mode=0;
        if(source.Length<20 || !source.StartsWith("SPD"u8) || source[3] is not (55 or 56 or 67))
            return false;
        uint size=BinaryPrimitives.ReadUInt32LittleEndian(source[16..]);
        uint header=unchecked((uint)I(source,4)-(size<<4&65535));
        w=unchecked(I(source,8)-(int)(size<<2&0x137f));
        h=unchecked(I(source,12)-(int)(size>>2&0xf731));
        depth=(int)(header>>16);
        mode=(int)(header&65535);
        return w>0 && h>0 && (long)w*h<=MaxPixels && depth is 24 or 32 &&
            size is >0 and <=LegacyCompression.MaxOutput && mode is 0 or 1 or 2 or 256 or 257 or 258 or 259;
    }

    private static (byte[] Body,string Ext) ReadTopCatSpd(byte[] file,CancellationToken token)
    {
        Need(SpdHeader(file,out int w,out int h,out int depth,out int mode));
        int size=I(file,16),stride=depth/8;
        if(mode==259)
        {
            Need(file.Length>=84);
            var jpeg=file[24..];
            for(int i=0;i<60;i+=4)
            {
                uint word=BinaryPrimitives.ReadUInt32LittleEndian(jpeg.AsSpan(i));
                BinaryPrimitives.WriteUInt32LittleEndian(jpeg.AsSpan(i),unchecked(word+0xa8961ef1u));
            }
            Need(HgJpeg.Dimensions(jpeg)==(w,h));
            return (jpeg,".jpg");
        }

        if(mode is 1 or 257)
        {
            Need((long)w*h*stride==size);
            byte[] pixels=mode==1?LegacyArchives.ExpandTopCatLz(file.AsSpan(20),size,token):
                ReadSpdPrediction(file.AsSpan(20),w,h,stride,token);
            return Raster(w,h,pixels,stride,false,depth==32,token);
        }

        var expanded=LegacyArchives.ExpandTopCatLz(file.AsSpan(20),size,token);
        var rgba=new byte[4*w*h];
        int type=file[3];
        if(mode is 0 or 256)
            ReadSpdRuns(expanded,rgba,type==55,token);
        else
            ReadSpdAlpha(expanded,rgba,type,token);
        return Raster(w,h,rgba,4,false,true,token);
    }

    private static void ReadSpdRuns(ReadOnlySpan<byte> input,Span<byte> rgba,bool older,CancellationToken token)
    {
        int table=older?8:12,startField=older?4:0,flagField=older?0:8;
        Need(input.Length>=table);
        int source=I(input,startField);
        bool skip=I(input,flagField)==0;
        Need(source>=table && source<=input.Length);
        int color=source;
        for(int at=0;at<rgba.Length;)
        {
            token.ThrowIfCancellationRequested();
            Need(table<=source-4);
            int n=I(input,table);
            table+=4;
            Need(n>=0 && n<=(rgba.Length-at)/4);
            if(!skip)
                for(int i=0;i<n;i++)
                    SpdVisible(input,ref color,rgba,at+4*i,255);
            at+=4*n;
            skip=!skip;
        }
    }

    private static void ReadSpdAlpha(ReadOnlySpan<byte> input,Span<byte> rgba,int type,CancellationToken token)
    {
        int table=type==55?4:8;
        Need(input.Length>=table);
        int source=I(input,0),color=source;
        Need(source>=table && source<=input.Length);
        for(int at=0;at<rgba.Length;)
        {
            token.ThrowIfCancellationRequested();
            int count,alpha;
            if(type==67)
            {
                Need(table<=source-2);
                int command=U(input,table);
                table+=2;
                count=command&16383;
                int kind=command>>14;
                alpha=kind==0?0:kind==1?255:-1;
            }
            else
            {
                Need(table<source);
                int command=input[table++];
                if(command<=1)
                {
                    Need(table<source);
                    count=input[table++]+1;
                    alpha=255*command;
                }
                else
                {
                    count=1;
                    alpha=256-command;
                }
            }
            Need(count>0 && count<=(rgba.Length-at)/4);
            if(alpha!=0)
            {
                if(alpha<0)Need(count<=source-table);
                for(int i=0;i<count;i++)
                    SpdVisible(input,ref color,rgba,at+4*i,alpha<0?input[table++]:alpha);
            }
            at+=4*count;
        }
    }

    private static void SpdVisible(ReadOnlySpan<byte> input,ref int source,Span<byte> output,int at,int alpha)
    {
        Need(source<=input.Length-3);
        input.Slice(source,3).CopyTo(output[at..]);
        output[at+3]=(byte)alpha;
        source+=3;
    }

    private static byte[] ReadSpdPrediction(ReadOnlySpan<byte> input,int w,int h,int channels,CancellationToken token)
    {
        var decoder=new SpdBits(input);
        byte[] output=new byte[w*h*channels];
        for(int j=0;j<channels;j++)output[j]=(byte)decoder.Take(8);
        for(int i=channels;i<output.Length;i+=channels)
        {
            if((i&4095)<4)token.ThrowIfCancellationRequested();
            int op=decoder.Peek(5);
            if(op>=28)
            {
                _=decoder.Take(3);
                for(int c=2;c>=0;c--)output[i+c]=(byte)decoder.Take(8);
                continue;
            }
            int backPixels=op<16?1:op<24?w:op<26?w+1:w-1;
            int prev=i-backPixels*channels;
            Need(prev>=0 && prev<i);
            output.AsSpan(prev,3).CopyTo(output.AsSpan(i));
            _=decoder.Take(op<16?2:op<24?3:5);
            bool changed=op is >=8 and <16 or >=20 and <24 or 25 or 27;
            if(changed)
            {
                int first=SpdDelta(ref decoder),second=SpdDelta(ref decoder),third=SpdDelta(ref decoder);
                output[i]=unchecked((byte)(output[i]+first));
                output[i+1]=unchecked((byte)(output[i+1]+first+second));
                output[i+2]=unchecked((byte)(output[i+2]+first+third));
            }
        }
        return output;
    }

    private static int SpdDelta(ref SpdBits input)
    {
        int code=input.Peek(8);
        _=input.Take(code<16?8:code<32?7:code<64?5:code<128?2:3);
        return code switch {
            <8=>16-code, <16=>-1-code, <24=>8-(code-16)/2, <32=>-5-(code-24)/2,
            <40=>4, <48=>3, <56=>-3, <64=>-4, <128=>0, <160=>2, <192=>1, <224=>-1, _=>-2,
        };
    }

    private ref struct SpdBits(ReadOnlySpan<byte> bytes)
    {
        private readonly ReadOnlySpan<byte> _data=bytes;
        private int _at;

        internal int Peek(int width)
        {
            Need((long)_at+width<=8L*_data.Length);
            int value=0;
            for(int i=_at;i<_at+width;i++)value=(value<<1)|((_data[i>>3]>>(7-(i&7)))&1);
            return value;
        }

        internal int Take(int width)
        {
            int value=Peek(width);
            _at+=width;
            return value;
        }
    }
}
