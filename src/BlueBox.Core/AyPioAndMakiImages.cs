namespace BlueBox.Core;

internal static partial class LegacyPictures
{
    private static string? AyPioCandidate(ReadOnlySpan<byte> head,string ext,long size)
    {
        if(size>0x118 && head.StartsWith("PDT\0"u8) && I(head,4)==0x118)return "PDT/BMP";
        if(ext is not (".pdt" or ".anm") || head.Length<41 || head[0] is not (0x34 or 0x35))return null;
        bool version5=head[0]==0x35;
        int at=version5?33:35;
        if(head.Length<at+8)return null;
        int columns=U(head,at+4)-U(head,at)+1;
        int rows=U(head,at+6)-U(head,at+2)+1;
        return columns>0 && columns<=(version5?80:256) && rows>0 && rows<=(version5?1024:512)?
            version5?"PDT/5":"PDT/UK2":null;
    }

    internal static (byte[] Body,string Ext) ReadAyPioPdt(byte[] file,bool version5,CancellationToken token,out int x,out int y)
    {
        Need(file.Length>(version5?41:43) && file[0]==(version5?0x35:0x34));
        int bounds=version5?33:35;
        int left=U(file,bounds),right=U(file,bounds+4),bottom=U(file,bounds+6);
        y=U(file,bounds+2);
        x=left*8;
        int w=(right-left+1)*8,h=bottom-y+1;
        if(!version5)h=(h+1)&~1;
        Need(w>0 && w<=(version5?640:2048) && h>0 && h<=(version5?1024:512));
        byte[] palette=new byte[64];
        for(int i=0;i<16;i++)
        {
            int color=U(file,1+2*i);
            palette[i*4]=(byte)((color&15)*17);
            palette[i*4+1]=(byte)(((color>>8)&15)*17);
            palette[i*4+2]=(byte)(((color>>4)&15)*17);
        }
        byte[] pixels=version5?ReadPdtPredictors(file.AsSpan(41),w,h,token):
            ReadPdtColumns(file,w,h,token);
        return FromPalette(w,h,pixels,palette,w,token,false);
    }

    private static byte[] ReadPdtColumns(ReadOnlySpan<byte> file,int w,int h,CancellationToken token)
    {
        int stride=w/8,planeSize=stride*h,offset=43;
        byte[] planes=new byte[4*planeSize];
        for(int plane=0;plane<4;plane++)
        {
            for(int x=0;x<stride;x++)
            {
                token.ThrowIfCancellationRequested();
                int pos=plane*planeSize+x;
                for(int y=0;y<h;)
                {
                    int count=1;
                    byte first=ReadByte(file,ref offset),second;
                    if(first==file[33])
                    {
                        count=ReadByte(file,ref offset);
                        first=ReadByte(file,ref offset);
                        second=ReadByte(file,ref offset);
                    }
                    else if(first==file[34])
                    {
                        count=ReadByte(file,ref offset);
                        first=second=ReadByte(file,ref offset);
                    }
                    else second=ReadByte(file,ref offset);
                    Need(count>0 && 2*count<=h-y);
                    for(int pair=0;pair<count;pair++)
                    {
                        planes[pos]=first;
                        planes[pos+stride]=second;
                        pos+=2*stride;
                    }
                    y+=2*count;
                }
            }
        }
        byte[] indices=new byte[w*h];
        for(int y=0;y<h;y++)
        {
            token.ThrowIfCancellationRequested();
            for(int x=0;x<w;x++)
            {
                int rowByte=y*stride+x/8,mask=1<<(7-(x&7)),value=0;
                for(int c=0;c<4;c++)
                {
                    if((planes[c*planeSize+rowByte]&mask)!=0)value|=1<<c;
                }
                indices[y*w+x]=(byte)value;
            }
        }
        return indices;
    }

    private static byte[] ReadPdtPredictors(ReadOnlySpan<byte> source,int w,int h,CancellationToken token)
    {
        var input=new PdtLsb(source);
        byte[] history=new byte[1932],dictionary=new byte[17*16],indices=new byte[w*h];
        for(int i=0;i<dictionary.Length;i++)dictionary[i]=(byte)(i&15);
        byte last=0;
        for(int row=0;row<h;row++)
        {
            token.ThrowIfCancellationRequested();
            for(int col=0;col<w;)
            {
                int dest=1290+col;
                if(input.Next()==0)
                {
                    int predicted=PdtPrediction(history,col);
                    int count=input.CountZeros(15),reference=16*predicted;
                    last=dictionary[reference+count];
                    Span<byte> ranks=dictionary.AsSpan(reference,16);
                    ranks[..count].CopyTo(ranks[1..]);
                    ranks[0]=last;
                    history[dest]=last;
                    col++;
                }
                else if(input.Next()==0)
                {
                    history[dest]=last=PdtPrediction(history,col);
                    col++;
                }
                else if(input.Next()==0)
                {
                    int count=2*(input.RunCode()+1);
                    Need(count<=w-col);
                    last=history[dest-1];
                    for(int i=0;i<count;i++)history[dest+i]=history[dest+i-2];
                    col+=count;
                }
                else
                {
                    int count=2+input.RunCode();
                    Need(count<=w-col);
                    history.AsSpan(dest,count).Fill(last);
                    col+=count;
                }
            }
            history.AsSpan(1290,w).CopyTo(indices.AsSpan(row*w,w));
            history.AsSpan(644,1288).CopyTo(history);
        }
        return indices;
    }

    private static byte PdtPrediction(ReadOnlySpan<byte> history,int x)
    {
        byte first=history[x+647],previous=history[x+2];
        if(history[x+4]==first || previous==first)return first;
        byte adjacent=history[x+645];
        return adjacent!=previous && history[x]!=adjacent?previous:adjacent;
    }

    private ref struct PdtLsb(ReadOnlySpan<byte> input)
    {
        private readonly ReadOnlySpan<byte> data=input;
        private int offset;
        internal int Next()
        {
            Need(offset/8<data.Length);
            int value=(data[offset>>3]>>(offset&7))&1;
            offset++;
            return value;
        }
        internal int CountZeros(int limit)
        {
            int count=0;
            while(Next()==0)Need(++count<=limit);
            return count;
        }
        internal int RunCode()
        {
            int count=CountZeros(10);
            if(count==0)return 0;
            int value=(1<<count)-1;
            for(int i=count;i>=0;i--)value+=Next()<<i;
            return value;
        }
    }

    private static (byte[] Body,string Ext) ReadAyPioWrappedBitmap(byte[] file,CancellationToken token)
    {
        var (main,w,h,at)=ReadPdtBitmapPart(file,0,token);
        if(at>file.Length-4 || !file.AsSpan(at).StartsWith("PDT\0"u8))return Encode(w,h,main,token);
        var (mask,mw,mh,_)=ReadPdtBitmapPart(file,at,token);
        for(int y=0;y<h;y++)
        {
            token.ThrowIfCancellationRequested();
            for(int x=0;x<w;x++)
            {
                byte alpha=0;
                if(x<mw && y<mh)
                {
                    int i=(y*mw+x)*4;
                    alpha=mask[i];
                    if(mask[i+1]!=alpha || mask[i+2]!=alpha)
                        throw new InvalidDataException("PDT 的彩色透明度附块待核。");
                }
                main[4*(y*w+x)+3]=alpha;
            }
        }
        return Encode(w,h,main,token);
    }

    private static (byte[] Pixels,int Width,int Height,int Next) ReadPdtBitmapPart(byte[] file,int part,CancellationToken token)
    {
        var source=file.AsSpan(part);
        Need(source.Length>=24 && source.StartsWith("PDT\0"u8) && I(source,4)==0x118);
        int length=I(source,8),packed=I(source,12),byteOffset=I(source,16),bitOffset=I(source,20);
        Need(length is >=54 and <=MaxBytes && packed<=source.Length && bitOffset>=24 &&
            bitOffset<byteOffset && byteOffset<packed);
        var flags=new PdtWordFlags(source[bitOffset..byteOffset]);
        var data=source[byteOffset..packed];
        int at=0,pos=0,commands=0;
        byte last=0;
        byte[] bitmap=new byte[length];
        while(pos<length)
        {
            if((commands++&4095)==0)token.ThrowIfCancellationRequested();
            switch(flags.Unary(3))
            {
                case 0:
                    bitmap[pos++]=last=ReadByte(data,ref at);
                    break;
                case 1:
                    int distance=flags.Number(),count=flags.Number();
                    Need(distance<=pos && count<=length-pos);
                    for(int i=0;i<count;i++,pos++)bitmap[pos]=bitmap[pos-distance];
                    break;
                case 2:
                    int cells=flags.Number(),pitch=flags.Number();
                    Need(cells<=pos && (long)cells*pitch<=length-pos);
                    int read=pos-cells;
                    for(int i=0;i<pitch;i+=cells)
                    {
                        int dest=pos+i*cells;
                        Need(cells<=length-dest);
                        for(int j=0;j<cells;j++)bitmap[dest+j]=bitmap[read+j];
                    }
                    pos+=cells*pitch;
                    break;
                case 3:
                    bitmap[pos++]=last;
                    break;
            }
        }
        Need(bitmap.AsSpan().StartsWith("BM"u8) && I(bitmap,2)==length && I(bitmap,14)>=40 &&
            I(bitmap,14)<=length-14 && U(bitmap,26)==1 && U(bitmap,28) is 1 or 4 or 8 or 16 or 24 or 32 &&
            I(bitmap,30) is 0 or 3);
        int width=I(bitmap,18),signedHeight=I(bitmap,22);
        Need(signedHeight!=int.MinValue);
        int height=Math.Abs(signedHeight);
        PixelCount(width,height);
        int pix=I(bitmap,10);
        Need(pix>=14+I(bitmap,14) && pix<=length && ((long)width*U(bitmap,28)+31)/32*4*height<=length-pix);
        return (HgJpeg.Decode(bitmap,width,height),width,height,part+packed);
    }

    private ref struct PdtWordFlags(ReadOnlySpan<byte> input)
    {
        private readonly ReadOnlySpan<byte> data=input;
        private int at,bits;
        private uint word;
        private int Next()
        {
            if(bits==0)
            {
                Need(at<=data.Length-4);
                word=System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(data[at..]);
                at+=4;
                bits=32;
            }
            int bit=(int)(word>>31);
            word<<=1;
            bits--;
            return bit;
        }

        internal int Unary(int limit)
        {
            int count=0;
            while(Next()!=0)Need(++count<=limit);
            return count;
        }

        internal int Number()
        {
            int n=Unary(24),value=1;
            for(int i=0;i<n;i++)value=(value<<1)|Next();
            return value;
        }
    }

    internal static (byte[] Body,string Ext) ReadMakiMag(byte[] file,CancellationToken token,out int x,out int y)
    {
        var data=file.AsSpan();
        Need(data.Length>=64 && data.StartsWith("MAKI02  "u8));
        int comment=data[8..64].IndexOf((byte)26);
        Need(comment>=0);
        int head=9+comment;
        Need(head<=data.Length-32);
        x=U(data,head+4);
        y=U(data,head+6);
        int w=U(data,head+8)-x+1,h=U(data,head+10)-y+1,colors=(data[head+3]&128)!=0?256:16;
        int pixels=PixelCount(w,h);
        int block=colors==16?8:4;
        Need(w%block==0);
        int begin=head+32,flag=checked(head+I(data,head+12)),changes=checked(head+I(data,head+16)),
            words=checked(head+I(data,head+24));
        Need(flag>=begin+colors*3 && changes>flag && words>=changes && words<=data.Length);
        byte[] palette=new byte[4*colors];
        for(int i=0;i<colors;i++)
        {
            palette[4*i]=data[begin+3*i+2];
            palette[4*i+1]=data[begin+3*i];
            palette[4*i+2]=data[begin+3*i+1];
        }
        var flags=new BurikoBits(data[flag..changes]);
        Span<byte> modes=new byte[w/block];
        int stride=2*w/block;
        ushort[] encoded=new ushort[stride*h];
        byte[] indices=new byte[pixels];
        ReadOnlySpan<int> dx=[0,1,2,4,0,1,0,1,2,0,1,2,0,1,2,0];
        ReadOnlySpan<int> dy=[0,0,0,0,1,1,2,2,2,4,4,4,8,8,8,16];
        for(int row=0;row<h;row++)
        {
            token.ThrowIfCancellationRequested();
            for(int col=0;col<modes.Length;col++)
            {
                if(flags.Take(1)!=0)
                {
                    Need(changes<words);
                    modes[col]^=data[changes++];
                }
                for(int part=0;part<2;part++)
                {
                    int code=part==0?modes[col]>>4:modes[col]&15;
                    int word=row*stride+2*col+part;
                    ushort value;
                    if(code==0)value=(ushort)ReadWord(data,ref words);
                    else
                    {
                        int prior=word-dx[code]-dy[code]*stride;
                        Need(prior>=0 && prior<word);
                        value=encoded[prior];
                    }
                    encoded[word]=value;
                    int dst=word*(block/2);
                    int low=value&255,high=value>>8;
                    if(colors==256)
                    {
                        indices[dst]=(byte)low;
                        indices[dst+1]=(byte)high;
                    }
                    else
                    {
                        indices[dst]=(byte)(low>>4);
                        indices[dst+1]=(byte)(low&15);
                        indices[dst+2]=(byte)(high>>4);
                        indices[dst+3]=(byte)(high&15);
                    }
                }
            }
        }
        return FromPalette(w,h,indices,palette,w,token,false);
    }
}
