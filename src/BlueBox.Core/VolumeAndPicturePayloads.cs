namespace BlueBox.Core;

internal static partial class LegacyArchives
{
    private static byte[] ReadLegacyResourcePayload(byte[] bytes,Entry entry,CancellationToken token)
    {
        switch(entry.Method)
        {
            case Storage.SgsDistance:
            case Storage.PonytailLz:
                return DecodeDistanceRuns(bytes,entry.Expanded,entry.Method==Storage.PonytailLz,token);
            case Storage.DiceLz:
                return DecodeDice(bytes,entry.Expanded,token);
            case Storage.YkRotate:
                return RotateRune(bytes,entry.Expanded,token);
            case Storage.MissingBm:
                byte[] image=new byte[bytes.Length+2];
                "BM"u8.CopyTo(image);
                bytes.CopyTo(image,2);
                return image;
            case Storage.ParsleyBitmap:
                return LegacyPictures.ReadParsleyPng(bytes,entry.Frame!.Width,entry.Frame.Height,token);
            case Storage.MusicaFrame:
                int w=entry.Frame!.Width,h=entry.Frame.Height;
                byte[] raw=LegacyCompression.Inflate(bytes,token,checked(4*w*h));
                return PgdPng.Encode(new(){Width=w,Height=h,Bgra=raw},token);
            default: throw new InvalidDataException("此封包缺少载荷实现");
        }
    }

    private static byte[] RotateRune(byte[] bytes,int key,CancellationToken token)
    {
        for(int i=0;i<bytes.Length;i++)
        {
            if((i&0xffff)==0)token.ThrowIfCancellationRequested();
            uint r=unchecked((uint)(92*key*i*(i+key)));
            int shift=7-(int)(r%7);
            int value=bytes[i];
            bytes[i]=(byte)((value<<shift)|(value>>(8-shift)));
        }
        return bytes;
    }

    private static byte[] DecodeDistanceRuns(ReadOnlySpan<byte> src,int length,bool ponytail,CancellationToken token)
    {
        var output=new byte[length];
        int input=0,outAt=0;
        while(outAt<length)
        {
            token.ThrowIfCancellationRequested();
            Check(input<src.Length);
            int mask=src[input++];
            for(int bit=0;bit<8 && outAt<length;bit++)
            {
                bool set=(mask&(1<<(ponytail?bit:7-bit)))!=0;
                if(set==ponytail)
                {
                    Check(input<src.Length);
                    output[outAt++]=src[input++];
                    continue;
                }
                Check(input<=src.Length-2);
                int value=U16(src[input..]);
                input+=2;
                int distance=ponytail?(value>>5)+1:value&4095;
                int count=ponytail?Math.Min((value&31)+3,length-outAt):(value>>12)+1;
                Check(distance>0 && distance<=outAt && count<=length-outAt);
                int end=outAt+count;
                for(;outAt<end;outAt++)output[outAt]=output[outAt-distance];
            }
        }
        return output;
    }

    private static byte[] DecodeDice(ReadOnlySpan<byte> src,int length,CancellationToken token)
    {
        byte[] output=new byte[length],ring=new byte[2048];
        int at=0,head=0x7ef,read=0;
        while(at<length)
        {
            token.ThrowIfCancellationRequested();
            Check(read<src.Length);
            int flags=src[read++];
            for(int bit=0;bit<8 && at<length;bit++)
            {
                Check(read<src.Length);
                if((flags&(1<<bit))!=0)Write(src[read++]);
                else
                {
                    Check(read<=src.Length-2);
                    int code=U16(src[read..]);
                    read+=2;
                    int offset=(code&255)|((code>>4)&0xf00);
                    int count=2+((code>>8)&15);
                    Check(count<=length-at);
                    for(int i=0;i<count;i++)Write(ring[offset++&2047]);
                }
            }
        }
        return output;

        void Write(byte value)
        {
            output[at++]=value;
            ring[head++&2047]=value;
        }
    }

    private static IEnumerable<string> ApricotParts(string path,bool contiguous=true)
    {
        for(int i=1;i<100;i++)
        {
            string part=Path.ChangeExtension(path,FormattableString.Invariant($".a{i:D2}"));
            if(File.Exists(part) && (File.GetAttributes(part)&FileAttributes.ReparsePoint)==0)yield return part;
            else if(contiguous)yield break;
        }
    }

    private static void ApricotVolumes(DirectoryReader reader)
    {
        int stored=OutputLength(reader.Dword(8));
        long floor=reader.Dword(16);
        Check(32L+stored<=floor && floor<=reader.Length);
        byte[] table=LegacyCompression.Inflate(reader.Read(32,stored),reader.Cancellation);
        var volumes=new List<(string Path,long Start,long End)>{(reader.PathName,0,reader.Length)};
        foreach(string path in ApricotParts(reader.PathName))
        {
            long start=volumes[^1].End,length=new FileInfo(path).Length;
            Check(length>0);
            volumes.Add((path,start,checked(start+length)));
        }
        bool available=false;
        for(int at=0;at<table.Length;)
        {
            reader.Cancellation.ThrowIfCancellationRequested();
            Check(at<=table.Length-530);
            var row=table.AsSpan(at);
            int width=checked((int)U32(row));
            Check(width is >=530 and <=1028 && (width&1)==0 && width<=row.Length);
            at+=width;
            if(U32(row[4..])!=0)continue;
            long relative=Offset64(row[8..]),length=U32(row[20..]),raw=U32(row[24..]);
            Check(relative>=0 && length>0);
            long start=checked(floor+relative),end=checked(start+length);
            string name=Unicode.GetString(row[528..width]);
            if(end>volumes[^1].End)
            {
                reader.Add(name,0,0,Storage.EpkMissing);
                continue;
            }
            var slices=new List<SourceRegion>();
            foreach(var volume in volumes)
            {
                long from=Math.Max(start,volume.Start),to=Math.Min(end,volume.End);
                if(from<to)slices.Add(new(volume.Path,from-volume.Start,to-from));
            }
            bool compressed=length!=raw;
            reader.Add(name,start,length,compressed?Storage.SplitZlib:Storage.Plain,compressed?OutputLength((uint)raw):0,regions:slices);
            available=true;
        }
        Check(available);
    }

    private static byte[] ReadSplitZlib(Entry entry,CancellationToken token)
    {
        Check(entry.Length is >0 and <=LegacyCompression.MaxOutput);
        byte[] stored=new byte[(int)entry.Length];
        int cursor=0;
        foreach(var region in entry.Regions!)
        {
            token.ThrowIfCancellationRequested();
            using var stream=File.OpenRead(region.Path);
            Check(region.Offset>=0 && region.Offset<=stream.Length-region.Length && region.Length<=stored.Length-cursor);
            stream.Position=region.Offset;
            int length=(int)region.Length;
            stream.ReadExactly(stored.AsSpan(cursor,length));
            cursor+=length;
        }
        Check(cursor==stored.Length);
        return LegacyCompression.Inflate(stored,token,entry.Expanded);
    }
}

internal static partial class LegacyPictures
{
    internal static byte[] ReadParsleyPng(byte[] stored,int w,int h,CancellationToken token)
    {
        PixelCount(w,h);
        int pitch=(w+3)&~3,pixels=checked(pitch*h);
        var raw=LegacyCompression.Lzss(stored,token,1024+pixels,budget:MaxBytes);
        return FromPalette(w,h,raw.AsSpan(1024),raw.AsSpan(0,1024),pitch,token).Body;
    }
}
