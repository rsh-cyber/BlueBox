using System.Buffers.Binary;

namespace BlueBox.Core;

internal static class BurikoImage
{
    private static InvalidDataException Invalid() => new("CompressedBG 结构或校验无效。");
    private static int U16(byte[] b,int i) => BinaryPrimitives.ReadUInt16LittleEndian(b.AsSpan(i));
    private static int I32(byte[] b,int i) => BinaryPrimitives.ReadInt32LittleEndian(b.AsSpan(i));

    private static int Varint(ReadOnlySpan<byte> b,ref int pos)
    {
        int value=0;
        for(int shift=0;shift<=28;shift+=7)
        {
            if ((uint)pos>=b.Length) throw Invalid();
            int n=b[pos++];
            if (shift==28 && n>7) throw Invalid();
            value|=(n&127)<<shift;
            if (n<128) return value;
        }
        throw Invalid();
    }

    private sealed class Tree
    {
        private readonly (int Left,int Right)[] nodes;
        private readonly int root, symbols;

        internal Tree(ReadOnlySpan<byte> data,ref int pos,int count,bool version2)
        {
            symbols=count; nodes=new (int,int)[count*2];
            var weights=new long[count*2]; var live=new bool[count*2];
            for(int i=0;i<count;i++) { weights[i]=Varint(data,ref pos); live[i]=weights[i]>0; }
            int total=count;
            int Select(int branch)
            {
                int best=Array.IndexOf(live,true,0,total);
                if (best<0) return -1;
                int first=version2 ? Math.Max(best+1,branch+1) : best+1;
                for (int i=first;i<total;i++)
                    if(live[i] && weights[i]<weights[best]) best=i;
                live[best]=false;
                return best;
            }
            do
            {
                int left=Select(0), right=Select(1);
                if(left<0) throw Invalid();
                if(right<0 && total!=count) { root=left; break; }
                nodes[total]=(left,right);
                weights[total]=weights[left]+(right<0?0:weights[right]);
                live[total++]=true;
            } while(true);
        }

        internal int Read(ref BurikoBits bits)
        {
            int n=root;
            while(n>=symbols) n=bits.Take(1)==0?nodes[n].Left:nodes[n].Right;
            return n>=0?n:throw Invalid();
        }
    }

    internal static PgdRaster Decode(byte[] b,CancellationToken token)
    {
        if(b.Length<48 || !b.AsSpan().StartsWith("CompressedBG___\0"u8)) throw Invalid();
        int w=U16(b,16),h=U16(b,18),depth=I32(b,20),version=U16(b,46),size=I32(b,40);
        if(w==0 || h==0 || (long)((w+7)&~7)*((h+7)&~7)>PgdDecoder.MaxPixels ||
            size<=0 || size>65536 || size>b.Length-48) throw Invalid();
        var table=new byte[size];
        uint key=unchecked((uint)I32(b,36));
        byte sum=0,xor=0;
        for(int i=0;i<size;i++)
        {
            byte v=BurikoDsc.RestoreByte(b[48+i],ref key);
            table[i]=v; sum=unchecked((byte)(sum+v)); xor^=v;
        }
        if(sum!=b[44] || xor!=b[45]) throw Invalid();
        byte[] bgra=version switch {
            0 or 1 when depth is 8 or 24 or 32 => Predictive(b,table,w,h,depth/8,token),
            2 when depth is 8 or 24 or 32 => Transform(b,table,w,h,depth,token),
            _ => throw new InvalidDataException($"CompressedBG 版本 {version}、位深 {depth} 待支持。")
        };
        return new(){Width=w,Height=h,Bgra=bgra};
    }

    private static byte[] Predictive(byte[] b,byte[] table,int w,int h,int channels,CancellationToken token)
    {
        int p=0, size=I32(b,32);
        if(size<=0 || size>Math.Min(128_000_000L,3L*w*h*channels+32)) throw Invalid();
        var tree=new Tree(table,ref p,256,false);
        var bits=new BurikoBits(b.AsSpan(48+table.Length));
        var runs=new byte[size];
        for(int i=0;i<size;i++)
        {
            if((i&65535)==0) token.ThrowIfCancellationRequested();
            runs[i]=(byte)tree.Read(ref bits);
        }
        var pixels=new byte[w*h*channels];
        p=0; int written=0;
        for(bool literal=true;written<pixels.Length;literal=!literal)
        {
            int length=Varint(runs,ref p);
            if(length>pixels.Length-written) throw Invalid();
            if(literal)
            {
                if(length>runs.Length-p) throw Invalid();
                runs.AsSpan(p,length).CopyTo(pixels.AsSpan(written));p+=length;
            }
            written+=length;
        }
        var bgra=new byte[w*h*4];
        for(int y=0;y<h;y++)
        {
            token.ThrowIfCancellationRequested();
            for(int x=0;x<w;x++)
            {
                int i=(y*w+x)*channels, dst=(y*w+x)*4;
                for(int c=0;c<channels;c++)
                {
                    int left=x>0?pixels[i+c-channels]:0, up=y>0?pixels[i+c-w*channels]:0;
                    pixels[i+c]=unchecked((byte)(pixels[i+c]+((left+up)>>(x>0 && y>0?1:0))));
                }
                bgra[dst]=pixels[i]; bgra[dst+1]=pixels[i+(channels==1?0:1)];
                bgra[dst+2]=pixels[i+(channels==1?0:2)]; bgra[dst+3]=channels==4?pixels[i+3]:(byte)255;
            }
        }
        return bgra;
    }

    private static int Signed(ref BurikoBits bits,int width)
    {
        if(width==0) return 0;
        int value=bits.Take(width);
        return value<(1<<(width-1))?value-((1<<width)-1):value;
    }

    // Separable inverse cosine transform, with quantization in natural order.
    private static readonly double[] Basis=Enumerable.Range(0,64).Select(i=>
        (i%8==0?Math.Sqrt(0.5):1)*Math.Cos((2*(i/8)+1)*(i%8)*Math.PI/16)).ToArray();
    private static readonly int[] Zigzag=Enumerable.Range(0,64).OrderBy(i=>i/8+i%8)
        .ThenBy(i=>(i/8+i%8)%2==0?-i/8:i/8).ToArray();

    private static void Inverse(ReadOnlySpan<int> block, ReadOnlySpan<byte> quant, Span<byte> plane)
    {
        Span<double> temp=stackalloc double[64];
        for(int row=0;row<8;row++)
        {
            var src=block.Slice(row*8,8);
            if(src[1..].IndexOfAnyExcept(0)<0) { temp.Slice(row*8,8).Fill(src[0]*quant[row*8]*Basis[0]); continue; }
            for(int x=0;x<8;x++)
            {
                double sum=0;
                for(int u=0;u<8;u++) sum+=src[u]*quant[row*8+u]*Basis[x*8+u];
                temp[row*8+x]=sum;
            }
        }
        for(int y=0;y<8;y++)
            for(int x=0;x<8;x++)
            {
                double sum=0;
                for(int v=0;v<8;v++) sum+=temp[v*8+x]*Basis[y*8+v];
                plane[y*8+x]=(byte)Math.Clamp(128+((int)(sum*2)>>3),0,255);
            }
    }

    private static byte[] Transform(byte[] b,byte[] table,int w,int h,int depth,CancellationToken token)
    {
        if(table.Length<128) throw Invalid();
        int origin=48+table.Length,p=origin,cols=(w+7)/8,rows=(h+7)/8;
        var dc=new Tree(b,ref p,16,true);
        var ac=new Tree(b,ref p,176,true);
        int offsetCount=depth==32?rows+1:rows;
        if(offsetCount*4>b.Length-p) throw Invalid();
        int dataStart=p+offsetCount*4,channels=depth==8?1:3;
        var positions=new int[rows+1];
        for(int r=0;r<=rows;r++)
        {
            int rel=r<offsetCount?I32(b,p+4*r):-1;
            long offset=(long)origin+rel;
            if (r==rows && rel==-1) offset=b.Length;
            if(offset<dataStart || offset>b.Length || (r>0 && offset<positions[r-1])) throw Invalid();
            positions[r]=(int)offset;
        }
        var bgra=new byte[w*h*4];
        var coeff=new int[cols*channels*64]; var planes=new byte[channels*64];
        for(int r=0;r<rows;r++)
        {
            token.ThrowIfCancellationRequested();
            var row=b.AsSpan(positions[r],positions[r+1]-positions[r]);
            int start=(cols+7)/8;
            if(Varint(row,ref start)!=coeff.Length) throw Invalid();
            var bits=new BurikoBits(row[start..]); Array.Clear(coeff);
            int previous=0;
            for(int i=0;i<coeff.Length;i+=64)
            {
                previous+=Signed(ref bits,dc.Read(ref bits));
                if(previous is <short.MinValue or >short.MaxValue) throw Invalid();
                coeff[i]=previous;
            }
            bits.Align();
            for(int i=0;i<coeff.Length;i+=64)
            {
                for(int k=1;k<64;)
                {
                    int code=ac.Read(ref bits);
                    if(code==0) break;
                    if(code==15) { k+=16; if(k>64) throw Invalid(); continue; }
                    k+=code&15;
                    if(k>=64) throw Invalid();
                    coeff[i+Zigzag[k++]]=Signed(ref bits,code>>4);
                }
            }
            for(int col=0;col<cols;col++)
            {
                for(int c=0;c<channels;c++)
                    Inverse(coeff.AsSpan(64*(c*cols+col),64),table.AsSpan(c==0?0:64,64),planes.AsSpan(c*64,64));
                for(int y=0;y<Math.Min(8,h-r*8);y++)
                    for(int x=0;x<Math.Min(8,w-col*8);x++)
                    {
                        int dst=4*((r*8+y)*w+col*8+x), t=y*8+x, luma=planes[t];
                        double cb=channels==1?0:planes[64+t]-128, cr=channels==1?0:planes[128+t]-128;
                        bgra[dst]=(byte)Math.Clamp(luma+1.772*cb,0,255);
                        bgra[dst+1]=(byte)Math.Clamp(luma-.344136*cb-.714136*cr,0,255);
                        bgra[dst+2]=(byte)Math.Clamp(luma+1.402*cr,0,255);
                        bgra[dst+3]=255;
                    }
            }
        }
        if(depth==32 && positions[rows]!=b.Length) Alpha(b.AsSpan(positions[rows]),bgra,w,h,cols*8,rows*8,token);
        return bgra;
    }

    private static void Alpha(ReadOnlySpan<byte> data,byte[] bgra,int w,int h,int stride,int rows,CancellationToken token)
    {
        if(data.Length<4) throw Invalid();
        int mode=BinaryPrimitives.ReadInt32LittleEndian(data);
        if(mode==0) return;
        if(mode!=1) throw Invalid();
        byte[] plane=new byte[stride*rows];
        int p=4, pos=0;
        while(pos<plane.Length)
        {
            if(p>=data.Length) throw Invalid();
            int control=data[p++];
            for(int bit=0;bit<8 && pos<plane.Length;bit++)
            {
                if((control&(1<<bit))==0)
                {
                    if(p==data.Length) throw Invalid();
                    plane[pos++]=data[p++]; continue;
                }
                if(data.Length-p<2) throw Invalid();
                int word=BinaryPrimitives.ReadUInt16LittleEndian(data[p..]);p+=2;
                int x=((word&63)^32)-32, y=(word>>6)&7;
                int distance=-(x+(y==0?0:y-8)*stride), count=(word>>9)+3;
                if(distance<=0 || distance>pos || count>plane.Length-pos) throw Invalid();
                for(int j=0;j<count;j++,pos++) plane[pos]=plane[pos-distance];
            }
        }
        for(int y=0;y<h;y++)
        {
            token.ThrowIfCancellationRequested();
            for(int x=0;x<w;x++) bgra[(y*w+x)*4+3]=plane[y*stride+x];
        }
    }
}
