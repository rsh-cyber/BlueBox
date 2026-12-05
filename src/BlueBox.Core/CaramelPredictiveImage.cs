namespace BlueBox.Core;

internal static partial class LegacyPictures
{
    private static bool CaramelFcbHeader(ReadOnlySpan<byte> b,long size)=>
        b.Length>=16 && size>22 && b.StartsWith("fcb1"u8) && I(b,4)>0 && I(b,8)>0 &&
        (long)I(b,4)*I(b,8)<=MaxPixels && I(b,12) is 0 or 1;

    private static (byte[] Body,string Ext) ReadCaramelFcb(byte[] b,CancellationToken token)
    {
        Need(CaramelFcbHeader(b,b.Length));
        int w=I(b,4),h=I(b,8),count=PixelCount(w,h);
        byte[] residual;
        if(I(b,12)==0)residual=LegacyArchives.DecodeCaramelBlocks(b.AsSpan(16),token);
        else
        {
            Need(b.Length>28);
            int bytes=System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(b.AsSpan(20));
            Need(bytes>=count && bytes<=5*count);
            residual=LegacyCompression.Inflate(b.AsSpan(28),token,bytes);
        }
        byte[] pixels=new byte[count*4];
        int pos=0,dest=0;
        Span<byte> seed=stackalloc byte[] {128,128,128,255};
        Span<byte> color=stackalloc byte[4];
        for(int y=0;y<h;y++)
        {
            token.ThrowIfCancellationRequested();
            seed.CopyTo(color);
            for(int x=0;x<w;x++)
            {
                int code=ReadByte(residual,ref pos),dr=0,dg,db,da=0;
                if(code<0x80)
                {
                    dg=((code>>4)&7)-4;db=((code>>2)&3)-2;dr=(code&3)-2;
                }
                else if(code<0xC0)
                {
                    int value=ReadByte(residual,ref pos);
                    dg=(code&63)-32;db=(value>>4)-8;dr=(value&15)-8;
                }
                else if(code<0xE0)
                {
                    int packed=ReadFcbFields(residual,ref pos,code,2);
                    dg=((packed>>13)&255)-128;db=((packed>>7)&63)-32;dr=(packed&127)-64;
                }
                else if(code<0xF0)
                {
                    int packed=ReadFcbFields(residual,ref pos,code,2);
                    dg=((packed>>14)&63)-32;db=((packed>>10)&15)-8;dr=((packed>>6)&15)-8;da=(packed&63)-32;
                }
                else if(code<0xF8)
                {
                    int packed=ReadFcbFields(residual,ref pos,code,3);
                    dg=((packed>>20)&127)-64;db=((packed>>14)&63)-32;dr=((packed>>8)&63)-32;da=(packed&255)-128;
                }
                else
                {
                    dg=ReadByte(residual,ref pos)-128;
                    db=ReadByte(residual,ref pos)-128;
                    dr=ReadByte(residual,ref pos)-128;
                    if(code!=0xFE)da=ReadByte(residual,ref pos)-128;
                }
                color[0]=unchecked((byte)(color[0]+dg+db));
                color[1]=unchecked((byte)(color[1]+dg));
                color[2]=unchecked((byte)(color[2]+dg+dr));
                color[3]=unchecked((byte)(color[3]+da));
                color.CopyTo(pixels.AsSpan(dest,4));
                dest+=4;
                if(x==0)color.CopyTo(seed);
            }
        }
        Need(pos==residual.Length);
        return Encode(w,h,pixels,token);
    }

    private static int ReadFcbFields(ReadOnlySpan<byte> input,ref int pos,int value,int count)
    {
        for(int i=0;i<count;i++)value=(value<<8)|ReadByte(input,ref pos);
        return value;
    }
}
