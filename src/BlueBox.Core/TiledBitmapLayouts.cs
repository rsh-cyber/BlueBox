using System.Buffers.Binary;

namespace BlueBox.Core;

internal static partial class LegacyPictures
{
    internal static (byte[] Body,string Ext) ReadIarPictureWithOffset(byte[] data,CancellationToken token,out int x,out int y)
    {
        Need(data.Length>=40);
        x=checked(-I(data,16));
        y=checked(-I(data,20));
        return ReadIarPicture(data,token);
    }

    private static (byte[] Body,string Ext) ReadIarPicture(byte[] data,CancellationToken token)
    {
        Need(data.Length>=40);
        int w=I(data,8),h=I(data,12),count=PixelCount(w,h);
        int depth=I(data,24),pitch=I(data,28),palette=I(data,32),length=I(data,36);
        Need(depth is 8 or 24 or 32 && (palette==0 || palette>=768) && pitch>=w*(depth/8) &&
            (long)pitch*h==length && 40L+palette+length<=data.Length);
        var pixels=data.AsSpan(40+palette,length);
        if(depth!=8)return Raster(w,h,pixels,depth/8,false,depth==32,token,pitch);
        if(palette==0)
        {
            byte[] plane=new byte[count];
            for(int y=0;y<h;y++)pixels.Slice(y*pitch,w).CopyTo(plane.AsSpan(y*w,w));
            return Gray(w,h,plane,false,token);
        }
        Span<byte> colors=stackalloc byte[1024];
        int step=Math.Min(1024,palette)/256;
        for(int i=0;i<256;i++)data.AsSpan(40+i*step,3).CopyTo(colors.Slice(4*i,3));
        return FromPalette(w,h,pixels,colors,pitch,token,false);
    }

    private static byte[] RestoreJamesBitmap(byte[] b,CancellationToken token)
    {
        Need((b.Length&1)==0 && b.Length>=54);
        bool rotate=b[0]==0xd4;
        for(int i=0;i<b.Length;i+=2)
        {
            if((i&0xffff)==0)token.ThrowIfCancellationRequested();
            int value=U(b,i);
            if(rotate)value=(value>>12)|(value<<4);
            else
            {
                value=((value&0xaaaa)>>1)|((value&0x5555)<<1);
                value=((value&0xcccc)>>2)|((value&0x3333)<<2);
                value=((value&0xf0f0)>>4)|((value&0x0f0f)<<4);
                value=(value>>8)|(value<<8);
            }
            BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(i),(ushort)value);
        }
        return b;
    }

    private static (byte[] Body,string Ext) ReadTeriosXl(byte[] data,CancellationToken token)
    {
        Need(data.Length>16);
        int w=I(data,8),h=I(data,12),pitch=3*w;
        var output=new byte[3*PixelCount(w,h)];
        int cursor=16;
        for(int y=h-1;y>=0;y--)
        {
            token.ThrowIfCancellationRequested();
            var row=output.AsSpan(pitch*y,pitch);
            for(int x=0;x<w;)
            {
                Need(cursor<data.Length);
                int flags=data[cursor++],count;
                if(flags==0x80)break;
                if(flags<=1)
                {
                    Need(flags!=0 || cursor<data.Length);
                    count=flags==1?1:data[cursor++]+2;
                    Need(count<=w-x);
                }
                else if(flags>0x80)
                {
                    count=flags==0xff?w-x:flags-0x80;
                    Need(count<=w-x && cursor<=data.Length-3);
                    var pixel=data.AsSpan(cursor,3);
                    for(int i=0;i<count;i++)pixel.CopyTo(row.Slice(3*(x+i),3));
                    cursor+=3;
                }
                else
                {
                    count=flags;
                    Need(count<=w-x && cursor<=data.Length-3*count);
                    data.AsSpan(cursor,3*count).CopyTo(row.Slice(3*x,3*count));
                    cursor+=3*count;
                }
                x+=count;
            }
            if(y<h-1)
            {
                var prev=output.AsSpan(pitch*(y+1),pitch);
                for(int i=0;i<pitch;i++)row[i]^=prev[i];
            }
        }
        return Raster(w,h,output,3,false,false,token);
    }

    private static (byte[] Body,string Ext) ReadCrowdCwl(byte[] data,CancellationToken token)
    {
        Need(data.Length>14);
        int length=I(data,10);
        Need(length is >56 and <=MaxBytes);
        var raw=LegacyCompression.Lzss(data.AsSpan(14),token,length,fill:32,ringStart:0xff0,budget:MaxBytes);
        Need(raw.AsSpan().StartsWith("cwd format  - version 1.00 -"u8));
        return RestoreLegacyBitmap(raw,"CWD",token);
    }

    internal static byte[] ExpandMgr(ReadOnlySpan<byte> packed,int length,CancellationToken token)
    {
        Need(length is >=54 and <=MaxBytes);
        byte[] result=new byte[length];
        for(int at=0,write=0;write<length;)
        {
            if((write&0xfff)==0)token.ThrowIfCancellationRequested();
            Need(at<packed.Length);
            int control=packed[at++];
            if(control<32)
            {
                int n=Math.Min(control+1,length-write);
                Need(n<=packed.Length-at);
                packed.Slice(at,n).CopyTo(result.AsSpan(write,n));
                at+=n;write+=n;
                continue;
            }
            int count=control>>5;
            if(count==7)
            {
                Need(at<packed.Length);
                count+=packed[at++];
            }
            Need(at<packed.Length);
            int distance=((control&31)<<8)+packed[at++]+1;
            Need(distance<write);
            int stop=write+Math.Min(count+2,length-write);
            for(;write<stop;write++)result[write]=result[write-distance];
        }
        return result;
    }

    private static (byte[] Body,string Ext) ReadMgrStill(byte[] data,CancellationToken token)
    {
        int count=U(data,0),at=count==1?2:I(data,2);
        Need(count is >0 and <256 && at==(count==1?2:2+4*count) && at<=data.Length-8);
        int length=I(data,at),stored=I(data,at+4);
        Need(stored>0 && stored<=data.Length-at-8);
        return DecodeMgrBitmap(ExpandMgr(data.AsSpan(at+8,stored),length,token),false,token);
    }

    internal static (byte[] Body,string Ext) DecodeMgrBitmap(byte[] bytes,bool forcePng,CancellationToken token)
    {
        Need(bytes.Length>=54 && bytes.AsSpan().StartsWith("BM"u8));
        int w=I(bytes,18),height=I(bytes,22),h=Math.Abs(height),depth=U(bytes,28),offset=I(bytes,10),count=PixelCount(w,h);
        Need(I(bytes,14)>=40 && offset>=14L+I(bytes,14) && offset<=bytes.Length && I(bytes,2)==bytes.Length);
        if(depth==32)
        {
            Need(height>0 && I(bytes,30)==0 && 4L*count<=bytes.Length-offset);
            return Raster(w,h,bytes.AsSpan(offset,4*count),4,true,true,token);
        }
        return forcePng?Encode(w,h,HgJpeg.Decode(bytes,w,h),token):(bytes,".bmp");
    }
}

internal static partial class LegacyArchives
{
    private static void PropellerBitmapBundle(DirectoryReader reader)
    {
        int count=reader.Word(0);
        Check(count is >1 and <256 && reader.Dword(2)==2+4L*count && reader.Length>2+4L*count);
        for(int i=0;i<count;i++)
        {
            long at=reader.Dword(2+4*i);
            Check(at>=2+4L*count && at<=reader.Length-11);
            int length=OutputLength(reader.Dword(at)),stored=OutputLength(reader.Dword(at+4));
            Check(length>=54 && stored<=reader.Length-at-8);
            var bmp=LegacyPictures.ExpandMgr(reader.Read(at+8,Math.Min(stored,128)),54,reader.Cancellation);
            Check(At(bmp,"BM"u8));
            int w=Signed(U32(bmp.AsSpan(18))),h=Math.Abs(Signed(U32(bmp.AsSpan(22))));
            var geometry=new FrameGeometry(0,0,w,h,4);
            _=geometry.ByteCount;
            reader.Add(AssetOrdinal(reader.Stem,i,4)+".bmp",at+8,stored,Storage.MgrFrame,length,frame:geometry);
        }
    }
}
