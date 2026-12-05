using System.Buffers.Binary;
using System.Reflection.PortableExecutable;

namespace BlueBox.Core;

internal static partial class LegacyArchives
{
    private static void ReadGceArchive(DirectoryReader reader)
    {
        Check(reader.Length>=48 && reader.Dword(4)==0);
        long index=BinaryPrimitives.ReadInt64LittleEndian(reader.Read(8,8));
        var header=reader.Read(index,32);
        Check(index>=16 && At(header,"GCE3"u8));
        int count=Count(U32(header.AsSpan(24))),total=OutputLength(U32(header.AsSpan(8)));
        bool compressed=U32(header.AsSpan(4))==17;
        int prefix=compressed?40:32;
        Check(total>prefix);
        var table=reader.Read(index+prefix,total-prefix);
        if(compressed)
            table=ExpandGce(table,OutputLength(reader.Dword(index+32)),reader.Cancellation);
        int nameAt=32*count;
        long dataAt=16;
        Check(nameAt<=table.Length-2);
        for(int i=0;i<count;i++)
        {
            var row=table.AsSpan(32*i,32);
            Check(nameAt<=table.Length-2);
            int chars=U16(table.AsSpan(nameAt));
            nameAt+=2;
            Check(chars<=table.Length-nameAt);
            long packed=U32(row[24..]),length=U32(row[16..]);
            if(packed!=0)
            {
                Check(dataAt<=index-packed && chars>0);
                string name=CString(table.AsSpan(nameAt,chars));
                bool raw=packed==length,recognized=!raw && packed>=8 && At(reader.Read(dataAt,3),"GCE"u8);
                var method=raw?Storage.Plain:recognized && length is >0 and <=LegacyCompression.MaxOutput?Storage.GceStream:Storage.Unsupported;
                reader.Add(name,dataAt,packed,method,method==Storage.GceStream?(int)length:0);
                dataAt+=packed;
            }
            nameAt+=chars;
        }
    }

    private static byte[] ExpandGce(ReadOnlySpan<byte> source,int size,CancellationToken token)
    {
        Check(size is >0 and <=LegacyCompression.MaxOutput);
        var output=new byte[size];
        var history=new int[65536];
        int written=0;
        while(!source.IsEmpty)
        {
            token.ThrowIfCancellationRequested();
            Check(source.Length>=8);
            int n=OutputLength(U32(source[4..]));
            Check(n<=output.Length-written);
            if(At(source,"GCE0"u8))
            {
                Check(n<=source.Length-8);
                source.Slice(8,n).CopyTo(output.AsSpan(written));
                written+=n;
                source=source[(n+8)..];
                continue;
            }
            Check(source.Length>=24 && At(source,"GCE1"u8));
            int raw=checked((int)U32(source[12..])),flags=OutputLength(U32(source[20..]));
            Check(raw>=0 && raw<=source.Length-24 && flags<=source.Length-24-raw);
            var payload=source.Slice(24,raw);
            var control=new GceControl(source.Slice(24+raw,flags));
            int from=0,state=0,end=written+n;
            while(written<end)
            {
                token.ThrowIfCancellationRequested();
                int literal=control.Length(end-written);
                Check(literal<=payload.Length-from);
                for(int i=0;i<literal;i++)
                {
                    byte value=payload[from++];
                    history[state]=written;
                    state=(state<<8|value)&65535;
                    output[written++]=value;
                }
                if(written==end)break;
                int run=1+control.Length(end-written-1),at=history[state];
                Check(at>=0 && at<written);
                for(int i=0;i<run;i++)
                {
                    byte value=output[at++];
                    history[state]=written;
                    state=(state<<8|value)&65535;
                    output[written++]=value;
                }
            }
            Check(from==payload.Length);
            source=source[(24+raw+flags)..];
        }
        Check(written==size);
        return output;
    }

    private ref struct GceControl(ReadOnlySpan<byte> data)
    {
        private readonly ReadOnlySpan<byte> _data=data;
        private int _byte;
        private int _shift=7;

        private int Bit()
        {
            Check(_byte<_data.Length);
            int value=(_data[_byte]>>_shift)&1;
            if(--_shift<0)
            {
                _shift=7;
                _byte++;
            }
            return value;
        }

        internal int Length(int max)
        {
            if(Bit()==1)return 0;
            int extra=0;
            while(Bit()==0)
            {
                Check(extra<26);
                extra++;
            }
            int n=1;
            for(int i=0;i<extra;i++)n=(n<<1)|Bit();
            Check(n<=max);
            return n;
        }
    }

    private static readonly Lazy<(short[] Deltas,short[] Steps)> VafsTables=new(()=>{
        using var file=typeof(LegacyArchives).Assembly.GetManifestResourceStream("BlueBox.VafsWaveTable")
            ?? throw new InvalidDataException("VAFS 音频码表不可用");
        using var reader=new BinaryReader(file);
        var deltas=new short[16384];
        var steps=new short[256];
        for(int i=0;i<deltas.Length;i++)deltas[i]=reader.ReadInt16();
        for(int i=0;i<steps.Length;i++)steps[i]=reader.ReadInt16();
        return (deltas,steps);
    });

    private static void ReadVafs(DirectoryReader reader)
    {
        long start=reader.Dword(16);
        if(start==0 && reader.Stem.Equals("TP",StringComparison.OrdinalIgnoreCase))
        {
            ReadVafsVoices(reader);
            return;
        }

        int count=Whole(start-16,4);
        var table=reader.Read(16,4*count);
        var basename=reader.Stem.ToUpperInvariant();
        bool music=basename=="BGM";
        for(int i=0;i<count-1;i++)
        {
            reader.Cancellation.ThrowIfCancellationRequested();
            long pos=U32(table.AsSpan(i*4)),end=U32(table.AsSpan(4*i+4));
            if(pos==reader.Length || end==uint.MaxValue || end<pos)break;
            Check(pos>=start && end<=reader.Length);
            long size=end-pos;
            if(size<4)continue;
            var head=reader.Read(pos,(int)Math.Min(size,12));
            string name=$"{basename}#{i:D5}";
            string auto=reader.Auto(name,pos,size);
            bool wave=Path.GetExtension(auto)==".wav";
            bool coded=VafsStereoCount(head,size)>0;
            var method=coded?Storage.VafsAudio:music && !wave?Storage.Unsupported:Storage.Plain;
            string role=music?"音乐":"";
            if(coded || music)auto=name+".wav";
            reader.Add(auto,pos,size,method,channels:coded?2:0,role:role);
        }
    }

    private static int VafsStereoCount(ReadOnlySpan<byte> header,long length)
    {
        int dataSize=BinaryPrimitives.ReadInt32LittleEndian(header),blocks=dataSize>>9;
        return blocks>0 && blocks<=LegacyCompression.MaxOutput/1024 && 4L+516L*blocks==length?blocks:0;
    }

    private static void ReadVafsVoices(DirectoryReader reader)
    {
        bool layered=int.TryParse(Path.GetExtension(reader.PathName).AsSpan().TrimStart('.'),out int version) && version>=54;
        long first=0,start=32;
        for(;start<0xa010 && start<=reader.Length-16;start+=16)
        {
            first=reader.Dword(start);
            if(first!=0)break;
        }
        Check(first>=start+16 && first<reader.Length && (first-start)%16==0);
        var index=reader.Read(start,(int)(first-start));
        var voices=new List<(int Slot,long Position,int Blocks)>();
        for(int i=0;i<index.Length;i+=16)
        {
            long offset=U32(index.AsSpan(i));
            if(offset==0)continue;
            int blocks=checked((int)U32(index.AsSpan(i+4)));
            Check(offset>=first && offset<reader.Length && blocks is >0 and <=LegacyCompression.MaxOutput/2048);
            Check(voices.Count==0 || offset>voices[^1].Position);
            voices.Add(((int)(start+i)/16-1,offset,blocks));
        }
        for(int i=0;i<voices.Count;i++)
        {
            reader.Cancellation.ThrowIfCancellationRequested();
            var (slot,pos,blocks)=voices[i];
            long next=i+1<voices.Count?voices[i+1].Position:reader.Length,bytes=layered?next-pos:1026L*blocks;
            Check(bytes<=next-pos);
            string name=layered?$"TP#{slot:D6}.wav":$"TP#{slot:D5}.wav";
            reader.Add(name,pos,bytes,Storage.VafsAudio,blocks,channels:1,bits:layered?55:52,role:"语音");
        }
    }

    private static byte[] ExpandVafs(ReadOnlySpan<byte> data,Entry row,CancellationToken token)
    {
        bool stereo=row.Channels==2,layered=row.Bits==55;
        int blocks=stereo?VafsStereoCount(data,data.Length):row.Expanded;
        int channels=stereo?2:1,frames=stereo?256:1024;
        Check(blocks>0 && (long)blocks*frames*channels*2<=LegacyCompression.MaxOutput);
        int at=stereo?4:0;
        var bytes=new byte[blocks*frames*channels*2];
        Span<int> pcm=stackalloc int[1024];
        for(int i=0;i<blocks;i++)
        {
            token.ThrowIfCancellationRequested();
            pcm.Clear();
            if(stereo)
            {
                Check(data.Length-at>=516);
                DecodeVafsChannel(data.Slice(at,258),pcm,0,2,true);
                DecodeVafsChannel(data.Slice(at+258,258),pcm,1,2,true);
                at+=516;
            }
            else
            {
                Check(at<data.Length);
                int mask=layered?data[at++]&63:1;
                for(;mask!=0;mask>>=1)
                {
                    if((mask&1)==0)continue;
                    Check(data.Length-at>=1026);
                    DecodeVafsChannel(data.Slice(at,1026),pcm,0,1,!layered);
                    at+=1026;
                }
            }
            for(int j=0;j<frames*channels;j++)
            {
                short sample=layered?(short)Math.Clamp(pcm[j],-32767,32767):unchecked((short)pcm[j]);
                BinaryPrimitives.WriteInt16LittleEndian(bytes.AsSpan((i*frames*channels+j)*2),sample);
            }
        }
        Check(at==data.Length);
        return GameAudioPorts.MakeWave(bytes,channels,22050,16);
    }

    private static void DecodeVafsChannel(ReadOnlySpan<byte> data,Span<int> pcm,int start,int stride,bool boundedSample)
    {
        int step=data[0],sample=BinaryPrimitives.ReadInt16LittleEndian(data[1..]);
        Check(step<64);
        pcm[start]+=sample;
        var (deltas,steps)=VafsTables.Value;
        for(int i=3,at=start+stride;i<data.Length;i++,at+=stride)
        {
            int symbol=data[i];
            sample+=deltas[step*256+symbol];
            if(boundedSample)sample=Math.Clamp(sample,-32767,32767);
            pcm[at]+=unchecked((short)sample);
            step=Math.Clamp(step+steps[symbol]/256,0,63);
        }
    }

    private sealed record DigitalWorkEntry(long Start,int Length,bool Packed,ushort Id);

    private static void ReadDigitalBin(DirectoryReader reader)
    {
        Check(reader.Length is >0 and <=uint.MaxValue);
        string folder=Path.GetDirectoryName(reader.PathName)!;
        string? parent=Path.GetDirectoryName(folder);
        string[] locations=parent!=null && (ScanInventory.Same(parent,reader.Root) || SafeFiles.Within(parent,reader.Root))?[folder,parent]:[folder];
        List<DigitalWorkEntry>? matched=null;
        foreach(string path in locations.SelectMany(f=>Directory.EnumerateFiles(f,"*.exe")).Take(32))
        {
            reader.Cancellation.ThrowIfCancellationRequested();
            if(!SafeFiles.Within(path,reader.Root) || (File.GetAttributes(path)&FileAttributes.ReparsePoint)!=0)continue;
            var section=DigitalIndexSection(path);
            if(section==null)continue;
            for(int at=12;at<=section.Length-12;at+=4)
            {
                if((at&65535)==0)reader.Cancellation.ThrowIfCancellationRequested();
                var remain=section.AsSpan(at);
                if(U32(remain)!=reader.Length || U32(remain[4..])!=reader.Length || U32(remain[8..])!=0)continue;
                var rows=ParseDigitalBinRows(reader,section.AsSpan(0,at));
                if(rows==null)continue;
                if(matched!=null && !matched.SequenceEqual(rows))
                    throw new InvalidDataException("Digital Works 有多个相互冲突的可执行文件索引");
                matched=rows;
            }
        }
        if(matched==null)throw new InvalidDataException("没有找到与封包长度及完整条目范围一致的 Digital Works 索引");

        string suffix=reader.Stem.ToUpperInvariant() switch {
            "ANM" or "TAK"=>"BIN", "VIS"=>"TMX", "MOV"=>"MPG",
            "VCE" or "STR" or "_SE"=>"OGG", _=>"",
        };
        foreach(var row in matched)
        {
            var head=reader.Read(row.Start,Math.Min(8,row.Length));
            bool tagged=head.Length>=8 && At(head,"LZS\0"u8);
            string name=$"{reader.Stem}{row.Id:D5}.{(suffix.Length==0?"bin":suffix)}";
            if(!tagged && row.Packed)
            {
                reader.Add(name,row.Start,row.Length,Storage.Unsupported);
                continue;
            }
            if(!tagged && suffix.Length==0)
            {
                name=reader.Auto(name,row.Start,row.Length);
            }
            string role=reader.Stem.ToUpperInvariant() switch {"VCE"=>"语音","STR"=>"音乐","_SE"=>"音效",_=>""};
            reader.Add(name,row.Start,row.Length,tagged?Storage.DigitalLz:Storage.Plain,role:role);
        }
    }

    private static byte[]? DigitalIndexSection(string path)
    {
        try
        {
            using var input=File.OpenRead(path);
            using var pe=new PEReader(input);
            foreach(var section in pe.PEHeaders.SectionHeaders)
            {
                if(section.Name!=".data" || (section.SectionCharacteristics&SectionCharacteristics.MemExecute)!=0)continue;
                int at=section.PointerToRawData,size=section.SizeOfRawData;
                if(at<0 || size is <24 or >16*1024*1024 || size>input.Length-at)return null;
                input.Position=at;
                var result=new byte[size];
                input.ReadExactly(result);
                return result;
            }
        }
        catch(Exception e) when(e is IOException or BadImageFormatException or UnauthorizedAccessException) {}
        return null;
    }

    private static List<DigitalWorkEntry>? ParseDigitalBinRows(DirectoryReader reader,ReadOnlySpan<byte> index)
    {
        var rows=new List<DigitalWorkEntry>();
        var ids=new HashSet<ushort>();
        long next=reader.Length;
        for(int at=index.Length-12;at>=0 && next>0 && rows.Count<200000;at-=12)
        {
            reader.Cancellation.ThrowIfCancellationRequested();
            var row=index[at..];
            long start=U32(row),bytes=U32(row[4..]);
            int flag=U16(row[8..]);
            ushort id=(ushort)U16(row[10..]);
            if(bytes is 0 or >int.MaxValue || start+bytes!=next || flag>1 || !ids.Add(id))return null;
            rows.Add(new(start,(int)bytes,flag!=0,id));
            next=start;
        }
        return next==0 && rows.Count>=2?rows:null;
    }
}
