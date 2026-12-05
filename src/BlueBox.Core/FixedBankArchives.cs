using System.Buffers.Binary;
using System.Globalization;
using System.Reflection.PortableExecutable;
using System.Text.Json;

namespace BlueBox.Core;

internal static partial class LegacyArchives
{
    private sealed record RasterBanks(Dictionary<string,int[]> KoeiEnds,
        Dictionary<string,int[]?> KoeiFrames,Dictionary<string,int[][]> WeaponFrames);
    private static readonly Lazy<RasterBanks> RasterBankTables=new(() =>
    {
        using var stream=typeof(LegacyArchives).Assembly.GetManifestResourceStream("BlueBox.RasterBankTables")
            ??throw new InvalidDataException("缺少固定尺寸封包参数。");
        return JsonSerializer.Deserialize<RasterBanks>(stream,DataJson.Options)
            ??throw new InvalidDataException("固定尺寸封包参数无效。");
    });

    private static bool KoeiYkCandidate(string fileName,long length)
    {
        string stem=Path.GetFileNameWithoutExtension(fileName).ToUpperInvariant();
        return stem.Length==6 && stem.StartsWith("DATA",StringComparison.Ordinal) &&
            (stem=="DATA01"?length>=0x4b400 && length%0x4b400==0:
                RasterBankTables.Value.KoeiEnds.TryGetValue(stem,out int[]? ends) && length==ends[^1]);
    }

    private static void ReadKoeiYk(DirectoryReader reader)
    {
        Check(KoeiYkCandidate(reader.FileName,reader.Length));
        string stem=reader.Stem.ToUpperInvariant();
        if(stem=="DATA01")
        {
            int count=Count(reader.Length/0x4b400);
            var frame=new FrameGeometry(0,0,640,480,1);
            for(int i=0;i<count;i++)
                reader.Add(i.ToString("D5",CultureInfo.InvariantCulture)+".BMP",i*0x4b400L,0x4b400,
                    Storage.KoeiPalette,frame:frame);
            return;
        }
        var banks=RasterBankTables.Value;
        int[] ends=banks.KoeiEnds[stem];
        bool audio=stem is not ("DATA02" or "DATA03" or "DATA04");
        int start=0;
        for(int i=0;i<ends.Length;i++)
        {
            string label=stem+"#"+i.ToString("D4",CultureInfo.InvariantCulture);
            int end=ends[i],size=end-start;
            Check(size>0);
            if(stem=="DATA02")
            {
                bool named=banks.KoeiFrames.TryGetValue(i.ToString(CultureInfo.InvariantCulture),out int[]? shape);
                if(i>=11 || named)label+=".BMP";
                if(i>=189)shape=[128,192];
                if(shape!=null)
                {
                    var frame=new FrameGeometry(0,0,shape[0],shape[1],1);
                    reader.Add(label,start,size,Storage.KoeiPalette,frame:frame);
                }
                else reader.Add(label,start,size);
            }
            else if(audio)reader.Add(label+".WAV",start,size,Storage.PrefixRiff);
            else reader.Add(label,start,size,stem=="DATA03"?Storage.KoeiCipher:Storage.Plain);
            start=end;
        }
    }

    private static byte[] RestoreKoeiCipher(byte[] bytes,CancellationToken token)
    {
        for(int i=0;i<=bytes.Length-4;i+=4)
        {
            if((i&65535)==0)token.ThrowIfCancellationRequested();
            BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(i),U32(bytes.AsSpan(i))^0x012c4d65u);
        }
        return bytes;
    }

    private static bool WeaponDatCandidate(string name,long length)=>
        RasterBankTables.Value.WeaponFrames.TryGetValue(name.ToLowerInvariant(),out int[][]? frames) &&
        frames.Sum(row=>2L*row[0]*row[1])==length;

    private static void ReadWeaponDat(DirectoryReader reader)
    {
        Check(WeaponDatCandidate(reader.FileName,reader.Length));
        int[][] frames=RasterBankTables.Value.WeaponFrames[reader.FileName.ToLowerInvariant()];
        long at=0;
        for(int i=0;i<frames.Length;i++)
        {
            int w=frames[i][0],h=frames[i][1],bytes=checked(2*w*h);
            string name=reader.Stem+"#"+i.ToString("D4",CultureInfo.InvariantCulture);
            reader.Add(name,at,bytes,Storage.WeaponBgr555,frame:new(0,0,w,h,1),
                role:reader.Stem.Equals("eventcg",StringComparison.OrdinalIgnoreCase)?"CG":"");
            at+=bytes;
        }
    }

    private static bool UmeSectorHeader(ReadOnlySpan<byte> head,long length)=>
        U16(head)==0 && U16(head[2..]) is >=2 and <=32767 && length>2048;

    private static void ReadUmeSectorBin(DirectoryReader reader)
    {
        int flags=checked((int)reader.Dword(0));
        Check((flags&0xffff)==0);
        int count=Count((flags>>16)-1),indexEnd=12+12*count;
        var rows=reader.Read(12,count*12);
        var ids=new HashSet<uint>();
        for(int i=0;i<count;i++)
        {
            var row=rows.AsSpan(i*12,12);
            uint id=U32(row);
            long start=(long)U32(row[4..])*2048,length=U32(row[8..]);
            Check(ids.Add(id) && start>=indexEnd && start<=reader.Length && length<=reader.Length-start && length>0);
            var head=reader.Read(start,(int)Math.Min(length,27));
            bool packed=length>=19 && At(head.AsSpan(2),"ike"u8);
            string name=id.ToString("D5",CultureInfo.InvariantCulture);
            if(packed)
                name=DecodedMediaName(name,head.AsSpan(15));
            else name=reader.Auto(name,start,length);
            reader.Add(name,start,length,packed?Storage.PenguinIke:Storage.Plain);
        }
    }

    private static void ReadLambdaLax(DirectoryReader reader)
    {
        Check(reader.Length>=56 && At(reader.Read(0,7),"$LapH__"u8));
        long footer=reader.Length-40;
        var trailer=reader.Read(footer,40);
        Check(At(trailer,"$LapI__"u8));
        int count=Count(U32(trailer.AsSpan(8))),expected=checked((int)U32(trailer.AsSpan(16)));
        long start=U32(trailer.AsSpan(12)),stored=U32(trailer.AsSpan(20));
        Check(start>=8 && start<=footer && stored<=footer-start && stored>0 && expected==0x128*count);
        byte[] index=ExpandLax(reader.Read(start,checked((int)stored),LegacyCompression.MaxOutput),expected,reader.Cancellation);
        for(int i=0;i<count;i++)
        {
            var row=index.AsSpan(i*0x128,0x128);
            Check(At(row,"$LapF__"u8));
            string name=CString(row[0x24..]);
            int size=checked((int)U32(row[16..]));
            long at=8+U32(row[24..]),packed=U32(row[20..]);
            Check(at>=8 && at<=start && packed<=start-at && packed>0 && size>0);
            reader.Add(name,at,packed,Storage.LambdaBlocks,size);
        }
    }

    private static byte[] ExpandLax(byte[] data,int expected,CancellationToken token)
    {
        Check(data.Length>=10 && expected is >0 and <=LegacyCompression.MaxOutput);
        var result=new byte[expected];
        int at=0,dest=0;
        while(at<data.Length && dest<expected)
        {
            token.ThrowIfCancellationRequested();
            var header=data.AsSpan(at);
            Check(header.Length>=10 && At(header,"_AF"u8));
            int stored=U16(header[4..]),expanded=U16(header[8..]),nested=U16(header[6..]);
            if(nested!=0)throw new InvalidDataException("LAX 条目包含两级压缩，待核。");
            Check(stored>=10 && stored<=header.Length && expanded>0 && expanded<=expected-dest);
            var payload=header.Slice(10,stored-10);
            switch(header[3])
            {
                case (byte)'1':LegacyCompression.Lzss(payload,token,expanded).CopyTo(result,dest);break;
                case (byte)'2':LegacyCompression.Huffman(payload,expanded,token).CopyTo(result,dest);break;
                default:
                    Check(payload.Length>=expanded);
                    payload[..expanded].CopyTo(result.AsSpan(dest));
                    break;
            }
            dest+=expanded;
            at+=stored;
        }
        Check(dest==expected && (at==data.Length || data.AsSpan(at).IndexOfAnyExcept((byte)0)<0));
        return result;
    }

    private sealed record FomaExecutable(long ImageBase,(int Rva,byte[] Data)[] Sections);
    private sealed record FomaMember(string Name,long Offset,long Size);

    private static bool FomaInitialPayload(ReadOnlySpan<byte> h)=>
        At(h,"BM"u8) || At(h,"OggS"u8) || h.Length>=12 && At(h,"RIFF"u8) && At(h[8..],"WAVE"u8) ||
        h.Length>=4 && h[0]==137 && At(h[1..],"PNG"u8) || h.Length>=3 && At(h,[255,216,255]);

    private static IEnumerable<string> FomaPrograms(string directory)=>Directory.EnumerateFiles(directory,"*.exe")
        .Where(path=>new FileInfo(path) is {Length:>512 and <=32*1024*1024} file &&
            (file.Attributes&FileAttributes.ReparsePoint)==0).Take(17);

    private static void ReadFoma(DirectoryReader reader)
    {
        byte[] name=Japanese.GetBytes(reader.FileName.ToLowerInvariant()+"\0");
        var candidates=FomaPrograms(Path.GetDirectoryName(reader.PathName)!).ToArray();
        Check(candidates.Length is >0 and <=16);
        List<FomaMember>? verified=null;
        foreach(string path in candidates)
        {
            reader.Cancellation.ThrowIfCancellationRequested();
            var exe=OpenFomaProgram(path);
            if(exe==null || !exe.Sections.Any(section=>HasName(section.Data,name)))continue;
            foreach(var (_,data) in exe.Sections)
            {
                for(int at=0;at<=data.Length-36;at+=4)
                {
                    if((at&65535)==0)reader.Cancellation.ThrowIfCancellationRequested();
                    var head=data.AsSpan(at,12);
                    if(U32(head[4..])!=0 || U32(head[8..]) is 0 || U32(head[8..])>reader.Length ||
                       U32(head)<exe.ImageBase)continue;
                    List<FomaMember>? list=TryFomaRows(reader,exe,data,at);
                    if(list==null)continue;
                    if(verified!=null && !verified.SequenceEqual(list))
                        throw new InvalidDataException("发现多个满足条件的 FOMA 目录，名称和偏移待核。");
                    verified=list;
                }
            }
        }
        Check(verified!=null);
        foreach(var row in verified!)reader.Add(row.Name,row.Offset,row.Size);

        static bool HasName(byte[] data,byte[] name)
        {
            int from=0;
            while(from<=data.Length-name.Length)
            {
                int hit=data.AsSpan(from).IndexOfAny(name[0],(byte)char.ToUpperInvariant((char)name[0]));
                if(hit<0 || hit>data.Length-from-name.Length)return false;
                from+=hit;
                bool equal=from==0 || data[from-1]==0;
                for(int i=0;equal && i<name.Length;i++)
                {
                    byte b=data[from+i];
                    if(b is >=65 and <=90)b+=32;
                    equal=b==name[i];
                }
                if(equal)return true;
                from++;
            }
            return false;
        }
    }

    private static FomaExecutable? OpenFomaProgram(string path)
    {
        try
        {
            using var input=File.OpenRead(path);
            using var pe=new PEReader(input);
            if(pe.PEHeaders.PEHeader is not {Magic:PEMagic.PE32} header || header.ImageBase>uint.MaxValue)return null;
            var data=new List<(int Rva,byte[] Data)>();
            int loaded=0;
            foreach(var section in pe.PEHeaders.SectionHeaders)
            {
                if((section.SectionCharacteristics&SectionCharacteristics.MemExecute)!=0)continue;
                int size=section.SizeOfRawData,start=section.PointerToRawData;
                if(size<=0)continue;
                if(start<=0 || size>input.Length-start || size>16*1024*1024-loaded)return null;
                input.Position=start;
                var bytes=new byte[size];input.ReadExactly(bytes);
                loaded+=size;
                data.Add((section.VirtualAddress,bytes));
            }
            return new(checked((long)header.ImageBase),data.ToArray());
        }
        catch(Exception ex) when(ex is BadImageFormatException or IOException or OverflowException){return null;}
    }

    private static List<FomaMember>? TryFomaRows(DirectoryReader reader,FomaExecutable exe,byte[] bytes,int at)
    {
        long end=0;
        int media=0;
        var rows=new List<FomaMember>();
        var names=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for(;at<=bytes.Length-12 && rows.Count<200000;at+=12)
        {
            reader.Cancellation.ThrowIfCancellationRequested();
            long address=U32(bytes.AsSpan(at)),offset=U32(bytes.AsSpan(at+4)),length=U32(bytes.AsSpan(at+8));
            if(address==0)return end==reader.Length && media>=2?rows:null;
            if(offset!=end || length==0 || length>reader.Length-end)return null;
            string? name=FomaName(exe,address);
            if(name==null || !names.Add(name))return null;
            string ext=Path.GetExtension(name).ToLowerInvariant();
            if(ext.Length==0)return null;
            string detected=Path.GetExtension(reader.Auto("payload",offset,length));
            if(detected==ext || detected==".jpg" && ext==".jpeg")media++;
            rows.Add(new(name,offset,length));
            end+=length;
        }
        return null;
    }

    private static string? FomaName(FomaExecutable exe,long address)
    {
        long rva=address-exe.ImageBase;
        foreach(var (first,data) in exe.Sections)
        {
            if(rva<first || rva-first>=data.Length)continue;
            int at=(int)(rva-first);
            var tail=data.AsSpan(at,Math.Min(256,data.Length-at));
            if(tail[0]==0 || tail[0]<32)return null;
            try{return CatalogArchives.SafeName(CString(tail,true));}
            catch(Exception ex) when(ex is InvalidDataException or System.Text.DecoderFallbackException or ArgumentException){return null;}
        }
        return null;
    }
}
