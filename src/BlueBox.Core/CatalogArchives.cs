using System.IO.Compression;
using System.Text;

namespace BlueBox.Core;

internal static partial class CatalogArchives
{
    private static readonly Dictionary<string,string> Owners = new(StringComparer.Ordinal) {
        ["MPEG/BROCCOLI"]=MpegProgramStream.Owner,
        ["TGA"]=TargaImage.Owner,["AIFF"]=AiffAudio.Owner,
        ["EPEG/AV"]="ArcFormats|GameRes.Formats.Softpal.EpegFormat",
        [PsbResources.Tag]=PsbResources.Owner,
        ["HZC/MULTI"]="ArcFormats|GameRes.Formats.FVP.HzcOpener",
        ["AFS"]="ArcFormats|GameRes.Formats.Cri.AfsOpener",
        ["YKC"]="ArcFormats|GameRes.Formats.Yuka.YkcOpener",
        ["PFS"]="ArcFormats|GameRes.Formats.Artemis.PfsOpener",
        ["MPK"]="ArcFormats|GameRes.Formats.Propeller.MpkOpener",
        [VnMakerFiles.ZipTag]="ArcFormats|GameRes.Formats.VnMaker.ZipOpener",
        ["ZIP"]="ArcFormats|GameRes.Formats.PkWare.ZipOpener",
        ["AIR"]="ArcFormats|GameRes.Formats.AirNovel.AirOpener"
    };
    private static readonly IReadOnlyDictionary<string,string> Registered = Owners
        .Concat(FixedDirectoryFormats.Readers).Concat(ScriptPayloads.Readers).Concat(WrappedPictures.Readers)
        .Concat(SplitArchiveTables.Readers).Concat(GameAudioPorts.Readers).Concat(OtherCatalogIndexes.Readers)
        .Concat(PlainCatalogIndexes.Readers).Concat(CompanionArchives.Readers).Concat(LegacyAudio.Readers)
        .Concat(LegacyArchives.Readers.Where(pair => pair.Key != CabinetArchives.CabinetTag))
        .Concat(ModernIndieCatalog.Owners).ToDictionary(p=>p.Key,p=>p.Value);
    private static string DisplayTag(string key)=>key switch {
        "KBM/ARCHIVE"=>"KBM","ARC/EDOIRE"=>"ARC",LegacyArchives.TlgQoiArchiveKey=>"TLG",LegacyArchives.MusicaPakArchive=>"PAK",
        "PAC/NEXAS"=>"PAC","ARD/ADVRUN"=>"ARD",Hg2Image.ArchiveKey=>"HG2","C24/FRAMES"=>"C24","C25/FRAMES"=>"C25","CP3/FRAMES"=>"CP3","CHR/TIGERMAN/FRAMES"=>"CHR/TIGERMAN",
        "TTD/MORNING" or "TTD/MELONPAN"=>"TTD","NCL/URAN"=>"NCL","MNG/FRAMES"=>"MNG","ABM/FRAMES"=>"ABM","YK/RUNE" or "YK/KOEI"=>"YK","S25/RIO"=>"S25","CGD/SPIEL/FRAMES"=>"CGD/SPIEL","MGR/FRAMES"=>"MGR","MRG/FC01"=>"MRG","PK/UME"=>"PK",_=>LegacyPictures.Tag(LegacyAudio.Tag(key))};
    internal static IEnumerable<KeyValuePair<string,string>> Readers=>Registered.Select(p=>KeyValuePair.Create(DisplayTag(p.Key),p.Value)).Append(KeyValuePair.Create("ODN",ValkyriaArchive.Owner));
    internal static IEnumerable<(string Id, string Name, string Kind, string Owner)> RegisteredFormats => Registered.Select(pair =>
        (pair.Key, DisplayTag(pair.Key), FormatKind(pair.Key), pair.Value)).Append(("ODN", "ODN", "archive", ValkyriaArchive.Owner));

    private static string FormatKind(string key) => key switch
    {
        _ when ModernIndieCatalog.TryFormat(key, out var modern) => modern.Kind,
        _ when ScriptPayloads.Owner(key) != null => "script",
        _ when LegacyAudio.Owner(key) != null || GameAudioPorts.Owner(key) != null || key == "AIFF" => "audio",
        _ when WrappedPictures.Owner(key) != null || key is "TGA" or "HZC/MULTI" or PsbResources.Tag => "image",
        "MPEG/BROCCOLI" => "video",
        _ => "archive"
    };
    internal static bool Handles(string format)=>format==DiscImages.ReaderKey || Registered.ContainsKey(format);
    internal static string SafeName(string name)
    {
        name=name.Replace('\\','/');
        if(name.Length>1024 || name.Split('/').Any(part=>part.Length>240))throw new InvalidDataException("条目名称过长");
        SafeFiles.Child(Path.GetTempPath(),name);
        return name;
    }

    internal static void InspectLiveMakerOverlay(ScanInventory scan,ScanFile file)
    {
        const string tag="DAT/vf";
        string source=Path.GetRelativePath(scan.Selected,file.Path), owner=Registered[tag];
        long origin=0;
        try
        {
            using var stream=File.OpenRead(file.Path);
            if(!LegacyArchives.TryLocateLiveMakerVffOverlay(stream,out origin))return;
            int entries=LegacyArchives.Inspect(stream,tag,scan.Token,file.Directory);
            string detail=$"已核对 PE 附带 VFF 的目录与 {entries:N0} 个条目范围";
            scan.Findings.Add(new(){File=file,EngineId="livemaker",Format=tag,ReaderKey=tag,Role="archive",
                Strong=true,NativeReadable=true,Entries=entries,EmbeddedOffset=origin,Description=detail});
            scan.Report.ReaderTrials.Add(new(source,owner,"directory-read","accepted",detail,"逐项读取并验证导出"));
        }
        catch(Exception e) when(e is IOException or InvalidDataException or OverflowException or DecoderFallbackException or UnauthorizedAccessException)
        {
            if(origin>0)scan.Report.ReaderTrials.Add(new(source,owner,"candidate","directory-invalid",e.Message,"检查其他可用入口"));
        }
    }

    internal static bool Inspect(ScanInventory scan,ScanFile file,byte[] head,bool executableArchivesOnly=false,
        bool skipWindowsResources=false)
    {
        if(ModernIndieCatalog.Inspect(scan,file,head))return true;
        var h=head.AsSpan();
        string? format=h.Length>=12 && h.StartsWith("FORM"u8) && h[8..12].SequenceEqual("AIFF"u8)?"AIFF":file.Extension==".tga"?"TGA":h.StartsWith("hzc1"u8)?"HZC/MULTI":h.StartsWith("AFS\0"u8)?"AFS":h.StartsWith("YKC0"u8)?"YKC":
            PsbResources.Matches(h,file.Extension)?PsbResources.Tag:
            h.StartsWith("pf2"u8)||h.StartsWith("pf6"u8)||h.StartsWith("pf8"u8)?"PFS":
            file.Extension is ".zip" or ".air" && h.StartsWith("PK\x03\x04"u8)?(file.Extension==".air"?"AIR":"ZIP"):
            file.Extension==".zip" && VnMakerFiles.Matches(h,"PK\x03\x04"u8)?VnMakerFiles.ZipTag:
            FixedDirectoryFormats.Lookup(h,file.Extension)?.Tag??OtherCatalogIndexes.Find(h)??PlainCatalogIndexes.Candidate(h,file.Extension)??CompanionArchives.Candidate(file.Path,file.Extension)??(file.Extension==".mpk"?"MPK":null);
        var alternatives=format!=null ? [format] : FixedDirectoryFormats.Unsigned(file.Extension).Select(f=>f.Tag).ToArray();
        if(format=="PACK/CDPA")alternatives=[..alternatives,"PAK/ACE"];
        if(FixedDirectoryFormats.LooksLikeDpk(h,file.Length))alternatives=[..alternatives,"DPK/SYSD"];
        if(SplitArchiveTables.Candidate(h) is {} split)alternatives=[..alternatives,split];
        if(LegacyAudio.Candidate(h,file.Extension,file.Length) is {} legacy)alternatives=[..alternatives,legacy];
        else if(format==null && GameAudioPorts.Candidate(h,file.Extension,file.Length) is {} audio)
            alternatives=[..alternatives,audio];
        string? picture=WebpImages.IsCandidate(h,file.Extension)?WebpImages.Tag:WrappedPictures.Candidate(h,file.Extension,file.Length);
        if(picture!=null)alternatives=[..alternatives,picture];
        if(ScriptPayloads.Candidate(h,file.Name,file.Length) is {} script)alternatives=[..alternatives,script];
        if(h.StartsWith("EPEG"u8))alternatives=[..alternatives,"EPEG/AV"];
        alternatives=[..alternatives,..LegacyArchives.Candidates(h,file).Where(key => key != CabinetArchives.CabinetTag)];
        if(executableArchivesOnly)alternatives=alternatives.Where(tag=>LegacyArchives.IsWindowsResourceArchive(tag) || tag is "EVB" or "DXR").ToArray();
        if(skipWindowsResources)alternatives=alternatives.Where(tag=>!LegacyArchives.IsWindowsResourceArchive(tag)).ToArray();
        if(alternatives.Length==0)return false;
        string source=Path.GetRelativePath(scan.Selected,file.Path);
        var valid=new List<(string Tag,string Owner,int Entries)>();
        FormatFinding? unreadArchive=null;
        string? ismImage=null;
        foreach(string tag in alternatives)
        {
            string owner=Registered[tag];
            try
            {
                using var stream=File.OpenRead(file.Path);
                int count;
                if(tag=="EPEG/AV"){
                    count=SoftpalEpeg.Inspect(stream,scan.Token);
                    if(count>1)valid.Add((tag,owner,count));
                    continue;
                }
                if(LegacyArchives.Owner(tag)!=null){
                    valid.Add((tag,owner,LegacyArchives.Inspect(stream,tag,scan.Token,tag=="PACK/QLIE"?scan.Selected:tag is "NOA" or "MCDAT/LightVN"?scan.Selected:tag is "CG/DESERT" or "GPK/STACK" or "PAK/AGSI" or "BDT"?scan.RootFor(file.Directory):tag is "BIN/HED" or "BIN/PAC" or "IAR" or "WAR/SAS5" or "WAR2/SAS5" or "GAR/SAS5" or "SEP5" or "MIP"?scan.Selected:file.Directory)));continue;
                }
                if(LegacyAudio.Owner(tag)!=null){
                    LegacyAudio.Validate(file.Path,file.Name,tag,scan.Token,root:scan.Selected);valid.Add((tag,owner,1));continue;
                }
                if(ScriptPayloads.Owner(tag)!=null){
                    ScriptPayloads.Decode(file.Path,file.Name,tag,scan.Token);valid.Add((tag,owner,1));continue;
                }
                if(WrappedPictures.Owner(tag)!=null){
                    WrappedPictures.Validate(file.Path,tag,scan.Token,selectedRoot:scan.Selected);valid.Add((tag,owner,1));continue;
                }
                if(GameAudioPorts.Owner(tag)!=null){
                    var track=GameAudioPorts.Inspect(stream,tag);
                    if(track.Extension==".mp3" && track.Tag=="MP3")GameAudioPorts.Decode(stream,track,scan.Token);
                    valid.Add((track.Tag,GameAudioPorts.Owner(track.Tag)!,1));continue;
                }
                if(tag=="TGA"){TargaImage.Inspect(head,file.Length);count=1;}
                else if(tag=="AIFF"){AiffAudio.Inspect(stream);count=1;}
                else if(tag==PsbResources.Tag){count=PsbResources.Inspect(stream,scan.Token);if(count==0)continue;}
                else if(tag=="HZC/MULTI")count=HzcImage.Header(stream).Frames;
                else if(tag is "ZIP" or "AIR" or VnMakerFiles.ZipTag)
                {
                    using Stream sourceStream=tag==VnMakerFiles.ZipTag?new VnMakerFiles.ZipStream(stream):stream;
                    using var zip=new ZipArchive(sourceStream,ZipArchiveMode.Read,true,ZipText(tag));
                    count=ZipEntries(zip).Count;
                }
                else
                {
                    var entries=IndexedCatalogArchive.Directory(stream,tag,scan.Token).Rows;
                    count=entries.Count;
                    if(tag=="ISA")ismImage=FirstIsmPng(stream,entries,scan.Token);
                }
                valid.Add((tag,owner,count));
            }
            catch(Exception e) when(e is IOException or InvalidDataException or OverflowException or DecoderFallbackException or UnauthorizedAccessException)
            {
                bool knownUnread=tag=="CPK" || tag=="BIN/HED" && HasElfHedSignature(scan,file);
                if(knownUnread)
                    unreadArchive??=new(){File=file,Format=DisplayTag(tag),ReaderKey=tag,Role="archive",Strong=true,
                        Description="封包格式标识已确认，目录未通过验证",Warning=e.Message};
                bool pcArchive=tag is "BOX" or "PCARC" or "NKPACK/NekoNovel" or "PidaV1" || tag=="DAT/GDP" && file.Extension==".gdp";
                if(knownUnread || pcArchive || tag=="PP/ILLUSION" || tag is "LPK" or "LIBP" or "ALL/GIGA" or "FPK" || tag=="SWF" || tag=="EVB" && h.StartsWith("EVB\0"u8) || tag=="DXR" && file.Extension!=".exe" || tag is "IKURA/GDL" or "IDA" or "SERAPH/ARCH" or "MCDAT/LightVN" or "PAK/HyPack" || tag is "CSAF" or "WAR/1.0" or "WAR" or "DAT/GX4LIB" || tag=="GRP/ICE" && file.Extension==".grp" || tag is "BIN/DXLIB" or "PCF" or "PAK/EAGLS" || tag is "ARC/AZ" or "ARC/AZ/encrypted" or "ARC/AZ/ISAAC" or "DATA/Csystem" or "ARC/Cyberworks/2" || LegacyArchives.IsConsoleArchive(tag) || LegacyArchives.IsExtendedConsoleArchive(tag) ||
                    LegacyArchives.IsConsolePs2Archive(tag) || LegacyArchives.IsClassicDirectoryArchive(tag) ||
                    LegacyArchives.IsCatAndFrontWingArchive(tag) || LegacyArchives.IsDiscoveryLunePiasArchive(tag) ||
                    tag is "P00" or "FPD" or "PD/KAAS" or "DAT/vf" or "KOTORI/Xuse" or "WAG" or "KOE" or "VIDEO/LEAF" ||
                    format!=null || LegacyAudio.Owner(tag)!=null || ScriptPayloads.Owner(tag)!=null || GameAudioPorts.Owner(tag)!=null ||
                    WrappedPictures.Owner(tag)!=null || SplitArchiveTables.Owner(tag)!=null || tag is "GPK/STACK" or "ADS" or "BDT" or "PAK/AGSI" or "PAC/NEXAS" or "DPM" or "BYTES/UNITY" or "DSM/UNITY" or "ASSETS/UNITY" or "BIN/IDX" or "UNITY/FS" or "DAT/JAM" or "DAT/PCG" or "BIN/HED" or "BIN/ACPXPK" or "PCD/IMAGE" or "DAT/FLK" or "YK/KOEI" or "DAT/WEAPON" or "LAX" or "ARC/FOMA" or "BIN/OZ" or "GPC7" or "PAC/DAI" or "MGS" or "PCK/TAMAMO" or "MGPK" or "TAC" or "PAK/VC" or "TCD" or "ARC/Tactics" or "ARC/Tactics/2" or "IAR" or "SEC5" or "DAT/MK2" or "PCK/AVG" or "DPK" or "MBL" or "MMA" or "A5R" or "PAK/G2" or "VAFS" or "BIN/PAC" or "MCA" or "MRG/FC01" or "MRG/2" or "LST" or "FLT" or "CAF" || tag is "EPK/Ellefin" or "PAK/vav" or "CMB" || tag is "YSK" or "KCAP" or "SDAT" || tag is "PACK/EXFS" or "PL00/KAGUYA" or "ARC/AF01" || tag is "GAR/SAS5" or "SEP5" or "MIP" || tag is "PL10/KAGUYA" or "CHR/Palette" || tag=="CG/PARSLEY/1" && file.Name.StartsWith("CG",StringComparison.OrdinalIgnoreCase) || tag is "G2" or "DAT/HED" || tag=="EME" || tag is "NPA" or "NPA-SG" or "NPK" || tag=="DAT/RepiPack" || tag=="NOA" || tag is "SXSTORAGE" or "DAT/IGS" || tag=="ERI/MULTI" || tag is "ANI" or LegacyArchives.TlgQoiArchiveKey || tag is "DAT/NEKOPACK" or "NEKOPACK/1" or "NEKOPACK/2" || tag=="PAZ" || tag is "ASD/SPIEL" or "ASD/KTOOL" or "FPK/MOONHIR" || tag=="CPZ" || tag=="PACK/QLIE" || tag==LegacyArchives.HibikiDatArchive || LegacyArchives.IsNonColor(tag))
                    scan.Report.ReaderTrials.Add(new(source,owner,"candidate","directory-invalid",e.Message,
                        LegacyArchives.IsNonColor(tag)?"核对名称索引、条目边界与压缩校验":"检查其他来源与目录变体"));
            }
        }
        if(valid.Count==2)
        {
            var pair=valid[0].Tag is "NCL/URAN" or "Uran.NclImage"
                ? (Archive:"NCL/URAN",Image:"Uran.NclImage")
                : (Archive:"MGX",Image:"MGX/IMAGE");
            var single=valid.FindIndex(v=>v.Tag==pair.Archive && v.Entries==1);
            if(single>=0 && valid.Any(v=>v.Tag==pair.Image))
            {
                var archived=valid[single];
                scan.Report.ReaderTrials.Add(new(source,archived.Owner,"candidate","single-image",
                    "目录只包含一个条目，像素解码已核验","使用单图读取器"));
                valid.RemoveAt(single);
            }
        }
        if(valid.Any(item=>item.Tag=="HIP" && valid.Any(archive=>archive.Tag=="HIP/ARC" && archive.Entries==1)))
            PreferVerifiedContainer("HIP","HIP/ARC", "HIP 目录只包含一幅已校验图像");
        else
            PreferVerifiedContainer("HIP/ARC","HIP", "HIP 帧目录已核对");
        PreferVerifiedContainer("DPNG/ARC","DPNG", "DPNG 分块目录已核对");
        PreferVerifiedContainer("EPEG/AV","EPEG", "EPEG 的全部帧已核对");
        PreferVerifiedContainer("EPEG/AV","EPG/AUDIO", "嵌入音轨由 EPEG 容器逐项提取");
        PreferVerifiedContainer("ARC/ZENOS","ARC/RPM", "固定 16 字节名称的 Zenos 目录已核对");
        PreferVerifiedContainer("PAC/PLANTECH/IMAGE","PAC/PLANTECH", "已验证内嵌位图的自上而下像素顺序");
        if(valid.Any(v=>v.Tag=="ERI/MULTI") && valid.Any(v=>v.Tag=="ERI"))
        {
            var individual=valid.Single(v=>v.Tag=="ERI");
            scan.Report.ReaderTrials.Add(new(source,individual.Owner,"candidate","eri-frame-directory",
                "已确认 ERI 帧目录","从帧目录逐项解码"));
            valid.Remove(individual);
        }
        if(valid.Any(v=>v.Tag=="DSM/UNITY"))
        {
            foreach(var alias in valid.Where(v=>v.Tag=="DSM/UTAGE"))
                scan.Report.ReaderTrials.Add(new(source,alias.Owner,"candidate","same-dsm-payload",
                    "两条入口读取的是同一份 UTF-8 文本，文件含 UTF-8 标记","按 Unity 封包入口提取一次"));
            valid.RemoveAll(v=>v.Tag=="DSM/UTAGE");
        }
        if(valid.Any(v=>LegacyArchives.IsWindowsResourceArchive(v.Tag)) &&
            valid.Any(v=>!LegacyArchives.IsWindowsResourceArchive(v.Tag)))
        {
            foreach(var item in valid.Where(v=>LegacyArchives.IsWindowsResourceArchive(v.Tag)))
                scan.Report.ReaderTrials.Add(new(source,item.Owner,"candidate","engine-container-preferred",
                    "同一文件命中引擎封包入口","由引擎封包入口提取"));
            valid.RemoveAll(v=>LegacyArchives.IsWindowsResourceArchive(v.Tag));
        }
        if(valid.Any(v=>v.Tag=="BIN/Dogenzaka") && valid.Any(v=>v.Tag=="BIN/?"))
        {
            var generic=valid.Single(v=>v.Tag=="BIN/?");
            scan.Report.ReaderTrials.Add(new(source,generic.Owner,"candidate","typed-bin-directory",
                "全部条目均满足 Dogenzaka 的类型与载荷字段","使用带类型字段的目录"));
            valid.Remove(generic);
        }
        if(valid.Count==2)
        {
            int archive=valid.FindIndex(v=>LegacyArchives.ConsolePs2PayloadAlias(v.Tag)!=null);
            if(archive>=0 && LegacyArchives.ConsolePs2PayloadAlias(valid[archive].Tag)==valid[1-archive].Tag)
            {
                var texture=valid[1-archive];
                scan.Report.ReaderTrials.Add(new(source,texture.Owner,"candidate","same-container-payload",
                    "纹理由已核验的封包入口提供","从封包提取 TIM2 条目"));
                valid.RemoveAt(1-archive);
            }
        }
        if(valid.Count>1)
        {
            var companion=valid.Where(v=>LegacyArchives.IsMappedContainer(v.Tag) && v.Entries>0).ToArray();
            if(companion.Length==1 && valid.All(v=>v==companion[0] || DirectPayload(v.Tag) ||
                v.Tag=="AR2/NEON" && companion[0].Tag=="AR2/IDX"))
            {
                foreach(var v in valid.Where(v=>v!=companion[0]))
                    scan.Report.ReaderTrials.Add(new(source,v.Owner,"candidate","covered-by-companion-index","同作索引已确认封包内的载荷范围","通过封包目录逐项解码"));
                valid=[companion[0]];
            }
        }
        if(valid.Count!=1)
        {
            // Preserve directory failure evidence for coverage while allowing subsequent probes to claim the source.
            if(valid.Count==0 && unreadArchive!=null)scan.Findings.Add(unreadArchive);
            foreach(var item in valid)
                scan.Report.ReaderTrials.Add(new(source,item.Owner,"candidate","ambiguous-directory","多个读取器的目录同时成立","核对条目内容或同作索引"));
            return false;
        }
        var hit=valid[0];
        if(hit.Tag is "BIZ" or "GIZ/2" && LegacyPictures.AdvizPaletteRoot(file.Directory,scan.Selected) is {} paletteRoot)
            scan.AddCompanionRoot(file.Directory,paletteRoot);
        string label=DisplayTag(hit.Tag);
        bool media=LegacyAudio.Owner(hit.Tag)!=null || hit.Tag is "TGA" or "AIFF" || GameAudioPorts.Owner(hit.Tag)!=null || WrappedPictures.Owner(hit.Tag)!=null || ScriptPayloads.Owner(hit.Tag)!=null;
        string detail=media?$"{label} 的格式字段通过，导出时逐项解码":$"{hit.Tag} 的目录和 {hit.Entries:N0} 个条目已核对";
        scan.Findings.Add(new(){File=file,EngineId="catalog-archives",Format=label,ReaderKey=hit.Tag,Role="archive",NativeReadable=true,Strong=true,Entries=hit.Entries,Description=detail});
        scan.Report.ReaderTrials.Add(new(source,hit.Owner,media?"header-read":"directory-read","accepted",detail,"逐项读取并验证导出"));
        if(hit.Tag=="ISA" && ismImage!=null)
            scan.Report.ReaderTrials.Add(new(source.Replace('\\','/')+"/"+ismImage,WrappedPictures.IsmPngOwner,"header-read","accepted",
                "有效 ISA 条目的 PNG 文件头成立","按 ISA 图像规则核验颜色与透明度"));
        return true;

        void PreferVerifiedContainer(string container, string covered, string note)
        {
            if (!valid.Any(item=>item.Tag==container)) return;
            foreach (var item in valid.Where(item=>item.Tag==covered))
                scan.Report.ReaderTrials.Add(new(source,item.Owner,"candidate","covered-by-container",note,"使用已核验的专用目录"));
            valid.RemoveAll(item=>item.Tag==covered);
        }
    }

    private static bool HasElfHedSignature(ScanInventory scan,ScanFile file)
    {
        if(LegacyArchives.ElfHedIndex(file.Path) is not {} path)return false;
        var sidecar=scan.DirectFiles(file.Directory).Find(source=>ScanInventory.Same(source.Path,path));
        return sidecar!=null && scan.Read(sidecar,0,4).AsSpan().SequenceEqual("hed\0"u8);
    }

    private static string? FirstIsmPng(FileStream input,List<IndexedCatalogArchive.Row> rows,CancellationToken token)
    {
        Span<byte> prefix=stackalloc byte[33];
        foreach(var entry in rows.Where(r=>r.Length>=33).Take(512))
        {
            token.ThrowIfCancellationRequested();
            input.Position=entry.Offset;
            input.ReadExactly(prefix);
            if(WrappedPictures.HasPngHeader(prefix,entry.Length))return entry.Name;
        }
        return null;
    }

    private static bool DirectPayload(string key)=>LegacyAudio.Owner(key)!=null || GameAudioPorts.Owner(key)!=null ||
        WrappedPictures.Owner(key)!=null || ScriptPayloads.Owner(key)!=null || key is "TGA" or "AIFF";

    private static Encoding ZipText(string tag)=>tag=="AIR"?Encoding.UTF8:DataJson.Japanese;

    private static List<ZipArchiveEntry> ZipEntries(ZipArchive zip)
    {
        if(zip.Entries.Count>200000)throw new InvalidDataException("ZIP 目录过大");
        var files=new List<ZipArchiveEntry>();
        foreach(var entry in zip.Entries)
        {
            if(entry.FullName.EndsWith('/') || entry.FullName.EndsWith('\\'))continue;
            SafeName(entry.FullName);files.Add(entry);
        }
        if(files.Count==0)throw new InvalidDataException("ZIP 没有文件条目");
        return files;
    }
    internal static IEnumerable<ResourceSlice> Read(string path,string format,CancellationToken token,Action<string,string,string>? reject,string root,
        IReadOnlyList<string>? approvedDiscCompanions = null,Action<string,string,string>? rejectMissingMember=null)
    {
        if(format==DiscImages.ReaderKey)return DiscImages.Read(path,root,token,approvedDiscCompanions??[]);
        if(ModernIndieCatalog.TryFormat(format,out _))return ModernIndieCatalog.Read(path,format,token,rejectMissingMember??reject,root);
        if(LegacyArchives.Owner(format)!=null)return LegacyArchives.Read(path,format,token,rejectMissingMember??reject,root);
        if(LegacyAudio.Owner(format)!=null)return ReadLegacyAudio(path,format,token);
        if(ScriptPayloads.Owner(format)!=null)return ScriptPayloads.Read(path,format,token);
        if(WrappedPictures.Owner(format)!=null)return WrappedPictures.Read(path,format,token,root);
        if(GameAudioPorts.Owner(format)!=null){
            return ReadAudio(path,format,token);
        }
        if(format is "TGA" or "AIFF"){
            var name=Path.GetFileName(path);
            if(format=="AIFF" && Path.GetExtension(name).ToLowerInvariant() is not (".aif" or ".aiff"))name+=".aiff";
            return [new(path,name,0,new FileInfo(path).Length,null,format){OriginalName=name,ArchiveIndex=0}];
        }
        if(format=="MPEG/BROCCOLI") return MpegProgramStream.Read(path);
        if(format==PsbResources.Tag)return PsbResources.Read(path,token,reject);
        if(format=="EPEG/AV")return SoftpalEpeg.ReadMembers(path,token);
        if(format=="HZC/MULTI")return HzcImage.ReadFrames(path,token);
        if(format is "ZIP" or "AIR" or VnMakerFiles.ZipTag)return ReadZip(path,format,token,rejectMissingMember??reject);
        return IndexedCatalogArchive.Read(path,format,token,rejectMissingMember??reject);
    }
    private static IEnumerable<ResourceSlice> ReadLegacyAudio(string path,string format,CancellationToken token)
    {
        string name=Path.GetFileName(path);
        LegacyAudio.Validate(path,name,format,token);
        yield return new(path,name,0,new FileInfo(path).Length,null,format){OriginalName=name,ArchiveIndex=0};
    }
    internal static IEnumerable<ResourceSlice> ReadAudio(string path,string format,CancellationToken token)
    {
        using var file=File.OpenRead(path);
        byte[] prefix=new byte[(int)Math.Min(96,file.Length)];file.ReadExactly(prefix);
        var detected=GameAudioPorts.Candidate(prefix,Path.GetExtension(path).ToLowerInvariant(),file.Length);
        if(detected==null)throw new InvalidDataException("提取时未找到扫描记录中的音频头");
        var layout=GameAudioPorts.Inspect(file,detected);
        if(layout.Tag!=format)throw new InvalidDataException("音频格式发生变化");
        if(layout.Extension is ".ogg" or ".mp3")GameAudioPorts.Decode(file,layout,token);
        string name=Path.GetFileName(path);
        yield return new(path,name,0,file.Length,null,format){OriginalName=name,ArchiveIndex=0};
    }
    private static IEnumerable<ResourceSlice> ReadZip(string path,string tag,CancellationToken token,Action<string,string,string>? reject)
    {
        using var stream=File.OpenRead(path);
        using Stream sourceStream=tag==VnMakerFiles.ZipTag?new VnMakerFiles.ZipStream(stream):stream;
        using var zip=new ZipArchive(sourceStream,ZipArchiveMode.Read,true,ZipText(tag));
        int index=-1;
        foreach(var entry in ZipEntries(zip))
        {
            token.ThrowIfCancellationRequested();index++;
            byte[] bytes;
            try
            {
                bytes=ReadZipEntry(entry,128*1024*1024,token);
            }
            catch(Exception ex) when(ex is IOException or InvalidDataException or NotSupportedException)
            {reject?.Invoke(path,entry.FullName,ex.Message);continue;}
            yield return new(path,SafeName(entry.FullName),0,entry.CompressedLength,bytes,tag){OriginalName=entry.FullName,ArchiveIndex=index};
        }
    }
    private static readonly uint[] CrcTable=Enumerable.Range(0,256).Select(n=>{
        uint c=(uint)n;
        for(int bit=0;bit<8;bit++)c=(c>>1)^((c&1)==0?0:0xedb88320u);
        return c;
    }).ToArray();
    internal static uint Crc32(byte[] bytes)
    {
        uint crc=uint.MaxValue;
        foreach(byte b in bytes)crc=CrcTable[(byte)(crc^b)]^(crc>>8);
        return ~crc;
    }
}
