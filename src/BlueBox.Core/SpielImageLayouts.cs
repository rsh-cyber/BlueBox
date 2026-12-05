namespace BlueBox.Core;

internal static partial class LegacyPictures
{
    private static (byte[] Body,string Ext) ReadSpielImage(byte[] data,CancellationToken token)
    {
        Need(data.Length>=32 && I(data,8)==1);
        int pos=I(data,16);
        Need(pos>=32 && pos<data.Length);
        return ReadSpielRaster(data.AsSpan(pos),U(data,24),U(data,26),data[30],data[31],token);
    }

    internal static (byte[] Body,string Ext) ReadSpielRaster(ReadOnlySpan<byte> body,int w,int h,int bpp,int compression,CancellationToken token,bool rgb=false)
    {
        Need(bpp is 24 or 32);
        int count=(bpp/8)*PixelCount(w,h);
        byte[] output=ExpandSpielBytes(body,count,compression,token);
        if(rgb && bpp==24)
            for(int i=0;i<output.Length;i+=3)
            {
                if((i&65535)==0)token.ThrowIfCancellationRequested();
                (output[i],output[i+2])=(output[i+2],output[i]);
            }
        return Raster(w,h,output,bpp/8,false,bpp==32,token);
    }

    internal static byte[] ExpandSpielBytes(ReadOnlySpan<byte> body,int count,int compression,CancellationToken token)
    {
        Need(count>0 && count<=LegacyCompression.MaxOutput);
        if(compression==0)
        {
            Need(body.Length>=count);
            return body[..count].ToArray();
        }
        var output=new byte[count];
        int cursor=0;
        if(compression is >=1 and <=4)ReadSpielRuns(body,ref cursor,output,compression,token);
        else if(compression==16)ReadSpielHuffman(body,output,token);
        else throw new InvalidDataException("Spiel 压缩代码待验证");
        return output;
    }

    private static void ReadSpielRuns(ReadOnlySpan<byte> source,ref int cursor,Span<byte> output,int channels,CancellationToken token)
    {
        for(int channel=0;channel<channels;channel++)
        {
            int at=channel;
            while(true)
            {
                token.ThrowIfCancellationRequested();
                Need(cursor<source.Length);
                int op=(sbyte)source[cursor++];
                if(op==0)break;
                int count=Math.Abs(op);
                Need(at+(long)(count-1)*channels<output.Length && cursor<=source.Length-(op>0?1:count));
                if(op>0)
                {
                    byte value=source[cursor++];
                    for(int i=0;i<count;i++,at+=channels)output[at]=value;
                }
                else for(int i=0;i<count;i++,at+=channels)output[at]=source[cursor++];
            }
            Need(at>=output.Length);
        }
    }

    private static void ReadSpielHuffman(ReadOnlySpan<byte> input,Span<byte> output,CancellationToken token)
    {
        Span<byte> frequency=stackalloc byte[256];
        int cursor=0;
        ReadSpielRuns(input,ref cursor,frequency,1,token);
        Span<int> weights=stackalloc int[513];
        var edges=new (int Left,int Right)[256];
        for(int i=0;i<256;i++)weights[i]=frequency[i];
        weights[256]=1;
        int root=257;
        while(true)
        {
            int left=-1,right=-1;
            for(int i=0;i<root;i++)
            {
                if(weights[i]==0)continue;
                if(left<0 || weights[i]<weights[left])
                {
                    right=left;
                    left=i;
                }
                else if(right<0 || weights[i]<weights[right])right=i;
            }
            if(right<0)
            {
                Need(left>=0);
                root=left;
                break;
            }
            Need(root<weights.Length);
            weights[root]=weights[left]+weights[right];
            edges[root-257]=(left,right);
            weights[left]=weights[right]=0;
            root++;
        }
        var bits=new BurikoBits(input[cursor..]);
        for(int i=0;i<output.Length;i++)
        {
            if((i&0xfff)==0)token.ThrowIfCancellationRequested();
            int node=root;
            while(node>=257)
            {
                var pair=edges[node-257];
                node=bits.Take(1)==0?pair.Left:pair.Right;
            }
            output[i]=(byte)node;
        }
    }
}

internal static partial class LegacyArchives
{
    private static void SpielDirectory(DirectoryReader reader)
    {
        int count=Count(reader.Dword(8));
        long end=16+16L*count;
        Check(end<reader.Length);
        for(int i=0;i<count;i++)
        {
            byte[] row=reader.Read(16+16L*i,16);
            long start=U32(row),size=U32(row.AsSpan(4));
            int w=U16(row.AsSpan(8)),h=U16(row.AsSpan(10)),depth=row[14],codec=row[15];
            Check(start>=end && size>0 && w>0 && h>0 && (long)w*h<=0x1000000 && depth is 24 or 32);
            reader.Add(AssetOrdinal(reader.Stem,i,4),start,size,Storage.SpielFrame,
                frame:new FrameGeometry(0,0,w,h,depth/8,codec));
        }
    }
}
