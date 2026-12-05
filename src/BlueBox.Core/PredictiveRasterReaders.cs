using System.Buffers.Binary;
using System.IO.Compression;

namespace BlueBox.Core;

internal static partial class LegacyPictures
{
    private static string? PredictiveRasterCandidate(ReadOnlySpan<byte> head,string ext,long size)
    {
        if(head.Length>=20 && head.StartsWith("CRXG"u8) && U(head,12) is >=1 and <=3 &&
            U(head,8)>0 && U(head,10)>0)return "CRX";
        if(head.Length>=32 && head.StartsWith("SG\x64\0"u8) &&
            U(head,4)>0 && U(head,6)>0 && U(head,12)>0 &&
            I(head,20)>=32 && I(head,20)<size)return "SGF";
        if(head.Length>=40 && (head.StartsWith("GHP2"u8) || head.StartsWith("GHP3"u8)) &&
            U(head,12)>0 && U(head,14)>0 && U(head,16) is >=1 and <=256)return "GH";
        if(head.Length>=96 && (head.StartsWith("BSS-Graphics\0"u8) ||
            head.StartsWith("BSS-Composition\0"u8) && head[32..].StartsWith("BSS-Graphics\0"u8)))return "BSG";
        if(head.StartsWith("GD2\x1A"u8) && size>9030 ||
            head.StartsWith("GD3\x1A"u8) && size>14166)return "GD/C4";
        if(ext==".gd" && size>12 && head[0] is (byte)'l' or (byte)'p' && head[1]==26)return "GD/XEX";
        return null;
    }

    internal static (byte[] Body,string Ext) ReadCircusCrx(byte[] file,CancellationToken token,out int x,out int y)
    {
        Need(file.Length>=20 && file.AsSpan().StartsWith("CRXG"u8));
        x=(short)U(file,4);
        y=(short)U(file,6);
        int w=U(file,8),h=U(file,10),version=U(file,12),flags=U(file,14),colors=U(file,16),mode=U(file,18);
        PixelCount(w,h);
        Need(version is >=1 and <=3 && colors<=0x102);
        int at=20,channels=colors switch {0=>3,1=>4,_=>1},pitch=(w*channels+3)&~3;
        byte[] palette=[];
        if(channels==1)
        {
            int step=colors==0x102?4:3;
            int count=Math.Min(colors,256);
            Need(at+count*step<=file.Length);
            palette=new byte[count*4];
            for(int i=0;i<count;i++)
            {
                byte r=file[at],g=file[at+1],b=file[at+2];
                palette[i*4]=b;
                palette[i*4+1]=r==255 && g==0 && b==255?(byte)255:g;
                palette[i*4+2]=r;
                at+=step;
            }
        }
        if(version==3)
        {
            Need(at<=file.Length-4);
            int records=I(file,at);
            Need(records>=0 && records<=(file.Length-at-4)/16);
            at+=4+records*16;
        }
        if((flags&16)!=0)at+=4;
        Need(at<file.Length);
        byte[] pixels=new byte[pitch*h];
        if(version==1)ReadCrxWindow(file.AsSpan(at),pixels,token);
        else
        {
            using var encoded=new MemoryStream(file,at,file.Length-at,false);
            using var zlib=new ZLibStream(encoded,CompressionMode.Decompress);
            for(int row=0;row<h;row++)
            {
                token.ThrowIfCancellationRequested();
                var target=pixels.AsSpan(row*pitch,w*channels);
                if(channels==1)zlib.ReadExactly(target);
                else
                {
                    int control=zlib.ReadByte();
                    Need(control is >=0 and <=4 && (row>0 || control is 0 or 4));
                    var prior=row>0?pixels.AsSpan((row-1)*pitch,target.Length):Span<byte>.Empty;
                    ReadCrxLine(zlib,target,prior,channels,control);
                }
            }
            Need(zlib.ReadByte()==-1);
        }
        if(channels==1)return FromPalette(w,h,pixels,palette,pitch,token,false);
        if(channels==4 && mode!=1)
        {
            for(int i=0;i<pixels.Length;i+=4)
            {
                if((i&65535)==0)token.ThrowIfCancellationRequested();
                byte alpha=pixels[i];
                pixels[i]=pixels[i+1];
                pixels[i+1]=pixels[i+2];
                pixels[i+2]=pixels[i+3];
                pixels[i+3]=mode==2?alpha:(byte)~alpha;
            }
        }
        return Raster(w,h,pixels,channels,false,channels==4,token,pitch);
    }

    private static void ReadCrxWindow(ReadOnlySpan<byte> data,Span<byte> target,CancellationToken token)
    {
        int pos=0,flags=0,written=0,write=0;
        byte[] history=new byte[65536];
        while(written<target.Length)
        {
            if((written&4095)==0)token.ThrowIfCancellationRequested();
            flags>>=1;
            if((flags&256)==0)flags=ReadByte(data,ref pos)|0xFF00;
            if((flags&1)!=0)
            {
                byte value=ReadByte(data,ref pos);
                target[written++]=value;
                history[write++&65535]=value;
                continue;
            }
            int control=ReadByte(data,ref pos),distance,length;
            if(control>=192)
            {
                distance=((control&3)<<8)|ReadByte(data,ref pos);
                length=4+((control>>2)&15);
            }
            else if(control>=128)
            {
                distance=control&31;
                if(distance==0)distance=ReadByte(data,ref pos);
                length=2+((control>>5)&3);
            }
            else
            {
                length=control==127?2+ReadWord(data,ref pos):4+control;
                distance=ReadWord(data,ref pos);
            }
            int source=write-distance;
            for(int n=Math.Min(length,target.Length-written);n>0;n--)
            {
                byte value=history[source++&65535];
                history[write++&65535]=value;
                target[written++]=value;
            }
        }
    }

    private static void ReadCrxLine(Stream source,Span<byte> row,ReadOnlySpan<byte> previous,int channels,int mode)
    {
        if(mode==4)
        {
            for(int c=0;c<channels;c++)
            {
                int value=ReadByte(source);
                for(int i=c;;)
                {
                    row[i]=(byte)value;
                    i+=channels;
                    if(i>=row.Length)break;
                    int next=ReadByte(source);
                    if(next==value)
                    {
                        int count=ReadByte(source);
                        Need(count<=(row.Length-i+channels-1)/channels);
                        for(int j=0;j<count;j++,i+=channels)row[i]=(byte)value;
                        if(i>=row.Length)break;
                        next=ReadByte(source);
                    }
                    value=next;
                }
            }
            return;
        }
        source.ReadExactly(row);
        int first=mode is 0 or 2?channels:0;
        int end=mode==3?row.Length-channels:row.Length;
        for(int i=first;i<end;i++)
        {
            byte predictor=mode switch
            {
                0=>row[i-channels],
                1=>previous[i],
                2=>previous[i-channels],
                _=>previous[i+channels]
            };
            row[i]=unchecked((byte)(row[i]+predictor));
        }
    }

    private static (byte[] Body,string Ext) ReadEternitySgf(byte[] file,CancellationToken token)
    {
        Need(file.Length>=32 && file.AsSpan().StartsWith("SG\x64\0"u8));
        int w=U(file,4),h=U(file,6);
        int count=PixelCount(w,h),colorAt=I(file,20),alphaAt=I(file,28);
        bool alpha=I(file,8)!=0;
        int colorLimit=alpha?alphaAt:file.Length;
        Need(colorAt>=32 && colorAt<colorLimit && colorLimit<=file.Length);
        byte[] color=ReadSgfPlane(file.AsSpan(colorAt,colorLimit-colorAt),w,h,3,U(file,12),false,token);
        if(!alpha)return Raster(w,h,color,3,false,false,token);
        var section=file.AsSpan(alphaAt);
        if(section.StartsWith("BM"u8))throw new InvalidDataException("SGF 的 BMP 透明度附块待验证。");
        Need(section.Length>=20 && section.StartsWith("A "u8));
        int at=I(section,16);
        Need(at>=20 && at<section.Length);
        byte[] opacity=ReadSgfPlane(section[at..],w,h,1,U(section,8),true,token);
        byte[] pixels=new byte[count*4];
        for(int i=0;i<count;i++)
        {
            if((i&65535)==0)token.ThrowIfCancellationRequested();
            color.AsSpan(i*3,3).CopyTo(pixels.AsSpan(i*4,3));
            pixels[i*4+3]=opacity[i];
        }
        return Encode(w,h,pixels,token);
    }

    private static byte[] ReadSgfPlane(ReadOnlySpan<byte> blocks,int w,int h,int channels,int lines,bool flip,CancellationToken token)
    {
        Need(lines>0);
        byte[] result=new byte[w*h*channels];
        Span<byte> prior=stackalloc byte[3];
        SgfWords coded=default;
        for(int y=0;y<h;y++)
        {
            token.ThrowIfCancellationRequested();
            if(y%lines==0)
            {
                Need(blocks.Length>=8);
                int size=I(blocks,0);
                Need(size>=8 && size<=blocks.Length);
                blocks.Slice(4,channels).CopyTo(prior);
                coded=new SgfWords(blocks.Slice(8,size-8));
                blocks=blocks[size..];
            }
            int row=(flip?h-1-y:y)*w*channels;
            for(int i=0;i<w*channels;i++)
                result[row+i]=prior[i%channels]=coded.Next(prior[i%channels]);
            result.AsSpan(row,channels).CopyTo(prior);
        }
        return result;
    }

    private ref struct SgfWords(ReadOnlySpan<byte> input)
    {
        private readonly ReadOnlySpan<byte> bytes=input;
        private int position;
        private PackedSgfWord same,small,negative,residual,absolute;

        internal byte Next(byte last)
        {
            if(Take(ref same,1)!=0)return last;
            if(Take(ref small,1)==0)return (byte)Take(ref absolute,8);
            bool subtract=Take(ref negative,1)!=0;
            int diff=Take(ref residual,4)+1;
            return unchecked((byte)(subtract?last-diff:last+diff));
        }

        private int Take(ref PackedSgfWord packet,int bits)
        {
            if(packet.Remaining==0)
            {
                Need(position<=bytes.Length-4);
                packet.Word=BinaryPrimitives.ReadUInt32LittleEndian(bytes[position..]);
                packet.Remaining=32;
                position+=4;
            }
            int value=(int)(packet.Word&((1u<<bits)-1));
            packet.Word>>=bits;
            packet.Remaining-=bits;
            return value;
        }
    }

    private struct PackedSgfWord
    {
        internal uint Word;
        internal int Remaining;
    }

    private static (byte[] Body,string Ext) ReadSuccubusGh(byte[] file,CancellationToken token)
    {
        Need(file.Length>=40 && file.AsSpan().StartsWith("GHP2"u8));
        int w=U(file,12),h=U(file,14),colors=U(file,16),size=PixelCount(w,h);
        int palAt=I(file,20),chunks=I(file,24),body=I(file,28);
        Need(colors is >=1 and <=256 && palAt>=40 && palAt<=file.Length-3*colors &&
            body>=40 && body<file.Length && chunks>=0 && chunks<=size);
        var palette=new byte[4*colors];
        for(int i=0;i<colors;i++)
        {
            palette[i*4]=file[palAt+3*i+2];
            palette[i*4+1]=file[palAt+3*i+1];
            palette[i*4+2]=file[palAt+3*i];
        }
        var bits=new GhWords(file.AsSpan(body));
        byte[] pixels=new byte[size];
        uint[] markers=new uint[(size+31)/32];
        int depth=System.Numerics.BitOperations.Log2((uint)Math.Max(1,colors-1))+(colors>1?1:0);
        bits.PositionDelta();
        int value=bits.Take(depth),basePos=0,x=0,y=0,skip=5,repeat=0,visits=0;
        for(int i=0;i<chunks;)
        {
            if((visits&4095)==0)token.ThrowIfCancellationRequested();
            Need(++visits<=2L*size && x>=0 && x<w && y<h && value<colors);
            if(repeat>0)repeat--;
            else
            {
                int control=bits.Take(2);
                if(control==3)repeat=bits.Repetition()-1;
                else skip=control*2+bits.Take(1);
            }
            int at=y*w+x;
            pixels[at]=(byte)value;
            markers[at/32]|=1u<<(at&31);
            if(skip==5)
            {
                basePos+=bits.PositionDelta();
                value=bits.Take(depth);
                y=Math.DivRem(basePos,w,out x);
                i++;
            }
            else
            {
                y++;
                x+=skip-2;
            }
        }
        byte last=0;
        for(int i=0;i<size;i++)
        {
            if((i&65535)==0)token.ThrowIfCancellationRequested();
            if((markers[i/32]&(1u<<(i&31)))!=0)last=pixels[i];
            else pixels[i]=last;
        }
        return FromPalette(w,h,pixels,palette,w,token,false);
    }

    private ref struct GhWords(ReadOnlySpan<byte> input)
    {
        private readonly ReadOnlySpan<byte> bytes=input;
        private int offset,available;
        private uint word;
        private static ReadOnlySpan<int> Ranges=>[0,0,2,0,4,4,6,20,8,84,12,340,16,4436,18,69972];

        internal int Take(int n)
        {
            int value=0;
            while(n>0)
            {
                if(available==0)
                {
                    Need(offset<bytes.Length);
                    int size=Math.Min(4,bytes.Length-offset);
                    word=0;
                    for(int i=0;i<size;i++)word|=(uint)bytes[offset+i]<<(i*8);
                    offset+=size;
                    available=32;
                }
                int amount=Math.Min(n,available);
                value=(value<<amount)|(int)(word>>(32-amount));
                word<<=amount;
                available-=amount;
                n-=amount;
            }
            return value;
        }

        internal int PositionDelta()
        {
            int n=Unary();
            return n==0?Take(2)+1:Ranges[2*n+3]+Take(Ranges[2*n+2])+1;
        }

        internal int Repetition()
        {
            int n=Unary();
            return n==0?2:Ranges[2*n+1]+Take(Ranges[2*n])+3;
        }

        private int Unary()
        {
            int count=0;
            while(Take(1)!=0)Need(++count<=6);
            return count;
        }
    }

    internal static (byte[] Body,string Ext) ReadBishopBsg(byte[] file,CancellationToken token,out int x,out int y)
    {
        Need(file.Length>=96);
        int head=file.AsSpan().StartsWith("BSS-Composition\0"u8)?32:0;
        Need(file.AsSpan(head).StartsWith("BSS-Graphics\0"u8));
        x=(short)U(file,head+32);
        y=(short)U(file,head+34);
        int w=U(file,head+22),h=U(file,head+24),count=PixelCount(w,h);
        int color=file[head+48],codec=file[head+49],at=I(file,head+50),length=I(file,head+54),pal=I(file,head+58);
        int channels=color switch {0=>4,1=>3,2=>1,_=>0};
        Need(channels>0 && codec<=2 && at>=62 && at<=file.Length-head &&
            length>0 && length<=file.Length-head-at);
        var source=file.AsSpan(head+at,length);
        byte[] pixels=new byte[count*channels];
        Need(I(file,head+18)>=count*(color==1?4:channels));
        if(codec==0)
        {
            Need(source.Length==pixels.Length);
            source.CopyTo(pixels);
        }
        else
        {
            for(int c=0;c<channels;c++)
            {
                token.ThrowIfCancellationRequested();
                Need(source.Length>=(codec==1?4:5));
                int size=codec==1?I(source,0):I(source,1)-5;
                int prefix=codec==1?4:5;
                Need(size>0 && size<=source.Length-prefix);
                var plane=source.Slice(prefix,size);
                if(codec==1)ReadBsgRuns(plane,pixels.AsSpan(c),channels,count,token);
                else ReadBsgDelta(plane,pixels.AsSpan(c),channels,count,source[0],token);
                source=source[(prefix+size)..];
            }
        }
        if(color!=2)return Raster(w,h,pixels,channels,true,color==0,token);
        Need(pal>=62 && pal<=file.Length-head-1024);
        return FromPalette(w,h,pixels,file.AsSpan(head+pal,1024),w,token);
    }

    private static void ReadBsgRuns(ReadOnlySpan<byte> source,Span<byte> values,int stride,int pixels,CancellationToken token)
    {
        int at=0,done=0;
        while(at<source.Length)
        {
            if((done&4095)==0)token.ThrowIfCancellationRequested();
            int cmd=(sbyte)ReadByte(source,ref at);
            int count=1+Math.Abs(cmd);
            Need(count<=pixels-done);
            if(cmd<0)
            {
                byte value=ReadByte(source,ref at);
                for(int j=0;j<count;j++)values[done++*stride]=value;
            }
            else
            {
                Need(count<=source.Length-at);
                for(int j=0;j<count;j++)values[done++*stride]=source[at++];
            }
        }
        Need(done==pixels);
    }

    private static void ReadBsgDelta(ReadOnlySpan<byte> source,Span<byte> values,int stride,int pixels,byte escape,CancellationToken token)
    {
        int at=0,done=0;
        while(at<source.Length)
        {
            if((done&4095)==0)token.ThrowIfCancellationRequested();
            byte value=ReadByte(source,ref at);
            if(value==escape)
            {
                int dist=ReadByte(source,ref at);
                if(dist!=escape)
                {
                    int count=ReadByte(source,ref at);
                    if(dist>escape)dist--;
                    Need(dist>0 && dist<=done && count<=pixels-done);
                    for(int j=0;j<count;j++,done++)values[done*stride]=values[(done-dist)*stride];
                    continue;
                }
            }
            Need(done<pixels);
            values[done++*stride]=value;
        }
        Need(done==pixels);
        for(int i=1;i<pixels;i++)
        {
            if((i&65535)==0)token.ThrowIfCancellationRequested();
            values[i*stride]=unchecked((byte)(values[i*stride]+values[(i-1)*stride]));
        }
    }

    private static (byte[] Body,string Ext) ReadC4OrXexGd(byte[] file,bool c4,CancellationToken token)
    {
        int w=640,h=480,at=2;
        if(c4)
        {
            if(file.AsSpan().StartsWith("GD3\x1A"u8)){w=800;h=600;}
            else Need(file.AsSpan().StartsWith("GD2\x1A"u8));
            at=6+3*(w/10)*(h/10-1);
        }
        Need(at<file.Length && (c4 || file[1]==26));
        int mode=file[at-2];
        byte[] pixels=new byte[3*PixelCount(w,h)];
        var source=file.AsSpan(at);
        switch(mode)
        {
            case 'b' when c4:
                Need(source.Length>=pixels.Length);
                source[..pixels.Length].CopyTo(pixels);
                break;
            case 'l':
                ReadGdWindow(source,pixels,token);
                break;
            case 'p':
                ReadGdSparse(source,pixels,w,token);
                break;
            default:
                throw new InvalidDataException("GD 图像压缩类型无法识别。");
        }
        return Raster(w,h,pixels,3,true,false,token);
    }

    private static void ReadGdWindow(ReadOnlySpan<byte> source,Span<byte> pixels,CancellationToken token)
    {
        var bits=new BurikoBits(source);
        byte[] ring=new byte[65536];
        int write=1,at=0,operations=0;
        while(at<pixels.Length)
        {
            if((operations++&4095)==0)token.ThrowIfCancellationRequested();
            if(bits.Take(1)!=0)
            {
                byte value=(byte)bits.Take(8);
                ring[write++&65535]=value;
                pixels[at++]=value;
                continue;
            }
            int fetch=bits.Take(16),run=bits.Take(4)+3;
            Need(run<=pixels.Length-at);
            for(int i=0;i<run;i++)
            {
                byte value=ring[fetch++&65535];
                ring[write++&65535]=value;
                pixels[at++]=value;
            }
        }
    }

    private static void ReadGdSparse(ReadOnlySpan<byte> source,Span<byte> pixels,int width,CancellationToken token)
    {
        pixels.Fill(255);
        var bits=new BurikoBits(source);
        int cursor=0,operations=0;
        while(cursor<pixels.Length && bits.Remaining>7)
        {
            if((operations++&4095)==0)token.ThrowIfCancellationRequested();
            int skip=bits.Take(2);
            if(skip==2)skip=bits.Take(2)+2;
            else if(skip==3)
            {
                int n=3;
                while(bits.Take(1)!=0)Need(++n<24);
                skip=(1<<n|bits.Take(n))-2;
            }
            Need(skip<(pixels.Length-cursor)/3);
            cursor+=skip*3;
            for(int i=0;i<3;i++)pixels[cursor+i]=(byte)bits.Take(8);
            if(bits.Take(1)!=0)
            {
                int position=cursor;
                while(true)
                {
                    int step=bits.Take(2);
                    if(step==0)
                    {
                        if(bits.Take(1)==0)break;
                        step=bits.Take(1)!=0?2:-2;
                    }
                    else step-=2;
                    position+=3*(width+step);
                    Need(position<=pixels.Length-3);
                    pixels.Slice(cursor,3).CopyTo(pixels.Slice(position,3));
                }
            }
            cursor+=3;
        }
        Need(operations>0);
        byte b=0,g=0,r=0;
        for(int i=0;i<pixels.Length;i+=3)
        {
            if((i&65535)==0)token.ThrowIfCancellationRequested();
            if(pixels[i]==255 && pixels[i+1]==255 && pixels[i+2]==255)
            {
                pixels[i]=b;
                pixels[i+1]=g;
                pixels[i+2]=r;
            }
            else
            {
                b=pixels[i];
                g=pixels[i+1];
                r=pixels[i+2];
            }
        }
    }

    private static byte ReadByte(Stream stream)
    {
        int value=stream.ReadByte();
        Need(value>=0);
        return (byte)value;
    }

    private static byte ReadByte(ReadOnlySpan<byte> source,ref int at)
    {
        Need(at<source.Length);
        return source[at++];
    }

    private static int ReadWord(ReadOnlySpan<byte> source,ref int at)
    {
        Need(at<=source.Length-2);
        int value=U(source,at);
        at+=2;
        return value;
    }
}
