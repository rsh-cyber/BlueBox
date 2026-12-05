namespace BlueBox.Core;

internal static partial class LegacyArchives
{
    private static void NejiiPcm(DirectoryReader reader)
    {
        for(long at=0;at<reader.Length;)
        {
            var h=reader.Read(at,36);
            string name=CString(h.AsSpan(0,16));
            var format=h.AsSpan(16,16);
            int channels=U16(format[2..]),alignment=U16(format[12..]),bits=U16(format[14..]);
            uint rate=U32(format[4..]),bytesPerSecond=U32(format[8..]);
            long size=U32(h.AsSpan(32));
            Check(U16(format)==1 && channels is 1 or 2 && rate>0 && bits is 8 or 16 &&
                alignment==channels*bits/8 && bytesPerSecond==(long)rate*alignment && size>0 && size%alignment==0);
            reader.Add(name,at+36,size,Storage.WaveWithFormat,mask:format.ToArray());
            at+=36+size;
        }
    }

    private static readonly byte[] MinaBmpSuffix=".BMP"u8.ToArray();
    private static readonly byte[] MinaWaveSuffix=".WAV"u8.ToArray();

    private static bool MinaNamePrefix(ReadOnlySpan<byte> header,bool wave)
    {
        int start=wave?4:0;
        ReadOnlySpan<byte> suffix=wave?MinaWaveSuffix:MinaBmpSuffix;
        if(header.Length<=start+4)return false;
        var name=header[start..Math.Min(start+16,header.Length)];
        int zero=name.IndexOf((byte)0);
        return zero>4 && name[..zero].EndsWith(suffix);
    }

    private static void MinaRecords(DirectoryReader reader,string tag)
    {
        bool wave=tag=="PAK/MINA/WAV",script=tag=="PAK/MINA/SPT";
        if(!script)
            Check(MinaNamePrefix(reader.Read(0,(int)Math.Min(20,reader.Length)),wave));
        for(long at=0;at<reader.Length;)
        {
            long dataBytes=wave?reader.Dword(at):0;
            if(wave)at+=4;
            byte[] name=reader.Read(at,(int)Math.Min(35,reader.Length-at));
            int end=Array.IndexOf(name,(byte)0);
            Check(end>0);
            string text=Japanese.GetString(name,0,end);
            Check(text.Length<=16);
            at+=end+1;
            if(wave)
            {
                int formatSize=checked((int)reader.Dword(at));
                Check(formatSize is >=16 and <=4096 && (formatSize&1)==0);
                var format=reader.Read(at+4,formatSize);
                at+=4+formatSize;
                reader.Add(text,at,dataBytes,Storage.WaveWithFormat,mask:format);
                at+=dataBytes;
            }
            else if(script)
            {
                long size=reader.Dword(at);at+=4;
                reader.Add(text,at,size,Storage.MinaLines);
                at+=size;
            }
            else
            {
                byte[] head=reader.Read(at,9);
                int w=U16(head),h=U16(head.AsSpan(2));
                var frame=new FrameGeometry(0,0,w,h,(head[4]&1)==0?3:4);
                _=frame.ByteCount;
                long size=9L+U32(head.AsSpan(5));
                reader.Add(text,at,size,Storage.MinaPicture,frame:frame);
                at+=size;
            }
        }
    }

    private static byte[] RestoreMinaLines(byte[] data,CancellationToken token)
    {
        using var output=new MemoryStream(data.Length);
        for(int at=0;at<data.Length;)
        {
            token.ThrowIfCancellationRequested();
            int length=data[at]+1;
            at+=3;
            Check(length<=data.Length-at);
            for(int n=0;n<length;n++)output.WriteByte(SwapNibbles(data[at++]));
            output.Write("\r\n"u8);
        }
        return output.ToArray();
    }

    private static byte[] RestoreMinaPicture(byte[] data,FrameGeometry frame,CancellationToken token)
    {
        byte[] pixels=new byte[checked(frame.Width*frame.Height*4)];
        int position=9;
        bool masked=frame.Depth==4;
        for(int i=0;i<pixels.Length;)
        {
            token.ThrowIfCancellationRequested();
            byte alpha=255;
            int count=pixels.Length/4;
            if(masked)
            {
                Check(position<=data.Length-2);
                alpha=data[position++];
                count=data[position++];
                Check(count>0 && count<=(pixels.Length-i)/4);
            }
            for(int n=0;n<count;n++,i+=4)
            {
                if(alpha==0)continue;
                Check(position<=data.Length-3);
                pixels[i+2]=data[position++];
                pixels[i+1]=data[position++];
                pixels[i]=data[position++];
                pixels[i+3]=alpha;
            }
        }
        return PgdPng.Encode(new(){Width=frame.Width,Height=frame.Height,Bgra=pixels},token);
    }

    private static void PatisserieImages(DirectoryReader reader)
    {
        long end=8L+reader.Dword(4);
        Check(end<=reader.Length);
        int index=0;
        for(long at=8;at<end;)
        {
            byte[] header=reader.Read(at,20);
            var frame=new FrameGeometry(Signed(U32(header.AsSpan(4))),Signed(U32(header.AsSpan(8))),
                Signed(U32(header.AsSpan(12))),Signed(U32(header.AsSpan(16))),4);
            long size=20L+frame.ByteCount;
            Check(size<=end-at);
            reader.Add((index++).ToString("D4",System.Globalization.CultureInfo.InvariantCulture),
                at,size,Storage.PatisserieBgra,frame:frame);
            at+=size;
        }
    }

    private static byte[] RestorePatisseriePicture(byte[] data,FrameGeometry frame,CancellationToken token)=>
        PgdPng.Encode(new(){Width=frame.Width,Height=frame.Height,Bgra=data[20..]},token);

    private static void MngArchive(DirectoryReader reader)
    {
        using var input=File.OpenRead(reader.PathName);
        var frames=MngImageFiles.ReadFrames(input,reader.Cancellation);
        Check(frames.Count>1);
        for(int i=0;i<frames.Count;i++)
        {
            var f=frames[i];
            reader.Add(AssetOrdinal(reader.Stem,i,2)+".png",f.Start,f.Length,Storage.PrefixedFrame,
                mask:MngImageFiles.PngSignature.ToArray());
        }
    }
}
