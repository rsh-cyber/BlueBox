using System.Globalization;
using System.Text.Json;

namespace BlueBox.Core;

internal static partial class LegacyArchives
{
    private sealed record Ai5Scheme(int Width,byte NameKey,uint SizeKey,uint OffsetKey);
    private sealed record MedProfile(string Title,string[] Names,byte[] Base64);
    private sealed record FieldArchiveCatalog(Ai5Scheme[] Ai5,MedProfile[] Med);

    private static readonly Lazy<FieldArchiveCatalog> FieldArchiveProfiles=new(() =>
    {
        using var input=typeof(LegacyArchives).Assembly.GetManifestResourceStream("BlueBox.Ai5MedProfiles")
            ??throw new InvalidDataException("缺少 AI5WIN 和 MED 的已验证参数表。");
        return JsonSerializer.Deserialize<FieldArchiveCatalog>(input,DataJson.Options)
            ??throw new InvalidDataException("目录参数未加载。");
    });

    private static bool Ai5ArchiveCandidate(ReadOnlySpan<byte> header,long bytes)
    {
        long count=U32(header);
        return count is >0 and <=200000 && 4+28L*count<bytes;
    }

    private sealed record Ai5Entry(string Name,long Start,long Size);

    internal static bool HasAi5DiscDirectory(ReadOnlySpan<byte> header,long length,Func<long,int,byte[]> read,
        CancellationToken token)
    {
        if (header.Length < 4 || !Ai5ArchiveCandidate(header,length)) return false;
        return FindAi5Directory((int)U32(header),length,read,token,ordered:true) != null;
    }

    private static void ReadAi5Win(DirectoryReader reader)
    {
        int count=Count(reader.Dword(0));
        var active=FindAi5Directory(count,reader.Length,(offset,size)=>reader.Read(offset,size),reader.Cancellation)??
            throw new InvalidDataException("AI5WIN 目录参数无法通过完整条目校验。");
        foreach(var row in active)
        {
            string ext=Path.GetExtension(row.Name).ToLowerInvariant();
            bool compressed=ext is ".mes" or ".lib" or ".a" or ".a6" or ".msk" or ".x";
            reader.Add(row.Name,row.Start,row.Size,compressed?Storage.Lzss:Storage.Plain);
        }
    }

    private static List<Ai5Entry>? FindAi5Directory(int count,long length,Func<long,int,byte[]> read,
        CancellationToken token,bool ordered=false)
    {
        return Exact(FieldArchiveProfiles.Value.Ai5,false)??Exact(Ai5Inferred(),true);

        List<Ai5Entry>? Exact(IEnumerable<Ai5Scheme> schemes,bool confirmPayload)
        {
            List<Ai5Entry>? accepted=null;
            foreach(var scheme in schemes.Distinct())
            {
                token.ThrowIfCancellationRequested();
                int width=scheme.Width+8;
                long minimum=4L+width*(long)count;
                if(minimum>=length || minimum-4>32*1024*1024)continue;
                List<Ai5Entry> next;
                try
                {
                    Ai5Record(read(4,width),scheme,minimum,length);
                    if(count>1)Ai5Record(read(4+width,width),scheme,minimum,length);
                    var table=read(4,checked((int)(minimum-4)));
                    next=new(count);
                    var names=ordered ? new HashSet<string>(StringComparer.OrdinalIgnoreCase) : null;
                    long end=minimum;
                    for(int i=0;i<count;i++)
                    {
                        token.ThrowIfCancellationRequested();
                        var row=Ai5Record(table.AsSpan(i*width,width),scheme,minimum,length);
                        if(names!=null)Check(row.Start>=end && names.Add(row.Name));
                        end=row.Start+row.Size;
                        next.Add(row);
                    }
                }
                catch(Exception e) when(e is InvalidDataException or System.Text.DecoderFallbackException or OverflowException){continue;}
                if(ordered && !next.Any(row=>row.Size>0))continue;
                if(confirmPayload && !FitsInferredAi5(next,minimum,length,read,token))continue;
                if(accepted!=null && !accepted.SequenceEqual(next))
                    throw new InvalidDataException("AI5WIN 发现多个成立的目录，资源名称和范围待核。");
                accepted=next;
            }
            return accepted;
        }

        IEnumerable<Ai5Scheme> Ai5Inferred()
        {
            if(count<2)yield break;
            foreach(int name in new[]{20,30,32,256})
            {
                int width=name+8;
                uint first=checked((uint)(4L+count*width));
                if(first>=length)continue;
                var firstRow=read(4,width);
                byte nameKey=firstRow[name-1];
                uint size=U32(firstRow.AsSpan(name)),start=U32(firstRow.AsSpan(name+4))^first;
                uint second=U32(read(2L*width,4))^start;
                if(second<=first || second>=length)continue;
                uint sizeKey=(second-first)^size;
                if(start==0 || sizeKey==0)continue;
                yield return new(name,nameKey,sizeKey,start);
            }
        }
    }

    private static bool FitsInferredAi5(List<Ai5Entry> rows,long directoryEnd,long length,Func<long,int,byte[]> read,
        CancellationToken token)
    {
        var names=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        int matches=0,probed=0;
        long end=directoryEnd;
        foreach(var row in rows)
        {
            token.ThrowIfCancellationRequested();
            if(row.Start!=end || row.Size<=0 || !names.Add(row.Name))return false;
            end+=row.Size;
            if(matches>=2 || probed>=32)continue;
            string ext=Path.GetExtension(row.Name).ToLowerInvariant();
            if(ext is not (".png" or ".wav" or ".ogg" or ".bmp" or ".jpg" or ".jpeg"))continue;
            probed++;
            var prefix=read(row.Start,(int)Math.Min(row.Size,64));
            bool same=ext switch
            {
                ".wav"=>prefix.Length>=12 && At(prefix,"RIFF"u8) && At(prefix.AsSpan(8),"WAVE"u8) &&
                    (long)U32(prefix.AsSpan(4))+8==row.Size,
                ".bmp"=>prefix.Length>=54 && At(prefix,"BM"u8) && U32(prefix.AsSpan(2))==row.Size,
                ".png"=>WrappedPictures.HasPngHeader(prefix,row.Size),
                ".ogg"=>prefix.Length>=27 && At(prefix,"OggS\0"u8),
                _=>prefix.Length>=4 && At(prefix,[255,216,255])
            };
            if(same)matches++;
        }
        return matches>=2 && end==length;
    }

    private static Ai5Entry Ai5Record(ReadOnlySpan<byte> data,Ai5Scheme scheme,long start,long end)
    {
        int width=scheme.Width;
        Span<byte> name=stackalloc byte[width];
        for(int i=0;i<width;i++)name[i]=(byte)(data[i]^scheme.NameKey);
        int last=name.IndexOf((byte)0);
        Check(last>0 && !name[..last].ContainsAnyInRange((byte)0,(byte)31));
        string label=CatalogArchives.SafeName(Japanese.GetString(name[..last]));
        long size=U32(data[width..])^scheme.SizeKey,at=U32(data[(width+4)..])^scheme.OffsetKey;
        Check(at>=start && at<=end && size<=end-at);
        return new(label,at,size);
    }

    private static void ReadMed(DirectoryReader reader)
    {
        var fields=reader.Read(0,16);
        int width=U16(fields.AsSpan(4)),count=Count(U16(fields.AsSpan(6)));
        Check(width is >=9 and <=272);
        int keyAt=width-8;
        long start=16L+width*count;
        var table=reader.Read(16,checked(width*count));

        bool script=reader.Stem.EndsWith("_scr",StringComparison.OrdinalIgnoreCase);
        byte[]? key=script?MedKey(reader):null;
        for(int i=0;i<count;i++)
        {
            var row=table.AsSpan(i*width,width);
            string name=CString(row[..keyAt]);
            long size=U32(row[keyAt..]),offset=U32(row[(keyAt+4)..]);
            Check(offset>=start && offset<=reader.Length && size<=reader.Length-offset);
            bool protectedBody=script && size>16 && reader.Dword(offset)+16L==size;
            reader.Add(name,offset,size,!protectedBody?Storage.Plain:key==null?Storage.MedScriptPending:Storage.MedScript,mask:key);
        }
    }

    private static byte[]? MedKey(DirectoryReader reader)
    {
        string directory=Path.GetDirectoryName(reader.PathName)!;
        var keys=FieldArchiveProfiles.Value.Med
            .Where(profile=>profile.Names.Any(name=>File.Exists(Path.Combine(directory,name))) ||
                profile.Title.Equals(reader.Stem[..^4],StringComparison.OrdinalIgnoreCase))
            .Select(x=>x.Base64).DistinctBy(Convert.ToHexString).ToArray();
        return keys.Length==1?keys[0]:null;
    }

    private static byte[] RestoreMedScript(byte[] data,byte[] key,CancellationToken token)
    {
        Check(data.Length>16 && U32(data)+16L==data.Length && key.Length>0);
        for(int i=16;i<data.Length;i++)
        {
            if((i&65535)==0)token.ThrowIfCancellationRequested();
            data[i]=(byte)(data[i]+key[i%key.Length]);
        }
        return data;
    }

    private static bool RainFileName(ScanFile file)=>file.Name.Length==11 &&
        file.Name.StartsWith("pack",StringComparison.OrdinalIgnoreCase);

    private static void ReadRainBin(DirectoryReader reader)
    {
        string stem=reader.Stem;
        Check(stem.Length==7 && stem.StartsWith("pack",StringComparison.OrdinalIgnoreCase));
        int count=Count(reader.Dword(0)&0x7fffffff);
        long begin=4+12L*count;
        var rows=reader.Read(4,12*count);
        var seen=new HashSet<uint>();
        for(int i=0;i<count;i++)
        {
            var row=rows.AsSpan(i*12,12);
            uint id=U32(row);
            long at=U32(row[4..]),size=U32(row[8..]);
            Check(id<=0xffffff && seen.Add(id) && at>=begin && at<=reader.Length && size<=reader.Length-at);
            string name=id.ToString("D5",CultureInfo.InvariantCulture)+"."+stem[4..];
            if(size>=4 && At(reader.Read(at,4),"SZDD"u8))
            {
                Check(size>12);
                reader.Add(name,at+12,size-12,Storage.MorningLzss,key:32);
            }
            else reader.Add(name,at,size);
        }
    }

    private static string JamCompanion(string source)=>Path.Combine(Path.GetDirectoryName(source)!,"00000000.dat");

    private static void ReadJam(DirectoryReader reader)
    {
        byte[] index=Sidecar(reader,"00000000.dat");
        Check(index.Length>=64 && U32(index.AsSpan(20))==1);
        byte[][] sections=new byte[5][];
        int[] totals=new int[5];
        for(int i=0;i<sections.Length;i++)
        {
            long at=U32(index.AsSpan(24+8*i)),length=U32(index.AsSpan(28+8*i));
            Check(at>=64 && length>=4 && at<=index.Length-length);
            var data=index.AsSpan((int)at,(int)length);
            if(i is 0 or 1 or 3)
            {
                int count=Count(U32(data)),width=i==0?24:4;
                Check(4+width*(long)count<=length);
                totals[i]=count;
                data=data.Slice(4,count*width);
            }
            sections[i]=JamMask(data.ToArray(),reader.Cancellation);
        }
        int arc=-1;
        for(int i=0;i<totals[3];i++)
        {
            string name=JamName(sections[4],U32(sections[3].AsSpan(4*i)));
            if(!name.Equals(reader.FileName,StringComparison.OrdinalIgnoreCase))continue;
            Check(arc<0);
            arc=i;
        }
        Check(arc>=0 && totals[1]>=totals[0]);
        string folder="";
        for(int i=0;i<totals[0];i++)
        {
            reader.Cancellation.ThrowIfCancellationRequested();
            var record=sections[0].AsSpan(24*i,24);
            uint flags=U32(record[16..]);
            if(flags==0x80000000)
            {
                folder=JamName(sections[2],U32(sections[1].AsSpan(4*i)));
                continue;
            }
            if(U32(record)!=arc)continue;
            long pos=U32(record[4..]),size=U32(record[8..]);
            int unpacked=checked((int)U32(record[12..]));
            string leaf=JamName(sections[2],U32(sections[1].AsSpan(4*i)));
            string name=folder.Length==0?leaf:folder+"/"+leaf;
            Storage storage=(flags&256)!=0?Storage.Zlib:(flags&512)!=0?Storage.JamMask:Storage.Plain;
            reader.Add(name,pos,size,storage,unpacked);
        }
    }

    private static string JamName(byte[] names,uint at)
    {
        Check(at<names.Length);
        return CString(names.AsSpan((int)at),true);
    }

    private static byte[] JamMask(byte[] bytes,CancellationToken token)
    {
        for(int i=1;i<bytes.Length;i++)
        {
            if((i&65535)==0)token.ThrowIfCancellationRequested();
            bytes[i]=(byte)(bytes[i]-i-bytes[i-1]);
        }
        return bytes;
    }
}
