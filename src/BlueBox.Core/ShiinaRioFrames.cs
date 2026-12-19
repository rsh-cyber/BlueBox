namespace BlueBox.Core;

internal static partial class LegacyPictures
{
    internal readonly record struct RioPlane(int Slot,long Start,int Width,int Height,int X,int Y,bool Delta);
    internal sealed record RioDirectory(RioPlane[] Frames,Dictionary<long,int> RepeatCounts);

    internal static RioDirectory ReadRioDirectory(Stream input,CancellationToken token,bool deltaCounts,bool singleRaster=false)
    {
        byte[] header=ReadFrameBytes(input,0,8);
        Need(header.AsSpan().StartsWith("S25\0"u8));
        int count=I(header,4);
        Need(count is >0 and <=200000 && 8L+4*count<input.Length);
        byte[] table=ReadFrameBytes(input,8,4*count);
        var frames=new List<RioPlane>();
        for(int i=0;i<count;i++)
        {
            token.ThrowIfCancellationRequested();
            long offset=unchecked((uint)I(table,i*4));
            if(offset==0)continue;
            if(singleRaster && frames.Count!=0)throw MultipleRasters();
            Need(offset>=8+4L*count);
            byte[] fields=ReadFrameBytes(input,offset,20);
            int w=I(fields,0),h=I(fields,4);
            PixelCount(w,h);
            Need(w<=32768 && h<=32768 && offset+20+4L*h<=input.Length);
            frames.Add(new(i,offset,w,h,I(fields,8),I(fields,12),I(fields,16)<0));
        }
        Need(frames.Count>0);
        var counts=new Dictionary<long,int>();
        if(deltaCounts && frames.Any(f=>f.Delta))
            foreach(var plane in frames)
            {
                token.ThrowIfCancellationRequested();
                var rows=ReadFrameBytes(input,plane.Start+20,4*plane.Height);
                for(int i=0;i<plane.Height;i++)
                {
                    long key=unchecked((uint)I(rows,4*i));
                    counts[key]=checked(counts.GetValueOrDefault(key)+1);
                }
            }
        return new(frames.ToArray(),counts);
    }

    internal static (byte[] Body,string Ext) ReadRioPlane(Stream input,RioPlane plane,Dictionary<long,int> counts,CancellationToken token)
    {
        byte[] output=new byte[4*PixelCount(plane.Width,plane.Height)];
        var rows=ReadFrameBytes(input,plane.Start+20,4*plane.Height);
        for(int y=0;y<plane.Height;y++)
        {
            token.ThrowIfCancellationRequested();
            long pos=unchecked((uint)I(rows,4*y));
            int wireLength=U(ReadFrameBytes(input,pos,2),0),pad=(int)(pos&1);
            Need(wireLength>pad);
            byte[] commands=ReadFrameBytes(input,pos+2+pad,wireLength-pad);
            int repeats=plane.Delta?counts.GetValueOrDefault(pos):0;
            ReadRioCommands(commands,output.AsSpan(4*y*plane.Width,4*plane.Width),repeats,token);
        }
        return Encode(plane.Width,plane.Height,output,token);
    }

    private static void ReadRioCommands(Span<byte> row,Span<byte> output,int repeats,CancellationToken token)
    {
        for(int p=0,dst=0;dst<output.Length;)
        {
            if((p&1)!=0)p++;
            Need(p<=row.Length-2);
            int operation=U(row,p);
            p+=2+((operation>>11)&3);
            int count=operation&2047,method=operation>>13;
            if(count==0)
            {
                Need(p<=row.Length-4);
                count=I(row,p);
                p+=4;
            }
            Need(count>0 && p<=row.Length);
            count=Math.Min(count,(output.Length-dst)/4);
            if(method is 2 or 3 or 4 or 5)
            {
                int channels=method is 2 or 3?3:4;
                bool multiple=(method&1)==0;
                int bytes=channels*(multiple?count:1);
                Need(bytes<=row.Length-p);
                var colors=row.Slice(p,bytes);
                if(multiple)
                {
                    for(int n=0;n<repeats;n++)
                    {
                        token.ThrowIfCancellationRequested();
                        for(int i=channels;i<colors.Length;i++)
                            colors[i]=unchecked((byte)(colors[i]+colors[i-channels]));
                    }
                }
                for(int i=0;i<count;i++)
                {
                    int source=multiple?channels*i:0;
                    if(channels==3)
                    {
                        colors.Slice(source,3).CopyTo(output.Slice(dst+4*i,3));
                        output[dst+4*i+3]=255;
                    }
                    else
                    {
                        colors.Slice(source+1,3).CopyTo(output.Slice(dst+4*i,3));
                        output[dst+4*i+3]=colors[source];
                    }
                }
                p+=bytes;
            }
            dst+=4*count;
        }
    }

    private static (byte[] Body,string Ext) ReadRioStill(byte[] input,CancellationToken token,bool singleRaster=false)
    {
        using var stream=new MemoryStream(input,false);
        var directory=ReadRioDirectory(stream,token,true,singleRaster);
        return ReadRioPlane(stream,directory.Frames[0],directory.RepeatCounts,token);
    }
}

internal static partial class LegacyArchives
{
    private static void RioArchiveFrames(DirectoryReader reader)
    {
        using var stream=File.OpenRead(reader.PathName);
        var frames=LegacyPictures.ReadRioDirectory(stream,reader.Cancellation,false).Frames.OrderBy(f=>f.Start).ToArray();
        for(int i=0;i<frames.Length;i++)
        {
            var plane=frames[i];
            long end=i+1<frames.Length?frames[i+1].Start:reader.Length;
            var frame=new FrameGeometry(plane.X,plane.Y,plane.Width,plane.Height,4,plane.Delta?1:0);
            string name=FormattableString.Invariant($"{reader.Stem}@{plane.Slot:D4}");
            reader.Add(name,plane.Start,end-plane.Start,Storage.RioFrame,plane.Slot,frame:frame);
        }
    }

    private static byte[] RestoreRioFrame(Stream source,Entry entry,LegacyPictures.RioDirectory directory,CancellationToken token)
    {
        var frame=entry.Frame!;
        var plane=new LegacyPictures.RioPlane(entry.Expanded,entry.Offset,frame.Width,frame.Height,frame.X,frame.Y,frame.Packing!=0);
        return LegacyPictures.ReadRioPlane(source,plane,directory.RepeatCounts,token).Body;
    }
}
