using System.Buffers.Binary;

namespace BlueBox.Core;

internal static partial class LegacyArchives
{
    private enum GameLzMode { MicroVision, Gml, Pkz, GameSystem }

    private static byte[] DecodeIndexedGamePackage(byte[] b,Entry entry,CancellationToken token)
    {
        switch(entry.Method)
        {
            case Storage.Neko3Words:
                Neko3Transform(b,entry.Buffer!,entry.Channels,false,token);
                return b;
            case Storage.MicroVisionLz:
                return ReadIndexedGameLz(b,entry.Expanded,GameLzMode.MicroVision,[],token);
            case Storage.GmlTable:
                for(int pos=4;pos<b.Length;pos++)
                {
                    if((pos&0xffff)==0)token.ThrowIfCancellationRequested();
                    b[pos]=entry.Buffer![b[pos]];
                }
                BinaryPrimitives.WriteInt32LittleEndian(b,entry.Channels);
                return b;
            case Storage.Md002Payload:
                for(int i=0;i<b.Length;i++)b[i]^=255;
                return LegacyCompression.Lzss(b,token,entry.Expanded);
            case Storage.PkzPayload:
                PkzTransform(b,entry.Buffer!,token);
                if(!At(b,"SVS18"u8))return b;
                Check(b.Length>=32);
                if(U32(b.AsSpan(16))==0)return b;
                int length=OutputLength(U32(b.AsSpan(12)));
                long header=U32(b.AsSpan(20)),size=U32(b.AsSpan(28));
                Check(header>=32 && header<=length && size<=b.Length-header);
                Array.Clear(b,16,4);
                return ReadIndexedGameLz(b.AsSpan((int)header,(int)size),length,GameLzMode.Pkz,b.AsSpan(0,(int)header),token);
            case Storage.DesertCg:
                return LegacyPictures.DesertImage(b,entry.Frame!.Width,entry.Frame.Height,token);
            case Storage.GameSystemCmpLz:
                return ReadIndexedGameLz(b,entry.Expanded,GameLzMode.GameSystem,[],token);
            default:throw new InvalidDataException("缺少封包载荷解码");
        }
    }

    private static byte[] ReadIndexedGameLz(ReadOnlySpan<byte> source,int count,GameLzMode mode,ReadOnlySpan<byte> prefix,CancellationToken token)
    {
        var output=new byte[count];
        prefix.CopyTo(output);
        bool msb=mode==GameLzMode.MicroVision;
        bool pkz=mode==GameLzMode.Pkz;
        if(mode==GameLzMode.GameSystem)
        {
            int input=0,write=0;
            while(write<count)
            {
                token.ThrowIfCancellationRequested();
                Check(input<source.Length);
                int ctrl=source[input++];
                if(ctrl<128)
                {
                    int n=Math.Min(ctrl+1,count-write);
                    Check(n<=source.Length-input);
                    source.Slice(input,n).CopyTo(output.AsSpan(write));
                    input+=n;write+=n;
                    continue;
                }
                Check(input<source.Length);
                int word=(ctrl<<8)|source[input++],distance=1+(word&2047);
                int length=Math.Min(2+((word>>10)&30),count-write);
                Check(distance<=write);
                for(int i=0;i<length;i++)output[write+i]=output[write+i-distance];
                write+=length;
            }
            return output;
        }
        int ringSize=pkz?2048:4096,mask=ringSize-1;
        int slot=msb?1:pkz?0x7e8:0xfee;
        byte[] ring=new byte[ringSize];
        int pos=0,dst=prefix.Length;
        while(dst<count)
        {
            token.ThrowIfCancellationRequested();
            Check(pos<source.Length);
            int flags=source[pos++];
            for(int i=0;i<8 && dst<count;i++)
            {
                Check(pos<source.Length);
                if((flags&(msb?128>>i:1<<i))!=0)
                {
                    ring[slot++&mask]=output[dst++]=source[pos++];
                    continue;
                }
                Check(pos<=source.Length-2);
                int a=source[pos++],b=source[pos++];
                int from=msb?(a<<4)|(b>>4):a|((b&(pkz?224:240))<<(pkz?3:4));
                int n=msb?2+(b&15):pkz?2+(b&31):3+(~b&15);
                n=Math.Min(n,count-dst);
                while(n-->0)ring[slot++&mask]=output[dst++]=ring[from++&mask];
            }
        }
        return output;
    }
}

internal static partial class LegacyPictures
{
    internal static byte[] DesertImage(byte[] b,int w,int h,CancellationToken token)
    {
        int stride=(w+3)&~3;
        var indices=StripRasterPadding(b.AsSpan(1032,stride*h),w,h,stride,token);
        return IndexedColors(w,h,indices,ReadStillPalette(b.AsSpan(8,1024),256,4,rgb:true),token).Body;
    }
}
