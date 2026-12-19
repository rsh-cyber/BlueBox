using System.IO.Compression;

namespace BlueBox.Core;

internal sealed record ResourceSlice(string Source, string Name, long Offset, long Length, byte[]? Decoded = null, string Decoder = "")
{
    public string Role {get;init;} = "";
    public string FrameInfo {get;init;} = "";
    public int X {get;init;}
    public int Y {get;init;}
    public int W {get;init;}
    public int H {get;init;}
    public byte XorKey { get; init; }
    public IReadOnlyList<SourceRegion>? Regions { get; init; }
    internal Func<Stream>? OpenPayload { get; init; }
    internal string[]? RequiredSourcePaths { get; init; }
    public int? ArchiveIndex { get; init; }
    public string? ArchiveLayout { get; init; }
    public string? ArchiveMember { get; init; }
    public string? OriginalName { get; init; }
    public string? UnityVirtualPath { get; init; }
    public string? UnityPathSource { get; init; }
    public int? UnityClassId { get; init; }
    public UnityScriptObject? UnityScript { get; init; }
    public string? ParentResource { get; init; }
    public byte[]? PreviewPng { get; init; }
    public string Issue { get; init; } = "";
}

internal static class NativeArchives
{
    public static IEnumerable<ResourceSlice> Read(GameCandidate game, List<string> warnings, CancellationToken token,
        Action<string,string,string>? rejectedEntry=null,Action<string,Xp3ProtectionCoverage>? reportXp3Protection=null,
        Action<string,string>? rejectedArchive=null,Action<string,string,string>? rejectedMissingMember=null,
        Xp3Archive.MediaAudit? mediaAudit=null)
    {
        if(game.EngineId=="reallive"){
            foreach(var row in RealLiveGame.Read(game,token,rejectedEntry))yield return row;
            yield break;
        }
        if(game.EngineId == SiglusGame.Id)
        {
            foreach (var row in SiglusGame.Read(game, warnings, token, rejectedEntry)) yield return row;
            yield break;
        }
        var xp3Profiles=game.EngineId=="kirikiri"?Xp3CxCatalog.Load(token):null;
        foreach (string path in game.Packages)
        {
            token.ThrowIfCancellationRequested();
            if(!SafeFiles.Within(path,game.Root))throw new InvalidDataException("封包路径越出所选游戏目录。");
            if(game.EngineId is "valkyria" or "catalog-archives" or "livemaker" or "fvp" or "kinetic" or "advdx" or "reallive-voice" or "bgi" or "systemnnn" or "kirikiri" or "yuris" or "renpy" or "nscripter" or "rgss" or UnityGame.Id){
                var entries=game.EngineId switch {
                    "valkyria"=>ValkyriaArchive.Read(path,token,rejectedEntry),
                    "catalog-archives" or "livemaker" or UnityGame.Id=>CatalogArchives.Read(path,game.PackageReaders[path],token,rejectedEntry,
                        game.Root,game.DiscCompanions.GetValueOrDefault(path),rejectedMissingMember),
                    "fvp"=>FvpArchive.Read(path,token),
                    "kinetic"=>KineticArchive.Read(path,game.Root,warnings,token,rejectedEntry),
                    "advdx" or "reallive-voice"=>IndexedAudioAndPack.Read(path,game.EngineId=="reallive-voice",token,rejectedEntry,game.PackageReaders.GetValueOrDefault(path)),
                    "bgi"=>BurikoArchive.Read(path,warnings,token),
                    "systemnnn"=>SystemNnn.Read(path,warnings,token,rejectedEntry),
                    "kirikiri"=>Xp3Archive.Read(path,game.PackageOrigins.GetValueOrDefault(path),warnings,token,rejectedEntry,xp3Profiles,reportXp3Protection,rejectedArchive,mediaAudit),
                    "rgss"=>RgssArchive.Read(path,warnings,token),
                    "renpy"=>RpaArchive.Read(path,warnings,token),
                    "nscripter"=>NscripterArchive.Read(path,warnings,token,rejectedEntry),
                    _=>YpfArchive.Read(path,warnings,token)
                };
                foreach (var entry in ReadChecked(entries, path, warnings, rejectedEntry, rejectedArchive: rejectedArchive)) yield return entry;
                continue;
            }
            using var stream = File.OpenRead(path);
            var header = new byte[32];
            if (stream.Read(header) != 32) { warnings.Add(Path.GetFileName(path) + "：包头太短"); continue; }
            bool kif = header.AsSpan(0,4).SequenceEqual("KIF\0"u8);
            if (!kif && !header.AsSpan(0,4).SequenceEqual("PACL"u8)) continue;
            int width = kif ? 72 : 32, names = kif ? 64 : 16;
            int count = BitConverter.ToInt32(header, kif ? 4 : 16);
            stream.Position = kif ? 8 : 32;
            long tableEnd = stream.Position + (long)width * count;
            if (count < 1 || count > 200000 || tableEnd > stream.Length) { warnings.Add("索引范围无效：" + path); continue; }
            var rows = new List<(ResourceSlice Slice, uint? Unpacked, long? Packed)>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var record = new byte[width];
            if (kif)
            {
                stream.ReadExactly(record);
                if (CatSystemArchive.IsEncrypted(record))
                {
                    var entries = CatSystemArchive.ReadEncrypted(path, game.Root, token);
                    foreach (var entry in ReadChecked(entries, path, warnings, rejectedEntry, rejectedArchive: rejectedArchive)) yield return entry;
                    continue;
                }
                stream.Position = 8;
            }
            bool misplacedKifKey = false;
            for (int i = 0; i < count; i++)
            {
                token.ThrowIfCancellationRequested();
                stream.ReadExactly(record);
                string name;
                try {
                    int end = Array.IndexOf(record,(byte)0,0,names);
                    name = DataJson.Japanese.GetString(record,0,end < 0 ? names : end);
                    if (kif && name == "__key__.dat") { misplacedKifKey = true; break; }
                    SafeFiles.Child(game.Root,name);
                } catch(Exception ex) when(ex is ArgumentException or InvalidDataException) { warnings.Add($"无效条目名 {path} #{i}"); continue; }
                long offset = BitConverter.ToUInt32(record,names), size = BitConverter.ToUInt32(record,names+4);
                if (offset < tableEnd || offset > stream.Length || !seen.Add(name))
                { warnings.Add("索引重复或越界：" + name); continue; }
                long physicalSize = size;
                if (size > stream.Length-offset)
                {
                    if (!kif && i == count-1 && size-(stream.Length-offset)<=2) physicalSize=stream.Length-offset;
                    else { warnings.Add("条目越界：" + name); continue; }
                }
                bool isPacked = !kif && BitConverter.ToUInt32(record, 28) != 0;
                uint? unpacked = isPacked ? BitConverter.ToUInt32(record, 24) : null;
                rows.Add((new ResourceSlice(path,name,offset,physicalSize)
                {
                    ArchiveLayout = !kif && !isPacked ? AvgPack.UncompressedPaclLayout : null
                }, unpacked, isPacked ? size : null));
            }
            if (misplacedKifKey)
            {
                const string issue = "KIF 密钥条目应位于索引首项。";
                warnings.Add(Path.GetFileName(path) + "：" + issue);
                if(rejectedArchive!=null)rejectedArchive(path,issue);
                else rejectedEntry?.Invoke(path, Path.GetFileName(path), issue);
                continue;
            }
            long[] paclOffsets = kif ? [] : rows.Select(entry => entry.Slice.Offset).Distinct().Order().ToArray();
            var magic = new byte[4];
            foreach (var (row, unpacked, packed) in rows)
            {
                token.ThrowIfCancellationRequested();
                if (packed != null)
                {
                    int next = Array.BinarySearch(paclOffsets, row.Offset) + 1;
                    long? bytesToNextEntry = next < paclOffsets.Length ? paclOffsets[next] - row.Offset : null;
                    if (Math.Min(row.Length, bytesToNextEntry ?? row.Length) >= magic.Length)
                    {
                        stream.Position = row.Offset;
                        stream.ReadExactly(magic);
                        if (magic.AsSpan().SequenceEqual("PACK"u8))
                        {
                            yield return ExpandAvgPack(stream, row, unpacked, packed, bytesToNextEntry, token);
                            continue;
                        }
                    }
                }
                yield return row;
            }
        }
        if(game.EngineId is not ("avg32" or "catsystem2")) yield break;
        foreach(var path in SafeFiles.EnumerateFiles(game.Root)){
            token.ThrowIfCancellationRequested();
            if(game.IndependentSources.ContainsKey(path))continue;
            string ext=Path.GetExtension(path).ToLowerInvariant();
            if(game.EngineId=="catsystem2" ? ext!=".hg3" : ext is not (".wav" or ".ogg" or ".pdt" or ".mp3"))continue;
            yield return new(path,Path.GetFileName(path),0,new FileInfo(path).Length);
        }
    }

    internal static IEnumerable<ResourceSlice> ReadChecked(IEnumerable<ResourceSlice> entries, string path,
        List<string> warnings, Action<string, string, string>? rejectedEntry, bool isolateSourceErrors = false,
        Action<string,string>? rejectedArchive=null)
    {
        using var iterator = entries.GetEnumerator();
        while (true)
        {
            try { if (!iterator.MoveNext()) yield break; }
            catch (Exception ex) when (ex is InvalidDataException or EndOfStreamException or OverflowException ||
                isolateSourceErrors && ex is IOException or UnauthorizedAccessException)
            {
                warnings.Add(Path.GetFileName(path) + "：" + ex.Message);
                if(rejectedArchive!=null)rejectedArchive(path,ex.Message);
                else rejectedEntry?.Invoke(path, Path.GetFileName(path), ex.Message);
                yield break;
            }
            yield return iterator.Current;
        }
    }

    private static ResourceSlice ExpandAvgPack(Stream stream, ResourceSlice row, uint? unpacked, long? packed,
        long? bytesToNextEntry, CancellationToken token)
    {
        long physicalLength = Math.Min(row.Length, bytesToNextEntry ?? row.Length);
        string issue;
        if (row.Length - physicalLength > 7) issue = "PACK 声明范围跨过 PACL 下一条目的起点。";
        else if (row.Length > AvgPack.MaximumPackedBytes) issue = "PACK 存储长度超限。";
        else
        {
            var bytes = new byte[(int)row.Length];
            stream.Position = row.Offset;
            stream.ReadExactly(bytes);
            try
            {
                return row with { Decoded = AvgPack.Expand(bytes, token, unpacked, packed, bytesToNextEntry) };
            }
            catch (InvalidDataException ex) { issue = ex.Message; }
        }
        return row with
        {
            Name = row.Name + ".pack",
            OriginalName = row.Name,
            Length = physicalLength,
            Issue = AvgPack.RetainedPackState + "：" + issue
        };
    }

    public static List<DialogueLine> CatText(AssetRecord asset, ILookup<string,AssetRecord>? audio=null)
    {
        using var input=File.OpenRead(asset.RawPath);
        var header=new byte[16];input.ReadExactly(header);
        int size=BitConverter.ToInt32(header,12);
        if(!header.AsSpan(0,8).SequenceEqual("CatScene"u8)||BitConverter.ToUInt32(header,8)!=input.Length-16 ||
           size<16||size>32*1024*1024)throw new InvalidDataException("CatScene 包头异常");
        var scene=new byte[size];using var zip=new ZLibStream(input,CompressionMode.Decompress);
        zip.ReadExactly(scene);
        if(zip.ReadByte()!=-1 || BitConverter.ToInt32(scene,0)!=size-16)throw new InvalidDataException("CatScene 展开尺寸异常");
        long begin=16L+BitConverter.ToUInt32(scene,8), data=16L+BitConverter.ToUInt32(scene,12);
        if(begin>data||data>size||(data-begin)%4!=0)throw new InvalidDataException("CatScene 表越界");
        var result=new List<DialogueLine>();string speaker="",voice="";int voiceAt=-1;
        for(int i=(int)begin;i<data;i+=4){
            long offset=data+BitConverter.ToUInt32(scene,i);
            if(offset+2>size)throw new InvalidDataException("CatScene 记录越界");
            int at=(int)offset;
            if(scene[at]!=1){speaker=voice="";continue;}
            var type=scene[at+1];
            if(type!=0x20 && (audio==null || type is not (0x21 or 0x30))){speaker=voice="";continue;}
            int end=Array.IndexOf(scene,(byte)0,at+2);
            if(end<0)throw new InvalidDataException("CatScene 字符串截断");
            string text=DataJson.Japanese.GetString(scene,at+2,end-at-2);
            if(type==0x30){
                speaker=voice="";
                var pcm=System.Text.RegularExpressions.Regex.Match(text,@"^pcm\s+([A-Za-z0-9_\-]+)(?:\.ogg)?\s*$",System.Text.RegularExpressions.RegexOptions.IgnoreCase);
                if(pcm.Success){voice=pcm.Groups[1].Value;voiceAt=at;}continue;
            }
            if(type==0x21){speaker=text;continue;}
            if(text.Length>0){
                var line=new DialogueLine{Id=asset.Id+"#"+i,Kind="script-text",SourceScript=asset.Id,
                    ScriptOffset=at,Original=text,Speaker=speaker,VoiceStatus="not-parsed"};
                if(audio!=null && voice.Length>0){
                    line.VoiceCall=new(asset.Id,"CatScene pcm",voice,voiceAt);
                    var matches=audio[voice].ToArray();line.VoiceName=voice;line.VoiceEvidence="CatScene pcm @"+voiceAt;
                    if(matches.Length==1 && File.Exists(matches[0].RawPath)){line.VoicePaths=[matches[0].RawPath];line.VoiceStatus="script-filename";}
                    else line.VoiceStatus=matches.Length>1?"ambiguous-reference":"missing-reference";
                }
                result.Add(line);
            }
            speaker=voice="";
        }
        return result;
    }
}
