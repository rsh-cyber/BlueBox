using System.Buffers;
using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;
using System.Security.Cryptography;

namespace BlueBox.Core;

public static class Xp3Archive
{
    internal const string VirtualBoxExternalLayout = "enigma-virtual-box-external-xp3";
    private const int MaxIndexBytes = 64 * 1024 * 1024;
    private const long MaxProbePayloadBytes = 64L * 1024 * 1024;
    private const int MaxDecodedBytes = 256 * 1024 * 1024;
    private static ReadOnlySpan<byte> Signature => [0x58,0x50,0x33,13,10,32,10,26,0x8b,0x67,1];
    private static readonly Encoding FileNameEncoding = new UnicodeEncoding(false, false, true);
    private sealed record Segment(bool Packed, long Position, long Plain, long Stored);
    private sealed record Entry(string Name, uint Hash, long Plain, long Stored, Segment[] Segments, bool Mapped=false, bool SegmentChecksumsOnly=false, bool Protected=false);
    public sealed record ProbeReport(int DirectoryEntries,int ContentEntries,int RejectedEntries,int PlaceholderEntries,
        int MappedEntries,int Sampled,int Verified,int VerifiedContent,bool HasNameMap,string Warning)
    {
        internal long ArchiveOrigin { get; init; }
        internal int DeferredContentSamples { get; init; }
        public Xp3ProtectionCoverage? Protection { get; init; }
    }
    private readonly record struct ProfileSelection(IXp3PayloadProfile? Profile, int Samples, int Matches, int RunnerUp);
    private sealed record NameMapping(string Name,uint Hash);
    private sealed class PayloadProbeBudget
    {
        private long remaining = MaxProbePayloadBytes;

        public bool TryReserve(Entry entry)
        {
            if (Math.Max(entry.Plain, entry.Stored) > remaining) return false;
            // Inflate reads each trailer separately from its compressed stream.
            long inputBytes = entry.Stored + 4L * entry.Segments.Count(segment => segment.Packed);
            long bytes = Math.Max(entry.Plain, inputBytes);
            if (bytes > remaining) return false;
            remaining -= bytes;
            return true;
        }
    }

    private sealed class DirectoryData
    {
        public readonly List<Entry> Entries = [];
        public readonly List<string> Details = [];
        public readonly Dictionary<string,NameMapping?> Maps=new(StringComparer.OrdinalIgnoreCase);
        public int Rejected,Placeholders;
        public bool NameMap, ShadowedBootstrap;
        public long Origin;
        public string? VirtualMember;
        public void Reject(string reason)
        {
            Rejected++;
            if (Details.Count < 4) Details.Add(reason);
        }
        public string Summary => string.Join("；", new[]{
            VirtualMember == null ? "" : $"Enigma Virtual Box 外置包成员 {VirtualMember}，物理偏移 {Origin}",
            Rejected == 0 ? "" : $"跳过 {Rejected} 个无效或无法映射的条目（{string.Join("；", Details)}）",
            Placeholders == 0 ? "" : $"识别到 {Placeholders} 个归档提示占位",
            NameMap ? $"hnfn 已核对 {Entries.Count(e=>e.Mapped)} 个原名" : "",
            ShadowedBootstrap ? "封包同时包含明文与名称映射的 startup.tjs，后者单独保存在 __xp3_mapped__ 目录" : ""
        }.Where(s => s.Length > 0));
    }
    private static bool IsBootstrap(string name)=>PackageCoverage.IsBootstrap(name);

    public static (int Count, string Warning) Probe(string path,long origin,CancellationToken token=default)
    {
        var report=Inspect(path,origin,token);
        return (report.Verified>0?report.DirectoryEntries:0,report.Warning);
    }

    public static ProbeReport Inspect(string path,long origin,CancellationToken token=default) => InspectCore(path,origin,null,token);

    internal static ProbeReport Inspect(string path,long origin,Xp3CxCatalog.Snapshot profiles,CancellationToken token=default) =>
        InspectCore(path,origin,profiles,token);

    private static ProbeReport InspectCore(string path,long origin,Xp3CxCatalog.Snapshot? profiles,CancellationToken token)
    {
        try
        {
            using var input=File.OpenRead(path);
            var directory=ReadDirectory(input,path,origin,token);
            var entries=directory.Entries;
            var budget = new PayloadProbeBudget();
            var protectedTypes=ProtectedTypes(entries);
            var selection=default(ProfileSelection);
            if(protectedTypes.Count>0)
            {
                profiles??=Xp3CxCatalog.Load(token);
                selection=SelectProfile(input,entries,profiles.Profiles,token,budget);
            }
            var profile=selection.Profile;
            // Represent resource families separately so bootstrap files and small configuration files do not dominate the probe.
            var eligible=entries.Where(e=>e.Plain is >0 and <=2*1024*1024 && e.Stored<=4*1024*1024).ToArray();
            if(eligible.Count(e=>!IsBootstrap(e.Name))<8)
                eligible=entries.Where(e=>e.Plain is >0 and <=16*1024*1024 && e.Stored<=20*1024*1024).ToArray();
            if(eligible.Length==0)eligible=entries.OrderBy(e=>e.Plain).Take(1).ToArray();
            if (eligible.All(e => IsBootstrap(e.Name)) && entries.Where(e => !IsBootstrap(e.Name)).MinBy(e => e.Plain) is { } fallbackContent)
                eligible = [.. eligible, fallbackContent];
            var chosen=new List<Entry>();
            var startup=eligible.FirstOrDefault(e=>IsBootstrap(e.Name));
            var content=eligible.Where(e=>!IsBootstrap(e.Name)).ToArray();
            int cap=startup==null?8:7;
            foreach(var group in content.GroupBy(e=>Path.GetExtension(e.Name),StringComparer.OrdinalIgnoreCase)
                    .OrderByDescending(g=>g.Count()).Take(cap))chosen.Add(group.First());
            int slots=cap-chosen.Count;
            var more=content.Where(e=>!chosen.Contains(e)).ToArray();
            int extra=Math.Min(slots,more.Length);
            for(int k=0;k<extra;k++)chosen.Add(more[extra==1?more.Length/2:(int)((long)k*(more.Length-1)/(extra-1))]);
            if(startup!=null)chosen.Add(startup);
            int sampled=0,deferred=0,deferredContent=0,verified=0,verifiedContent=0,cx=0,protectedPassed=0,protectedFailed=0;
            void Defer(Entry entry)
            {
                deferred++;
                if (!IsBootstrap(entry.Name)) deferredContent++;
            }
            var failures=new List<string>();
            var references=new MappedOggRepair.References();
            var pngReferences=new MappedPngRepair.References();
            foreach(var e in chosen){
                token.ThrowIfCancellationRequested();
                if (!budget.TryReserve(e))
                {
                    Defer(e);
                    continue;
                }
                sampled++;
                try{
                    var slice = Decode(input,path,e,token,out _,references,pngReferences,profile,budget);
                    if (slice == null)
                    {
                        Defer(e);
                        continue;
                    }
                    if(slice.Decoder=="XP3 Cx 204/2F9")cx++;
                    verified++;
                    if(e.Protected)protectedPassed++;
                    if(!IsBootstrap(e.Name))verifiedContent++;
                }catch(Exception ex) when(IsFormatError(ex)){
                    if(e.Protected)protectedFailed++;
                    if(failures.Count<3)failures.Add(e.Name+"："+ex.Message);
                }
            }
            int contentCount=entries.Count(e=>!IsBootstrap(e.Name));
            string message=$"目录 {entries.Count} 项，抽验 {verified}/{sampled} 项，其中主体资源通过 {verifiedContent} 项";
            if(deferred>0)message+=$"；{deferred} 项超出载荷抽验预算，提取时校验";
            if(failures.Count>0)message+="；抽验失败："+string.Join("；",failures);
            if(profile!=null)message+="；作品配置目录交叉试读命中 "+profile.Label;
            if(cx>0)message+=$"；{cx} 项通过 Cx 204/2F9 载荷校验";
            if(directory.Summary.Length>0)message+="；"+directory.Summary;
            if(contentCount>0 && verifiedContent==0 && deferredContent==0)message+="；主体资源抽验尚未通过";
            var protection=MakeProtection(protectedTypes,selection,profiles?.Diagnostics??[],null);
            if(protection is { Status:"profile-unverified" } && protectedPassed>0 && protectedFailed==0)
                protection=protection with { Status="sampled-payloads-verified" };
            if(protection?.Status=="profile-unverified")message+="；受保护条目尚缺通过校验的配置";
            return new(entries.Count,contentCount,directory.Rejected,directory.Placeholders,entries.Count(e=>e.Mapped),
                sampled,verified,verifiedContent,directory.NameMap,message)
                {ArchiveOrigin=directory.Origin,Protection=protection,DeferredContentSamples=deferredContent};
        }
        catch(Exception ex) when(IsFormatError(ex)){return new(0,0,0,0,0,0,0,0,false,"XP3 索引："+ex.Message){ArchiveOrigin=origin};}
    }

    internal static bool TryGetVirtualMember(string path,out string? member,CancellationToken token=default)
    {
        member=null;
        try{
            using var input=File.OpenRead(path);
            if(Xp3VirtualBoxPackage.Read(input,path,token) is not {} boxed)return false;
            input.Position=boxed.Origin;
            Span<byte> signature=stackalloc byte[11];input.ReadExactly(signature);
            if(!signature.SequenceEqual(Signature))return false;
            member=boxed.Name;
            return true;
        }catch(Exception ex) when(IsFormatError(ex)){return false;}
    }

    public static IReadOnlyList<string> MappedNames(string path,long origin,CancellationToken token=default)
    {
        using var input=File.OpenRead(path);
        return ReadDirectory(input,path,origin,token).Entries.Where(e=>e.Mapped).Select(e=>e.Name).ToArray();
    }

    internal sealed record DirectoryInventory(long Bytes,int Entries,int Rejected,int Placeholders,int Mapped,
        IReadOnlyDictionary<string,int> ByExtension,IReadOnlyDictionary<string,int> ProtectedByExtension,string Note);

    internal static DirectoryInventory InspectDirectory(string path,CancellationToken token=default)
    {
        using var input=File.OpenRead(path);
        var directory=ReadDirectory(input,path,0,token);
        var counts=new Dictionary<string,int>(StringComparer.Ordinal);
        foreach(var entry in directory.Entries)
        {
            token.ThrowIfCancellationRequested();
            CountExtension(counts,entry.Name);
        }
        return new(input.Length,directory.Entries.Count,directory.Rejected,directory.Placeholders,
            directory.Entries.Count(entry=>entry.Mapped),counts,ProtectedTypes(directory.Entries),directory.Summary);
    }

    internal static IEnumerable<ResourceSlice> Read(string path,long origin,List<string> warnings,CancellationToken token,
        Action<string,string,string>? rejectedEntry=null,Xp3CxCatalog.Snapshot? profiles=null,
        Action<string,Xp3ProtectionCoverage>? reportProtection=null)
    {
        using var input=File.OpenRead(path);
        DirectoryData? directory=null;
        try {directory=ReadDirectory(input,path,origin,token);}
        catch(Exception ex) when(IsFormatError(ex)){warnings.Add(Path.GetFileName(path)+"："+ex.Message);}
        if(directory==null)yield break;
        if(directory.Summary.Length>0)warnings.Add(Path.GetFileName(path)+"："+directory.Summary);
        var protectedTypes=ProtectedTypes(directory.Entries);
        var selection=default(ProfileSelection);
        if(protectedTypes.Count>0)
        {
            profiles??=Xp3CxCatalog.Load(token);
            selection=SelectProfile(input,directory.Entries,profiles.Profiles,token);
        }
        var profile=selection.Profile;
        if(profile!=null)warnings.Add(Path.GetFileName(path)+"："+profile.Label+" 已通过独立条目校验");
        var unresolved=new Dictionary<string,int>(StringComparer.Ordinal);
        int failed=0;
        var references=new MappedOggRepair.References();
        var pngReferences=new MappedPngRepair.References();
        var deferred=new List<(Entry Entry,int Generation,string Reason)>();
        void Report(Entry e,string reason){
            rejectedEntry?.Invoke(path,e.Name,reason);
            if(e.Protected)CountExtension(unresolved,e.Name);
            if(++failed<=12)warnings.Add(Path.GetFileName(path)+"/"+e.Name+"："+reason);
        }
        ResourceSlice? TryEntry(Entry e,out string reason){
            reason="";
            try{
                var slice=Decode(input,path,e,token,out _,references,pngReferences,profile);
                return slice != null && directory.VirtualMember is {} member
                    ? slice with {ArchiveLayout=VirtualBoxExternalLayout,ArchiveMember=member}
                    : slice;
            }
            catch(Exception ex) when(IsFormatError(ex)){reason=ex.Message;return null;}
        }
        foreach(var entry in directory.Entries){
            token.ThrowIfCancellationRequested();
            var slice=TryEntry(entry,out var reason);
            if(slice!=null)yield return slice;
            else if(entry.Mapped && entry.Name.EndsWith(".ogg",StringComparison.OrdinalIgnoreCase))
                deferred.Add((entry,references.Count,reason));
            else Report(entry,reason);
        }
        // If the encoder setup was first verified later in the same archive, retry earlier clips once.
        foreach(var item in deferred){
            token.ThrowIfCancellationRequested();string reason=item.Reason;
            var slice=references.Count>item.Generation?TryEntry(item.Entry,out reason):null;
            if(slice!=null)yield return slice;else Report(item.Entry,reason);
        }
        if(failed>12)warnings.Add($"{Path.GetFileName(path)}：共 {failed} 项未通过载荷校验，已列举前 12 项");
        if(MakeProtection(protectedTypes,selection,profiles?.Diagnostics??[],unresolved) is {} protection)
            reportProtection?.Invoke(path,protection);
    }

    private static Dictionary<string,int> ProtectedTypes(IEnumerable<Entry> entries)
    {
        var counts=new Dictionary<string,int>(StringComparer.Ordinal);
        foreach(var entry in entries)
            if(entry.Protected)CountExtension(counts,entry.Name);
        return counts;
    }

    private static void CountExtension(Dictionary<string,int> counts,string name)
    {
        string extension=Path.GetExtension(name).ToLowerInvariant();
        if(extension.Length==0)extension="（无扩展名）";
        counts[extension]=counts.GetValueOrDefault(extension)+1;
    }

    private static Xp3ProtectionCoverage? MakeProtection(Dictionary<string,int> protectedTypes,ProfileSelection selection,
        string[] diagnostics,Dictionary<string,int>? unresolved) => protectedTypes.Count==0?null:
        new(protectedTypes.Values.Sum(),protectedTypes,
            selection.Profile!=null?"profile-verified":unresolved is { Count:0 }?"payloads-verified":"profile-unverified",
            selection.Profile?.Label,selection.Samples,selection.Matches,selection.RunnerUp,unresolved,diagnostics);

    private static bool IsFormatError(Exception e) => e is IOException or InvalidDataException or ArgumentException or OverflowException or UnauthorizedAccessException;
    private static void Check(bool valid,string reason){if(!valid)throw new InvalidDataException(reason);}
    private static long U64(ReadOnlySpan<byte> b,int pos)
    {
        long value=BinaryPrimitives.ReadInt64LittleEndian(b[pos..]);
        if(value<0)throw new InvalidDataException("XP3 长度或偏移超出整数范围");
        return value;
    }
    private static uint U32(ReadOnlySpan<byte> b,int pos)=>BinaryPrimitives.ReadUInt32LittleEndian(b[pos..]);
    private static long Number(Stream input)
    {
        Span<byte> b=stackalloc byte[8];input.ReadExactly(b);return U64(b,0);
    }
    private static long Position(long relative,long origin,long length)
    {
        Check(origin>=0 && relative<=length-origin,"XP3 相对偏移越界");
        return origin+relative;
    }

    private static DirectoryData ReadDirectory(FileStream input,string path,long origin,CancellationToken token)
    {
        var boxed=Xp3VirtualBoxPackage.Read(input,path,token);
        long end=input.Length;
        if(boxed!=null){
            Check(origin==0 || origin==boxed.Origin,"XP3 虚拟成员起点不匹配");
            origin=boxed.Origin;
            end=origin+boxed.Length;
        }
        Check(origin>=0 && origin<=end-19,"XP3 文件头截断");
        input.Position=origin;Span<byte> signature=stackalloc byte[11];input.ReadExactly(signature);
        Check(signature.SequenceEqual(Signature),"XP3 文件头不匹配");
        var result=new DirectoryData {Origin=origin,VirtualMember=boxed?.Name};
        var visited=new HashSet<long>();
        var names=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var directories=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        long budget=MaxIndexBytes;
        int fileRecords=0,mappingRecords=0;
        var pending=new List<Entry>();
        var root=Path.GetDirectoryName(Path.GetFullPath(path))!;
        do
        {
            token.ThrowIfCancellationRequested();
            Check(input.Position<=end-8,"XP3 续索引指针越界");
            long relative=Number(input);
            Check(relative>=19 && visited.Count<128 && visited.Add(relative),"XP3 续索引地址无效或循环");
            input.Position=Position(relative,origin,end);
            Check(input.Position<=end-9,"XP3 索引头越界");
            int flag=input.ReadByte();
            Check(flag>=0 && (flag & ~0x81)==0,"未知 XP3 索引编码");
            long stored=Number(input);
            Check((flag&1)==0 || input.Position<=end-8,"XP3 压缩索引头越界");
            long plain=(flag&1)==0?stored:Number(input);
            Check(plain<=budget && stored<=MaxIndexBytes && stored<=end-input.Position,"XP3 索引大小或边界异常");
            long nextPointer=input.Position+stored;
            byte[] index=new byte[(int)plain];
            if((flag&1)==0)input.ReadExactly(index);
            else Inflate(input,stored,index,token);
            budget-=plain;
            for(int cursor=0;cursor<index.Length;)
            {
                token.ThrowIfCancellationRequested();
                var payload=Chunk(index,ref cursor,out uint tag);
                if(tag==0x6e666e68){
                    result.NameMap=true;
                    Check(++mappingRecords<=200000,"XP3 名称记录过多");
                    try{AddMapping(result,payload);}
                    catch(Exception ex) when(IsFormatError(ex)){if(result.Details.Count<4)result.Details.Add("hnfn："+ex.Message);}
                    continue;
                }
                if(tag!=0x656c6946)continue;
                Check(++fileRecords<=200000,"XP3 文件记录过多");
                try
                {
                    pending.Add(ParseEntry(payload,origin,end));
                }
                catch(Exception ex) when(IsFormatError(ex)){result.Reject(ex.Message);}
            }
            if((flag&128)==0)break;
            input.Position=nextPointer;
        }while(true);
        bool zeroDirectory=!result.NameMap && result.Rejected==0 && pending.Count>=2 &&
            pending.All(e=>!e.Protected && e.Hash==0 && e.Plain>0 && e.Segments.Length>0 &&
                e.Segments.All(s=>s.Packed && s.Plain>0 && s.Stored>=6));
        bool literalStartup=pending.Any(e=>e.Name.Equals("startup.tjs",StringComparison.OrdinalIgnoreCase));
        foreach(var raw in pending){
            token.ThrowIfCancellationRequested();
            try{
                var e=raw with { SegmentChecksumsOnly=zeroDirectory };
                if(result.NameMap && raw.Name.Length==32 && raw.Name.All(char.IsAsciiHexDigit)){
                    if(!result.Maps.TryGetValue(raw.Name,out var map)||map==null||map.Hash!=raw.Hash)
                        throw new InvalidDataException("hnfn 名称、签名或记录归属不唯一："+raw.Name);
                    if(IsNotice(input,raw,map.Name,mapped:true)){result.Placeholders++;continue;}
                    string virtualName=map.Name.Replace('\\','/');
                    if(literalStartup && virtualName.Equals("startup.tjs",StringComparison.OrdinalIgnoreCase)){
                        virtualName="__xp3_mapped__/"+raw.Name.ToLowerInvariant()+"/startup.tjs";
                        result.ShadowedBootstrap=true;
                    }
                    e=raw with{Name=virtualName,Mapped=true};
                }
                else if(IsNotice(input,raw,raw.Name,mapped:false)){result.Placeholders++;continue;}
                Check(e.Segments.Sum(s=>s.Plain)==e.Plain && e.Segments.Sum(s=>s.Stored)==e.Stored,"XP3 分段总长度不符："+e.Name);
                SafeFiles.Child(root,e.Name);
                Check(e.Name.Split('/').All(part=>part.Length<=255),"XP3 文件名分量过长");
                Check(!names.Contains(e.Name) && !directories.Contains(e.Name),"文件名冲突："+e.Name);
                for(int slash=e.Name.IndexOf('/');slash>=0;slash=e.Name.IndexOf('/',slash+1))
                    Check(!names.Contains(e.Name[..slash]),"文件与目录同名："+e.Name);
                names.Add(e.Name);
                for(int slash=e.Name.IndexOf('/');slash>=0;slash=e.Name.IndexOf('/',slash+1))
                    directories.Add(e.Name[..slash]);
                result.Entries.Add(e);
            }catch(Exception ex) when(IsFormatError(ex)){result.Reject(ex.Message);}
        }
        result.Maps.Clear();
        return result;
    }

    private static void AddMapping(DirectoryData directory,ReadOnlySpan<byte> payload)
    {
        Check(payload.Length>=6,"hnfn 记录截断");
        uint hash=U32(payload,0);
        int units=BinaryPrimitives.ReadUInt16LittleEndian(payload[4..]);
        int end=6+units*2;
        Check(units is >0 and <=4096 && (payload.Length==end ||
              (payload.Length==end+2 && payload[end]==0 && payload[end+1]==0)),"hnfn 原名长度无效");
        string name=FileNameEncoding.GetString(payload.Slice(6,units*2));
        if(name.Contains('\0'))throw new InvalidDataException("hnfn 原名包含空字符");
        string folded=string.Create(name.Length,name,static (dst,src)=>{
            for(int i=0;i<src.Length;i++){char c=src[i];dst[i]=c is >= 'A' and <= 'Z'?(char)(c+32):c;}
        });
        string key=Convert.ToHexString(MD5.HashData(FileNameEncoding.GetBytes(folded)));
        var mapping=new NameMapping(name,hash);
        if(!directory.Maps.TryAdd(key,mapping) && directory.Maps[key]!=mapping)directory.Maps[key]=null;
    }

    private static bool IsNotice(FileStream input,Entry e,string name,bool mapped)
    {
        // The mapped layout declares its full notice length in info and stores the same stock 157-byte warning.
        long size=mapped?910:157;
        uint hash=mapped?0x689792e4u:0xb1354c15u;
        if(e.Hash!=hash || e.Plain!=size || e.Stored!=size || (!mapped && e.Protected) ||
           !name.StartsWith("$$$ This is a protected archive.",StringComparison.Ordinal) ||
           e.Segments is not [{Packed:false,Plain:157,Stored:157} segment])return false;
        Span<byte> bytes=stackalloc byte[157];
        input.Position=segment.Position;input.ReadExactly(bytes);
        return Convert.ToHexString(SHA256.HashData(bytes))=="B91727AF7CCF74F8708B00CFE660FC692EA579301C1154761CEC3E9404BB7C33";
    }

    private static ReadOnlySpan<byte> Chunk(ReadOnlySpan<byte> bytes,ref int cursor,out uint tag)
    {
        Check(bytes.Length-cursor>=12,"XP3 区块头截断");
        tag=U32(bytes,cursor);
        long size=U64(bytes,cursor+4);
        cursor+=12;
        Check(size<=bytes.Length-cursor,"XP3 区块长度越界");
        var result=bytes.Slice(cursor,(int)size);
        cursor+=(int)size;
        return result;
    }
    private static Entry ParseEntry(ReadOnlySpan<byte> bytes,long origin,long length)
    {
        string? name=null;bool protectedFlag=false;uint? hash=null;long plain=0,stored=0;
        Segment[]? segments=null;
        for(int cursor=0;cursor<bytes.Length;)
        {
            var part=Chunk(bytes,ref cursor,out uint tag);
            switch(tag)
            {
                case 0x6f666e69: // info
                    Check(name==null && part.Length>=22,"XP3 info 重复或截断");
                    uint flags=U32(part,0);
                    protectedFlag=(flags&0x80000000)!=0;
                    Check((flags & 0x7fffffff)==0,"未知 XP3 文件标记");
                    plain=U64(part,4);stored=U64(part,12);
                    int chars=BinaryPrimitives.ReadUInt16LittleEndian(part[20..]);
                    Check(chars is >0 and <=4096 && 22+chars*2<=part.Length,"XP3 文件名长度无效");
                    name=FileNameEncoding.GetString(part.Slice(22,chars*2)).Replace('\\','/');
                    break;
                case 0x6d676573: // segm
                    Check(segments==null && part.Length%28==0 && part.Length/28<=65536,"XP3 分段表异常");
                    segments=new Segment[part.Length/28];
                    for(int i=0;i<segments.Length;i++)
                    {
                        int pos=i*28;
                        uint mode=U32(part,pos);
                        Check(mode<=1,"未知 XP3 分段编码");
                        long start=Position(U64(part,pos+4),origin,length);
                        long size=U64(part,pos+12),archiveSize=U64(part,pos+20);
                        Check((archiveSize==0 || start-origin>=19) && archiveSize<=length-start &&
                              (mode!=0 || size==archiveSize),"XP3 分段范围或长度不符");
                        segments[i]=new(mode==1,start,size,archiveSize);
                    }
                    break;
                case 0x726c6461: // adlr
                    Check(hash==null && part.Length==4,"XP3 adlr 重复或无效");
                    hash=U32(part,0);break;
            }
        }
        if(name==null || hash==null || segments==null)throw new InvalidDataException("缺少 XP3 info、segm 或 adlr");
        Check(segments.Length==1 && !segments[0].Packed || plain<=MaxDecodedBytes,"XP3 拼接或展开超过 256 MiB："+name);
        return new(name,hash.Value,plain,stored,segments,Protected:protectedFlag);
    }

    private static byte[] ReadSegments(FileStream input,Entry entry,CancellationToken token)
    {
        var data=new byte[(int)entry.Plain];int written=0;
        foreach(var part in entry.Segments)
        {
            token.ThrowIfCancellationRequested();
            input.Position=part.Position;
            var destination=data.AsSpan(written,(int)part.Plain);
            if(part.Packed)Inflate(input,part.Stored,destination,token);
            else input.ReadExactly(destination);
            written+=destination.Length;
        }
        return data;
    }

    // Select per archive, preferring larger samples and counting each Adler32 value once.
    private static ProfileSelection SelectProfile(FileStream input,List<Entry> entries,IXp3PayloadProfile[] profiles,CancellationToken token,
        PayloadProbeBudget? budget=null)
    {
        var protectedEntries=entries.Where(e=>e.Protected);
        bool singleHash=protectedEntries.Select(e=>e.Hash).Distinct().Take(2).Count()==1;
        var pool=protectedEntries.Where(e=>e.Hash!=0 && e.Plain is >=64 and <=4194304 && e.Stored<=4194304)
            .OrderBy(e=>e.Plain<4096).ThenBy(e=>e.Plain).DistinctBy(e=>e.Hash).Take(8);
        var votes=new Dictionary<IXp3PayloadProfile,int>();
        IXp3PayloadProfile? profileWithStructure=null;
        int sampled=0;
        foreach(var entry in pool){
            token.ThrowIfCancellationRequested();
            if(budget?.TryReserve(entry)==false)continue;
            byte[] data;
            try{data=ReadSegments(input,entry,token);}catch(Exception ex) when(IsFormatError(ex)){continue;}
            if(Adler.Of(data)==entry.Hash)continue;
            sampled++;
            foreach(var profile in profiles){
                profile.Transform(data,entry.Hash,token);
                if(Adler.Of(data)==entry.Hash && MediaValid(entry,data,token,allowArchivePadding:true)){
                    votes[profile]=votes.GetValueOrDefault(profile)+1;
                    if(singleHash && HasVerifiedStructure(entry,data,token))profileWithStructure=profile;
                }
                profile.Transform(data,entry.Hash,token);
            }
        }
        var best=votes.OrderByDescending(v=>v.Value).Take(2).ToArray();
        int matches=best.Length>0?best[0].Value:0;
        int runnerUp=best.Length>1?best[1].Value:0;
        bool winsByMargin=matches>=2 && matches-runnerUp>=2;
        bool winsWithStructure=singleHash && matches==1 && runnerUp==0 && best[0].Key==profileWithStructure;
        return new(winsByMargin || winsWithStructure?best[0].Key:null,sampled,matches,runnerUp);
    }

    private static bool MediaValid(Entry entry,byte[] bytes,CancellationToken token,bool allowArchivePadding=false) =>
        !entry.Mapped || MappedPayload.ValidateMedia(entry.Name,bytes,token,allowArchivePadding);

    private static bool HasVerifiedStructure(Entry entry,byte[] bytes,CancellationToken token)
    {
        string extension=Path.GetExtension(entry.Name).ToLowerInvariant();
        return extension switch {
            ".png" or ".ogg"=>MappedPayload.ValidateMedia(entry.Name,bytes,token,allowArchivePadding:entry.Mapped),
            ".opus"=>KirikiriMedia.HasOpusHeader(bytes) && MappedOggRepair.Validate(bytes,token),
            ".tlg"=>TlgImage.HasSignature(bytes),
            _=>MappedPlainPayload.HasExplicitHeader(extension,bytes)
        };
    }

    private static ResourceSlice? Decode(FileStream input,string path,Entry entry,CancellationToken token,out bool transformed,
        MappedOggRepair.References references,MappedPngRepair.References pngReferences,IXp3PayloadProfile? profile,PayloadProbeBudget? budget=null)
    {
        transformed=false;
        long offset=entry.Segments.Length==0?0:entry.Segments[0].Position;
        bool direct=entry.Segments.Length==1 && !entry.Segments[0].Packed;
        if(direct && (!entry.Mapped || entry.Plain>MaxDecodedBytes))
        {
            input.Position=offset;
            var check=new Adler();
            byte[] buffer=ArrayPool<byte>.Shared.Rent(64*1024);
            try
            {
                for(long left=entry.Plain;left>0;)
                {
                    token.ThrowIfCancellationRequested();
                    int n=(int)Math.Min(buffer.Length,left);
                    input.ReadExactly(buffer.AsSpan(0,n));check.Add(buffer.AsSpan(0,n));left-=n;
                }
            }
            finally{ArrayPool<byte>.Shared.Return(buffer);}
            if(check.Value==entry.Hash)return new(path,entry.Name,offset,entry.Stored);
            Check(entry.Plain<=MaxDecodedBytes,"Adler32 不符，可能需要专用过滤器");
            if (budget?.TryReserve(entry) == false) return null;
        }
        var data=ReadSegments(input,entry,token);
        if(entry.SegmentChecksumsOnly)
            return new(path,entry.Name,offset,entry.Stored,data,"XP3 逐段 zlib 校验（目录 Adler32 全零）");
        if((!direct || entry.Mapped) && Adler.Of(data)==entry.Hash && MediaValid(entry,data,token,allowArchivePadding:true)){
            if(entry.Mapped && entry.Name.EndsWith(".ogg",StringComparison.OrdinalIgnoreCase))references.Observe(data);
            return new(path,entry.Name,offset,entry.Stored,data);
        }
        if(entry.Mapped && CxMappedProfile.TryDecode(entry.Name,entry.Hash,data,token)){
            transformed=true;return new(path,entry.Name,offset,entry.Stored,data,"XP3 Cx 204/2F9");
        }
        if(profile!=null && entry.Protected){
            profile.Transform(data,entry.Hash,token);
            if(Adler.Of(data)==entry.Hash && MediaValid(entry,data,token,allowArchivePadding:true)){
                if(entry.Mapped && entry.Name.EndsWith(".ogg",StringComparison.OrdinalIgnoreCase))references.Observe(data);
                transformed=true;return new(path,entry.Name,offset,entry.Stored,data,profile.Label);
            }
            profile.Transform(data,entry.Hash,token);
        }
        if(entry.Mapped && MappedPayload.TryDecode(entry.Name,entry.Hash,data,token,references,pngReferences)){
            transformed=true;return new(path,entry.Name,offset,entry.Stored,data,"XP3 分段与格式校验");
        }
        foreach(var key in XorKeys(entry.Name,data))
        {
            token.ThrowIfCancellationRequested();
            for(int i=0;i<data.Length;i++)data[i]^=key;
            if(Adler.Of(data)==entry.Hash && MediaValid(entry,data,token)){transformed=true;return new(path,entry.Name,offset,entry.Stored,data);}
            for(int i=0;i<data.Length;i++)data[i]^=key;
        }
        throw new InvalidDataException("Adler32 不符，文件可能损坏或需要专用过滤器");
    }
    private static HashSet<byte> XorKeys(string name,byte[] data)
    {
        byte[][] signatures=Path.GetExtension(name).ToLowerInvariant() switch {
            ".png"=>[[137,80,78,71,13,10,26,10]], ".ogg"=>["OggS"u8.ToArray()],
            ".jpg" or ".jpeg"=>[[255,216,255]], ".wav"=>["RIFF"u8.ToArray()],
            ".ks" or ".tjs" or ".txt" or ".csv"=>[[255,254],[239,187,191],[254,255]], _=>[]
        };
        var keys=new HashSet<byte>();
        foreach(var signature in signatures)
        {
            if(data.Length<signature.Length)continue;
            byte key=(byte)(data[0]^signature[0]);
            if(key!=0 && signature.Select((value,i)=>(data[i]^key)==value).All(v=>v))keys.Add(key);
        }
        return keys;
    }

    private sealed class Adler
    {
        private uint a=1,b;
        public uint Value=>(b<<16)|a;
        public void Add(ReadOnlySpan<byte> bytes)
        {
            while(!bytes.IsEmpty)
            {
                int count=Math.Min(5552,bytes.Length);
                foreach(byte value in bytes[..count]){a+=value;b+=a;}
                a%=65521;b%=65521;bytes=bytes[count..];
            }
        }
        public static uint Of(ReadOnlySpan<byte> bytes){var c=new Adler();c.Add(bytes);return c.Value;}
    }
    private static void Inflate(FileStream source,long stored,Span<byte> output,CancellationToken token)
    {
        Check(stored>=6 && stored<=source.Length-source.Position,"zlib 分段被截断");
        long start=source.Position;
        source.Position=start+stored-4;
        Span<byte> trailer=stackalloc byte[4];source.ReadExactly(trailer);
        uint expected=BinaryPrimitives.ReadUInt32BigEndian(trailer);source.Position=start;
        using var limited=new LimitedRead(source,stored);
        using var zip=new ZLibStream(limited,CompressionMode.Decompress);
        var check=new Adler();
        while(!output.IsEmpty)
        {
            token.ThrowIfCancellationRequested();
            int n=zip.Read(output[..Math.Min(output.Length,64*1024)]);
            Check(n>0,"zlib 实际展开长度不足");check.Add(output[..n]);output=output[n..];
        }
        Check(zip.ReadByte()==-1 && check.Value==expected,"zlib 展开长度或尾部校验不符");
    }
    private sealed class LimitedRead(Stream input,long remaining): Stream
    {
        public override bool CanRead=>true;
        public override bool CanSeek=>false;
        public override bool CanWrite=>false;
        public override long Length=>throw new NotSupportedException();
        public override long Position{get=>throw new NotSupportedException();set=>throw new NotSupportedException();}
        public override int Read(Span<byte> buffer)
        {
            int n=input.Read(buffer[..(int)Math.Min(remaining,buffer.Length)]);remaining-=n;return n;
        }
        public override int Read(byte[] buffer,int offset,int count)=>Read(buffer.AsSpan(offset,count));
        public override void Flush(){}
        public override long Seek(long offset,SeekOrigin origin)=>throw new NotSupportedException();
        public override void SetLength(long value)=>throw new NotSupportedException();
        public override void Write(byte[] buffer,int offset,int count)=>throw new NotSupportedException();
    }
}
