namespace BlueBox.Core;

internal static partial class LegacyPictures
{
    internal sealed record TanTable(int Width,int Height,byte[] Colors,long[] Offsets);

    internal static TanTable ReadTanTable(Stream input,CancellationToken token)
    {
        int keys=U(ReadFrameBytes(input,0,2),0);
        Need(keys is >0 and <=32767);
        long head=2+4L*keys;
        var layout=ReadFrameBytes(input,head,1030);
        int w=U(layout,0),h=U(layout,2),count=U(layout,1028);
        PixelCount(w,h);
        Need(count is >0 and <=32767);
        var index=ReadFrameBytes(input,head+1030,4*count);
        long first=head+1030+4L*count;
        long[] offsets=new long[count];
        for(int i=0;i<count;i++)
        {
            token.ThrowIfCancellationRequested();
            long offset=first+unchecked((uint)I(index,4*i));
            Need(offset<input.Length && (i==0 || offset>offsets[i-1]));
            offsets[i]=offset;
        }
        return new(w,h,layout.AsSpan(4,1024).ToArray(),offsets);
    }

    internal static byte[] ApplyTanFrame(ReadOnlySpan<byte> commands,int count,byte[]? previous,CancellationToken token)
    {
        byte[] pixels=previous==null?new byte[count]:(byte[])previous.Clone();
        for(int at=0,offset=0;offset<count;)
        {
            token.ThrowIfCancellationRequested();
            Need(at<commands.Length);
            int method=commands[at++];
            if(method>=5)
            {
                int size=method-4;
                Need(size<=count-offset && size<=commands.Length-at);
                commands.Slice(at,size).CopyTo(pixels.AsSpan(offset,size));
                at+=size;
                offset+=size;
                continue;
            }
            Need(at<=commands.Length-(method==4?2:1));
            int n=method==4?U(commands,at):commands[at];
            at+=method==4?2:1;
            Need(n<=count-offset);
            if(method<=2)
            {
                Need(at<=commands.Length-(method==2?2:1));
                if(method==0)
                {
                    pixels.AsSpan(offset,n).Fill(commands[at++]);
                    offset+=n;
                    continue;
                }
                int distance=method==2?U(commands,at):commands[at];
                at+=method==2?2:1;
                Need(distance>0 && distance<=offset);
                for(int end=offset+n;offset<end;offset++)pixels[offset]=pixels[offset-distance];
            }
            else offset+=n;
        }
        return pixels;
    }

    internal static (byte[] Body,string Ext) TanPng(int w,int h,byte[] indices,byte[] palette,CancellationToken token)=>
        FromPalette(w,h,indices,palette,w,token,false);

    private static (byte[] Body,string Ext) ReadTanStill(byte[] data,CancellationToken token,bool singleRaster=false)
    {
        using var input=new MemoryStream(data,false);
        var table=ReadTanTable(input,token);
        if(singleRaster && table.Offsets.Length!=1)throw MultipleRasters();
        long finish=table.Offsets.Length==1?input.Length:table.Offsets[1];
        var body=data.AsSpan((int)table.Offsets[0],(int)(finish-table.Offsets[0]));
        var pixels=ApplyTanFrame(body,table.Width*table.Height,null,token);
        return TanPng(table.Width,table.Height,pixels,table.Colors,token);
    }
}

internal static partial class LegacyArchives
{
    private static void DoPaletteFrames(DirectoryReader reader)
    {
        using var input=File.OpenRead(reader.PathName);
        var table=LegacyPictures.ReadTanTable(input,reader.Cancellation);
        Check(table.Offsets.Length>1);
        var frame=new FrameGeometry(0,0,table.Width,table.Height,1);
        for(int i=0;i<table.Offsets.Length;i++)
        {
            long start=table.Offsets[i],end=i+1<table.Offsets.Length?table.Offsets[i+1]:reader.Length;
            reader.Add(AssetOrdinal(reader.Stem,i,2),start,end-start,Storage.TanFrame,i,
                mask:table.Colors,frame:frame);
        }
    }

    private static byte[] RestoreTanFrame(DirectoryReader reader,Entry entry,FrameSequence sequence,CancellationToken token)
    {
        Check(entry.Expanded==0 || sequence.Previous!=null);
        var frame=entry.Frame!;
        var commands=reader.Read(entry.Offset,checked((int)entry.Length),LegacyCompression.MaxOutput);
        byte[] indices=LegacyPictures.ApplyTanFrame(commands,frame.ByteCount,sequence.Previous,token);
        byte[] body=LegacyPictures.TanPng(frame.Width,frame.Height,indices,entry.Buffer!,token).Body;
        sequence.Previous=indices;
        return body;
    }
}
