using System.Text;
using System.Text.RegularExpressions;

namespace BlueBox.Core;

public static class ResourceGroups
{
    private const string ArchiveDirectoryEvidence = "封包内目录 ";
    private static readonly Regex DirectorySortPrefix = new(@"^\d+[_-]+", RegexOptions.CultureInvariant);

    internal static bool WriteIndex(ProjectSession project)
    {
        string path=Path.Combine(project.Root,"分类索引.json");
        if(File.Exists(path) && (File.GetAttributes(path)&FileAttributes.ReparsePoint)!=0)return false;
        SafeFiles.CheckWritePath(path);
        var groups=project.Assets.GroupBy(a=>a.BrowseCategory.Length>0?a.BrowseCategory:a.Category);
        var current=groups.ToDictionary(g=>g.Key,g=>g.Select(a=>new{a.Name,a.Package,a.RawPath,a.PreviewPath,a.State,a.Dependency,a.DependencyAssetId,a.CategoryEvidence}).ToArray());
        byte[] data=System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(current,DataJson.Options);
        string hash=Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(data));
        if(File.Exists(path)){
            string old=SafeFiles.HashFile(path);
            if(old==hash){project.Document.CategoryIndexHash=hash;return true;}
            if(old!=project.Document.CategoryIndexHash){
                // Older native exports used one of these two schemas and did not save an index checksum.
                var raw=project.Assets.GroupBy(a=>a.Category);
                string Hash<T>(T x)=>Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(x,DataJson.Options)));
                if(old!=Hash(raw.ToDictionary(g=>g.Key,g=>g.Select(a=>new{a.Name,a.Package,a.RawPath,a.PreviewPath,a.State,a.Dependency}))) &&
                   old!=Hash(raw.ToDictionary(g=>g.Key,g=>g.Select(a=>new{a.Name,a.Package,a.RawPath,a.PreviewPath,a.State,a.Dependency,a.DependencyAssetId}))))return false;
            }
        }
        SafeFiles.WriteReplacement(path, stream => stream.Write(data));
        project.Document.CategoryIndexHash=hash;
        return true;
    }

    // Keep the engine's names as provenance; labels and groups are a browsing view.
    public static EvidenceReviewReport Apply(ProjectSession project, CancellationToken token, IReadOnlyDictionary<string,string>? reviewChecks) =>
        Apply(project, token, reviewChecks, rules: null);

    public static EvidenceReviewReport Apply(ProjectSession project, CancellationToken token=default,
        IReadOnlyDictionary<string,string>? reviewChecks=null, OrganizeRules? rules=null)
    {
        rules ??= OrganizeRules.Load(BlindRoundPaths.DefaultState, project.Root);
        var scriptAudio = new ScriptAudioProof(project.Root, token);
        var browse = project.BrowseIndex;
        if (browse == null) scriptAudio.RecheckNativeLinks(project);
        bool avg = project.Document.Engine.StartsWith("AVG32", StringComparison.OrdinalIgnoreCase);
        var kineticRoles=project.Document.Engine==KineticArchive.Engine?project.Assets.GroupBy(a=>a.Package,StringComparer.OrdinalIgnoreCase)
            .Where(g=>g.Any(a=>a.State=="Kinetic-G00")).ToDictionary(g=>g.Key,g=>new KineticImageRoles(g,project.Root,token),StringComparer.OrdinalIgnoreCase):null;
        var avgRoles=avg ? new AvgImageRoles(project,token) : null;
        var siglusGallery = project.Document.Engine == SiglusGame.Engine ? SiglusImages.Gallery(project, token) : null;
        bool cat = project.Document.Engine.StartsWith("CatSystem2", StringComparison.OrdinalIgnoreCase);
        bool bruns = project.Document.Engine.StartsWith("Bruns", StringComparison.OrdinalIgnoreCase);
        var restored=project.Document.Engine==RealLiveGame.Engine?project.Assets.Where(a=>a.Kind=="image" && a.ImageVariant.StartsWith("G00/")).Select(a=>a.Package).ToHashSet(StringComparer.OrdinalIgnoreCase):null;
        var gallery = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var list = cat ? project.Assets.FirstOrDefault(a => a.Name.Equals("cglist.dat",StringComparison.OrdinalIgnoreCase)) : null;
        if(list!=null && SafeFiles.Within(list.RawPath,project.Root) && File.Exists(list.RawPath)){
            try {
                using var stream=File.OpenRead(list.RawPath);
                if(stream.Length<=4*1024*1024){
                    byte[] data=new byte[(int)stream.Length];stream.ReadExactly(data);
                    foreach(Match m in Regex.Matches(Encoding.Latin1.GetString(data),@"(?:^|\x00)([A-Za-z0-9_]{2,40})(?=\x00)"))
                        gallery.Add(m.Groups[1].Value);
                }
            } catch(IOException){}
        }
        var scripts=project.Lines.Select(l=>l.SourceScript).Where(s=>s.Length>0).ToHashSet(StringComparer.OrdinalIgnoreCase);
        bool kirikiri = project.Document.Engine is "Kirikiri / XP3" or "Kirikiri" or "kirikiri";
        var catalog=kirikiri?KirikiriAssets.Catalog(project,token):null;
        var imageNames=catalog is null?null:project.Assets.Where(a=>a.Kind=="image").ToLookup(a=>Path.GetFileNameWithoutExtension(a.Name),StringComparer.OrdinalIgnoreCase);
        var referenced=project.Lines.SelectMany(l=>l.VoicePaths).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var readablePackages=project.Document.PackageCoverage.Where(p=>p.DirectoryReadable && !p.Temporary)
            .Select(p=>p.Source).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach(var a in project.Assets){
            token.ThrowIfCancellationRequested();
            a.CategoryEvidence=a.EntranceCategoryEvidence??"";
            if(a.EntranceEngine!=null){
                a.BrowseCategory=a.Category;
                a.BrowseGroup=a.EntranceBrowseGroup??"";
                continue;
            }
            var stem=Path.GetFileNameWithoutExtension(a.Name).ToUpperInvariant();
            var ext=Path.GetExtension(a.Name).ToLowerInvariant();
            string package = kirikiri && a.SourceBinding is { Source.Length: > 0 } binding ? binding.Source : a.Package;
            string[] parts=package.Replace('\\','/').Split('/',StringSplitOptions.RemoveEmptyEntries);
            string top=parts.FirstOrDefault()?.ToLowerInvariant()??"";
            string pack=Path.GetFileNameWithoutExtension(top);
            string Prefix(string pattern)=>Regex.Match(stem,pattern,RegexOptions.CultureInvariant).Groups[1].Value;
            string group="",category=a.Category;
            if (siglusGallery != null && a.Kind == "image" && a.ImageVariant == SiglusImages.FrameFormat)
            {
                group = ext == ".g01" ? "G01 覆盖" : "";
                if (siglusGallery.TryGetValue(stem, out string? galleryEvidence))
                {
                    category = "CG";
                    a.CategoryEvidence = galleryEvidence + (group.Length == 0 ? "" : " · G01 覆盖");
                }
            }
            if(kirikiri || project.Document.Engine=="YU-RIS / YPF"){
                string[] folders=a.Name.Replace('\\','/').Split('/');
                string source=Path.GetFileNameWithoutExtension(parts.LastOrDefault()??"");
                var pathRoles = folders.SkipLast(1).Reverse();
                var roles=(kirikiri && a.SourceBinding != null ? pathRoles.Prepend(source) : pathRoles.Append(source))
                    .Select(s=>s.ToLowerInvariant());
                foreach(string rawRole in roles){
                    string role=rawRole;
                    if(kirikiri){
                        var scaled=Regex.Match(role,@"^(bgimage|fgimage|evimage)(?:720|1080|1440|2160)p?$");
                        if(scaled.Success)role=scaled.Groups[1].Value;
                        else if(Regex.IsMatch(role,@"^vol[0-9]+voice$"))role="voice";
                    }
                    string inferred=(a.Kind,role) switch{
                        ("image","bgimage" or "bg")=>"背景",("image","fgimage" or "stimage" or "stand" or "st")=>"立绘",
                        ("image","evimage" or "evimage2" or "ev" or "ev2")=>"CG",("image","cgsys" or "uipsd" or "ui" or "system")=>"界面",
                        ("image","rule")=>"蒙版",("audio","voice" or "vo" or "vof")=>"语音",
                        ("audio","bgm" or "music" or "sn")=>"音乐",("audio","se" or "sound")=>"音效",("audio","sysvoice")=>"系统语音",
                        ("script","scenario" or "bn")=>"剧情脚本",_=>""
                    };
                    if(inferred.Length>0 && category is not ("分层图像" or "动画纹理" or "静态预览")){
                        category=inferred;
                        if (kirikiri && a.SourceBinding != null && rawRole.Equals(source, StringComparison.OrdinalIgnoreCase))
                            a.CategoryEvidence = "来源包 " + package;
                        break;
                    }
                }
                if (kirikiri)
                {
                    if (a.Category == "语音音量表")
                        (a.Kind, a.Category, category) = ("script", "脚本与文案", "脚本与文案");
                    if ((a.Kind == "other" || a.Kind == "script" && ext == ".csv") &&
                        KirikiriAssets.AuxiliaryAsset(a.Name,a.RawPath,project.Root) is { } auxiliary)
                        (a.Kind, a.Category, category) = (auxiliary.Kind, auxiliary.Category, auxiliary.Category);
                    if (category == KirikiriAssets.LipDataCategory) a.CategoryEvidence = KirikiriAssets.LipDataEvidence;
                }
                if(a.Kind=="image" && stem.StartsWith("BG_",StringComparison.Ordinal) && category=="其他图像")category="背景";
                if(ext is ".ks" or ".ybn" or ".scn")category="剧情脚本";
                if(ext==".scn" && project.Document.Engine=="Kirikiri / XP3")
                    group=a.IsLooseScenario?"外置版本":"封包版本";
            }
            if(project.Document.Engine==RealLiveGame.Engine){
                if(category=="待解码资源" && restored!.Contains(a.Package))category="源文件留档";
                if(a.Kind=="image"){
                    group=top=="g00_sc"?"汉化图像":top=="clfvbak"?"备份版":"主图像";
                    a.CategoryEvidence=category switch {"CG"=>"CGTABLE 条目同名","立绘"=>"角色图像名、G00 区域与脚本前景槽 1001–1003 同时命中",
                        "背景"=>"脚本背景槽 1000 与 BG 图名一致","立绘候选"=>"仅符合角色图名，未见静态前景槽证据",_=>""};
                }else if(category=="语音")group=Path.GetFileNameWithoutExtension(a.Package);
            }
            if(a.Kind=="image"){
                if(avg){
                    if(Regex.IsMatch(stem,@"^(?:CGMODE|CGM_|MENU|TMENU|MSG_|ROLL_|STAFF|S_OP)"))category="界面";
                    else if(Regex.IsMatch(stem,@"^BG[A-Z]*\d"))category="背景";
                    else {
                        var (role,evidence)=avgRoles!.Classify(a,project.Root,stem);
                        if(role.Length>0){category=role;a.CategoryEvidence=evidence;}
                        if(role is "CG" or "立绘")group=Prefix(@"^(?:CG|FG)([A-Z]+)");
                    }
                } else if(cat){
                    if(gallery.Contains(stem))category="CG";
                    else if(Regex.IsMatch(stem,@"^BG(?:I_|\d)"))category="背景";
                    else if(Regex.IsMatch(stem,@"^(CGMODE|CGV_|MENU|MSG|CONFIG|TITLE|HIST|BTN|BUTTON)"))category="界面";
                    else group=Prefix(@"^([A-Z]{2,10})\d");
                } else if(bruns){
                    if(pack=="font"||stem is "MENUBAR" or "MSGWIN")category="界面";
                    else if(pack=="parts")category="图像部件";
                    else if(pack=="image")category="场景图像";
                }
                if(group.Length==0 && category is "立绘" or "头像与表情")group=Prefix(@"^(ST\d{2}|FA\d{2})");
                if(a.ImageVariant.Contains("PGD3",StringComparison.OrdinalIgnoreCase)||a.DependencyAssetId.Length>0)
                    group=Path.Combine(group,"差分还原");
            } else if(a.Kind=="audio"){
                if(pack is "bgm" or "music")category="音乐";
                else if(pack is "se" or "effect")category="音效";
                else if(pack.StartsWith("pcm_")&&cat){category="语音";group=pack.ToUpperInvariant();}
                else if(avg&&top=="dat"&&parts.Length==3 && Regex.IsMatch(parts[1],@"^[0-9a-fA-F]{1,2}$")){
                    category="语音";group=parts[1].ToUpperInvariant();
                } else if(avg&&top=="dat"&&parts.Length==2)category="音效";
                if(referenced.Contains(a.RawPath)){
                    category="语音";
                    if(browse!=null)a.CategoryEvidence="脚本引用 · 音轨待核验";
                }
                if(category=="语音"&&group.Length==0){
                    group=bruns?Prefix(@"^K(\d{2})\d{5}$"):Prefix(@"^(VO\d{2,3})_");
                }
            } else if(a.Kind=="video")category="视频";
            else if(ext==".ks" && project.Document.Engine=="Kirikiri / XP3" && KirikiriAssets.TextRole(a.Name)=="system-text")category="界面脚本";
            else if(ext==".ks" && project.Document.Engine=="Kirikiri / XP3" && KirikiriAssets.TextRole(a.Name)=="test-text")category="测试脚本";
            else if(category=="剧情脚本" || scripts.Contains(a.Id) || ext is ".cst" or ".bso" || (avg && stem.StartsWith("SEEN")))category="剧情脚本";
            else if(a.Kind=="metadata")category=a.Category;
            else if(IsConfiguration(ext))category="脚本与配置";
            else if(pack=="scene")category="剧情脚本";
            else if(category=="脚本与文案")category="脚本与配置";
            if(project.Document.Engine==BurikoArchive.Engine && a.ArchiveIndex.HasValue)
            {
                if(a.Kind=="image")
                {
                    category="其他图像";
                    if(Regex.IsMatch(stem,@"^EV[0-9]")) {category="CG候选";a.CategoryEvidence="EV 数字命名，待鉴赏清单或脚本确认";}
                    else if(Regex.IsMatch(stem,@"^BG[0-9]")) {category="背景候选";a.CategoryEvidence="BG 数字命名，待脚本确认";}
                    else if(stem.StartsWith("MASK_")) {category="蒙版候选";a.CategoryEvidence="MASK 命名";}
                }
                else if(a.Kind=="audio")
                {
                    category="其他音频";
                    if(referenced.Contains(a.RawPath))
                    {
                        category="语音";
                        a.CategoryEvidence=browse==null?"显示指令前的唯一音轨引用":"显示指令前的唯一音轨引用 · 音轨待核验";
                    }
                }
                group=Path.GetFileName(a.Package);
            }
            if(catalog!=null && category is ("其他图像" or "其他音频" or "音乐") &&
               (a.Kind!="image" || imageNames![stem].Take(2).Count()==1) &&
               catalog.TryGetValue((a.Kind,stem),out var fromCatalog) && fromCatalog.Length>0){
                category=fromCatalog;a.CategoryEvidence=a.Kind=="image"?"cglist.csv 文件名精确匹配":"soundlist.csv 音轨名精确匹配";
            }
            if(a.State=="Kinetic-G00" && kineticRoles!=null && kineticRoles.TryGetValue(a.Package,out var imageRoles))
                (category,a.CategoryEvidence,group)=imageRoles.Classify(a);
            if(a.State=="Kinetic-覆盖图像" && kineticRoles!=null && kineticRoles.TryGetValue(a.Package,out var localRoles)){
                var role=localRoles.Classify(a);category="本机覆盖图像";group=Path.Combine(Path.GetDirectoryName(a.Name)??"",role.Category);
                a.CategoryEvidence=a.ImageVariant+" · "+role.Evidence;
            }
            if(a.State=="Kinetic-OVK"){group=Path.GetFileNameWithoutExtension(a.OriginalName??"")+" (OVK)";a.CategoryEvidence=browse==null?"主包内嵌 OVK 目录与完整 Vorbis 校验":"主包内嵌 OVK 目录 · 音轨待核验";}
            if(category is "其他图像" or "其他音频" or "其他") category=category=="其他"?"其他资源":category;
            if(project.Document.ScenarioCatalogIds.Contains(a.Id)){category="场景与角色索引";group="";}
            if(a.State=="NWK 音轨已转 WAV" && a.ArchiveIndex.HasValue && a.Kind=="audio"){
                category="语音";group=Path.GetFileNameWithoutExtension(a.Package);
                a.CategoryEvidence=browse==null?"NWK 配音包及槽号，全轨 NWA 已解码为 PCM":"NWK 配音包及槽号 · 音轨待核验";
            }
            a.BrowseCategory=category;a.BrowseGroup=group;
        }
        var review=OrganizationChecks.Apply(project,reviewChecks,token,catalog,imageNames);
        string? profile=StaticScenarioFiles.Profile(project);
        bool ownedScenarioSources=profile!=null && StaticScenarioFiles.NeedsOwnedSources(profile);
        var existingEvidence = browse?.ScenarioEvidence is { } scenario && scenario.Inventory.Profile == profile ? scenario : null;
        var scopedInventory=existingEvidence?.Inventory ?? (profile!=null && (ownedScenarioSources || profile==StaticScenarioFiles.Yuris)
            ? new StaticScenarioInventory(project,profile) : null);
        bool hasScenarioSources=ownedScenarioSources && scopedInventory!.Assets.Any(group=>
            StaticScenarioFiles.IsScript(profile!,group.Key) && group.Any(asset=>scopedInventory.IsScriptAsset(asset,group.Key)));
        var scriptRoles=ScenarioResourceRoles.FromVerifiedScripts(project,scriptAudio,token,scopedInventory,existingEvidence);
        var vffPackages=project.Document.PackageCoverage.Where(p=>p.DirectoryReadable && !p.Temporary && p.Format=="DAT/vf")
            .Select(p=>p.Source.Replace('\\','/')).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var liveMakerGallery=vffPackages.Count>0?LiveMakerGallery.Read(project,vffPackages,token):null;
        foreach(var asset in project.Assets){
            token.ThrowIfCancellationRequested();
            string engine=asset.ArchiveIndex.HasValue && vffPackages.Contains(asset.Package.Replace('\\','/'))
                ?"LiveMaker":asset.EntranceEngine??project.Document.Engine;
            if(hasScenarioSources && asset.Kind is "image" or "audio" && scopedInventory!.LogicalName(asset)!=null)
            {
                string? musicaCategory = profile == StaticScenarioFiles.Musica && scopedInventory.IsArchiveAsset(asset)
                    ? MusicaScenario.ArchiveCategory(asset) : null;
                asset.BrowseCategory=musicaCategory ?? (asset.Kind=="image"?"其他图像":"其他音频");
                asset.BrowseGroup="";
                asset.CategoryEvidence=musicaCategory == null ? "" : "Musica PAZ 封包 " + asset.Package;
            }
            else asset.BrowseCategory=ApplyArchiveDirectory(asset,asset.BrowseCategory,engine,readablePackages);
            if (asset.Kind == "script" && asset.BrowseCategory == "剧情脚本" &&
                scopedInventory?.YurisOverlayPackage(asset) is { } overlayPackage &&
                StaticScenarioFiles.YurisMountedMember(asset) is { } overlayMember)
            {
                asset.BrowseGroup = Path.Combine("EVB 虚拟覆盖", overlayPackage.Replace('/', Path.DirectorySeparatorChar));
                asset.CategoryEvidence = $"EVB 已解包目录 · {overlayMember}";
            }
            if(liveMakerGallery!=null && liveMakerGallery.TryGetValue(asset.Id,out var galleryEvidence)){
                asset.BrowseCategory="CG";
                asset.BrowseGroup="";
                asset.CategoryEvidence=galleryEvidence;
            }
            if(scriptRoles.TryGetValue(asset.Id,out var role)){
                if(liveMakerGallery?.ContainsKey(asset.Id)==true && role.Category is "背景" or "立绘" or "界面" or "多用途图像"){
                    asset.BrowseCategory="多用途图像";
                    asset.CategoryEvidence+=" · "+role.Evidence;
                    continue;
                }
                if(profile==null && !StaticScenarioFiles.Supports(engine) && role.Category=="场景图像" && asset.BrowseCategory is "背景" or "CG" or "立绘" or "界面" or "蒙版"){
                    asset.CategoryEvidence=asset.CategoryEvidence.Length==0?role.Evidence:asset.CategoryEvidence+" · "+role.Evidence;
                    continue;
                }
                if(asset.BrowseCategory!=role.Category)asset.BrowseGroup="";
                asset.BrowseCategory=role.Category;
                asset.CategoryEvidence=role.Evidence;
            }
        }
        if (profile == StaticScenarioFiles.Yuris) YurisAssetOverlay.Apply(project, scopedInventory!, token);
        ILookup<string, AssetRecord>? cgSources = null;
        foreach (var asset in project.Assets)
        {
            token.ThrowIfCancellationRequested();
            if (DiscImages.IsAudioTrack(asset))
            {
                asset.BrowseCategory = "音乐";
                asset.BrowseGroup = "";
                asset.CategoryEvidence = "光盘 CD-DA 音轨 · PCM WAV";
            }
            else if (asset.MetaScriptDrops is { Count: > 0 } drops &&
                MetaScriptDrops.Category(drops[0].Extension) is { Length: > 0 } category)
            {
                asset.BrowseCategory = category;
                asset.BrowseGroup = MetaScriptDrops.Group;
                asset.CategoryEvidence = string.Join("\n", drops.Select(drop => drop.Describe()));
                if (asset.Meta is { } concurrentEvidence)
                    asset.CategoryEvidence += "\n" + concurrentEvidence.Describe();
            }
            else if (asset.Meta is { } meta && MetaAssets.IsCategory(meta.Category))
            {
                asset.BrowseCategory = meta.Category;
                asset.BrowseGroup = meta.Group;
                asset.CategoryEvidence = meta.Describe();
            }
            else if (asset.DynamicPortraits is { Count: > 0 } memberships)
            {
                asset.BrowseCategory = DynamicPortraitModels.Category;
                asset.BrowseGroup = memberships[0].Group;
                asset.CategoryEvidence = memberships[0].Evidence;
            }
            else if (UnityResourceRoles.Classify(asset) is { } role)
                (asset.BrowseCategory, asset.BrowseGroup, asset.CategoryEvidence) = role;

            if (asset.ContentVerified == false)
            {
                // Extension, archive role and external hints cannot attest the enclosed code/text.
                asset.BrowseCategory = asset.Category;
                asset.BrowseGroup = "";
                asset.CategoryEvidence = asset.State;
                continue;
            }
            if (asset.Error.StartsWith("audio-decode-failed", StringComparison.Ordinal))
            {
                asset.BrowseCategory = "待解码资源";
                asset.BrowseGroup = "";
                asset.CategoryEvidence = asset.Error;
                continue;
            }
            string? cgLabel = null;
            if (kirikiri && asset.Kind == "image" && asset.DynamicPortraits is not { Count: > 0 })
            {
                if (asset.Category is "动画纹理" or "静态预览" or "分层图像" ||
                    asset.SourceBinding?.Kind == "derived" && asset.Name.StartsWith("layers/", StringComparison.OrdinalIgnoreCase))
                {
                    asset.BrowseCategory = asset.Category is "动画纹理" or "静态预览" ? asset.Category : "分层图像";
                    asset.BrowseGroup = "";
                    asset.CategoryEvidence = "图层或动画预览，未确认为完整事件 CG";
                    continue;
                }
                if (asset.SourceBinding?.Kind == "derived" && asset.Name.StartsWith("composed/", StringComparison.OrdinalIgnoreCase))
                {
                    cgSources ??= project.Assets.Where(a => a.SourceBinding?.Kind == "member")
                        .ToLookup(a => a.Id, StringComparer.Ordinal);
                    cgLabel = ProjectCgImageProof.VerifiedLabel(project, asset, cgSources);
                    // The archive can independently establish a browse role (background,
                    // portrait, event CG...). Only a verified canvas supplies a missing role.
                    if (cgLabel != null && (asset.CgImageProof!.Resumed ||
                        CoScriptVoiceStage.LayerFor(asset.SourceBinding.Source) == "patch"))
                    {
                        asset.BrowseCategory = "CG";
                        asset.BrowseGroup = "";
                    }
                    cgLabel ??= "按来源包归类 · 外部或旧版合成图缺少可核对的逐图回执";
                    asset.CategoryEvidence = cgLabel;
                }
            }
            string builtInCategory = asset.BrowseCategory;
            if (OrganizeRules.IsProtectedCategory(builtInCategory) || asset.DynamicPortraits is { Count: > 0 }) continue;
            if (asset.ExternalClassification is { } external && CanApplyExternalClassification(project, asset) &&
                OrganizeRules.TryExternalClassification(external, out string? categoryOverride, out string? groupOverride))
            {
                if (categoryOverride != null) asset.BrowseCategory = categoryOverride;
                if (groupOverride != null || !string.Equals(asset.BrowseCategory, builtInCategory, StringComparison.OrdinalIgnoreCase))
                    asset.BrowseGroup = groupOverride ?? "";
                asset.CategoryEvidence = string.IsNullOrEmpty(external.Evidence) ? "[外部共解]" : $"[外部共解] {external.Evidence}";
            }
            if (rules.HasClassificationRules)
            {
                string engine = asset.ArchiveIndex.HasValue && vffPackages.Contains(asset.Package.Replace('\\', '/'))
                    ? "LiveMaker" : asset.EntranceEngine ?? project.Document.Engine;
                rules.Apply(asset, engine, builtInCategory);
            }
            if (cgLabel != null) asset.CategoryEvidence = cgLabel;
        }
        return review;
    }

    private static bool CanApplyExternalClassification(ProjectSession project, AssetRecord asset)
    {
        if (asset.Error.Length > 0 || asset.RawPath.Length == 0 || !File.Exists(asset.RawPath)) return false;
        try { ProjectOrganizer.CheckPath(project.Root, asset.RawPath); return true; }
        catch (Exception error) when (error is ArgumentException or IOException or InvalidDataException or UnauthorizedAccessException) { return false; }
    }

    private static string ApplyArchiveDirectory(AssetRecord asset,string category,string engine,IReadOnlySet<string> readablePackages)
    {
        if(asset.CategoryEvidence.StartsWith(ArchiveDirectoryEvidence,StringComparison.Ordinal))
            asset.CategoryEvidence="";
        if(asset.CategoryEvidence.Length>0 || asset.Error.Length>0 || asset.IsLooseScenario ||
           asset.Kind is not ("image" or "audio" or "script") ||
           (!asset.ArchiveIndex.HasValue && !readablePackages.Contains(asset.Package)))
            return category;

        string path=(asset.OriginalName ?? asset.Name).Replace('\\','/');
        string[] parts=path.Split('/');
        if(parts.Length<2 || path.Contains(':') || parts.Any(part=>part is "" or "." or ".."))return category;

        bool kirikiri=engine is "Kirikiri / XP3" or "kirikiri";
        bool rpgMaker=engine is "RPG Maker / RGSS" or "rgss";
        bool liveMaker=engine is "LiveMaker" or "livemaker";
        if(liveMaker && asset.Kind=="audio" && !asset.CanPreview)return category;
        string? inferred=null, matched=null;
        bool genericPictures=false, standardized=false;
        for(int index=0;index<parts.Length-1;index++)
        {
            string rawDirectory=parts[index].ToLowerInvariant();
            string directory=NormalizeDirectory(rawDirectory);
            string? role=(asset.Kind,directory) switch
            {
                ("image",_)=>ImageDirectoryRole(directory),
                ("audio","bgm" or "music")=>"音乐",
                ("audio","se" or "sfx" or "soundeffects" or "sys_se" or "sysse" or "system_se")=>"音效",
                ("audio","voice" or "voices" or "vo" or "koe")=>"语音",
                ("script","scenario" or "scenarios") when !IsConfiguration(Path.GetExtension(path).ToLowerInvariant())=>"剧情脚本",
                _=>null,
            };
            if (kirikiri)
                role=(asset.Kind,directory) switch
                {
                    ("image","rule")=>"蒙版",
                    ("audio","sound")=>"音效",
                    _=>role,
                };
            if(rpgMaker && asset.Kind=="image" && index>0 && parts[index-1].Equals("Graphics",StringComparison.OrdinalIgnoreCase))
            {
                genericPictures|=directory=="pictures";
                role=directory switch
                {
                    "battlebacks" or "battlebacks1" or "battlebacks2"=>"背景",
                    "titles" or "titles1" or "titles2" or "system"=>"界面",
                    _=>role,
                };
            }
            if(liveMaker)
            {
                role=(asset.Kind,directory) switch
                {
                    ("image","背景")=>"背景",
                    ("image","キャラ立ち絵" or "立ち絵")=>"立绘",
                    ("image","メッセージボックス" or "メッセージダイアログ" or "システムメニュー" or "選択メニュー")=>"界面",
                    ("audio","効果音")=>"音效",
                    ("audio","システム") when index>0 && parts[index-1]=="サウンド"=>"音效",
                    ("audio","音声" or "ボイス")=>"语音",
                    _=>role,
                };
            }
            if(role==null)continue;
            if(inferred!=null && inferred!=role)return category;
            inferred=role;matched=parts[index];
            standardized |= rawDirectory != directory || directory is "sys_img" or "sysimg" or "system_img" or "sys_se" or "sysse" or "system_se";
        }

        string memberDirectory=path[..path.LastIndexOf('/')];
        if(inferred==null)
        {
            if(genericPictures && category=="其他图像")
                asset.CategoryEvidence=ArchiveDirectoryEvidence+memberDirectory+" · RPG Maker 通用图片";
            return category;
        }
        bool defaultCategory=category is "其他图像" or "其他音频" or "其他资源" or "其他" ||
            asset.Kind=="script" && category is ("脚本与配置" or "脚本与文案");
        bool existingDirectoryRule=engine is "Kirikiri / XP3" or "YU-RIS / YPF" or "kirikiri" or "yuris";
        bool normalizedNameGuess=standardized && category==asset.Category && category==AssetKinds.Classify(asset.Name,asset.Package).Category;
        if(!defaultCategory && (category!=inferred || existingDirectoryRule && !standardized) &&
           !normalizedNameGuess && !IsGenericNameGuess(asset,category,engine))return category;

        asset.CategoryEvidence=ArchiveDirectoryEvidence+memberDirectory+" · 目录段 "+matched;
        return inferred;
    }

    internal static string? ArchiveImageDirectoryEvidence(string member, string category)
    {
        int separator = member.LastIndexOf('/');
        if (separator < 1) return null;
        string directory = member[..separator];
        string? matched = null;
        foreach (string part in directory.Split('/'))
        {
            if (ImageDirectoryRole(NormalizeDirectory(part.ToLowerInvariant())) is not { } role) continue;
            if (role != category) return null;
            matched = part;
        }
        return matched == null ? null : ArchiveDirectoryEvidence + directory + " · 目录段 " + matched;
    }

    private static string NormalizeDirectory(string directory) => DirectorySortPrefix.Replace(directory, "", 1);

    private static string? ImageDirectoryRole(string directory) => directory switch
    {
        "bg" or "bgimage" or "background" or "backgrounds" => "背景",
        "fg" or "fgimage" or "chr" or "character" or "characters" or "stand" or "st" or "stimage" => "立绘",
        "ev" or "evimage" or "cg" or "eventcg" => "CG",
        "ui" or "gui" or "interface" or "sys_img" or "sysimg" or "system_img" => "界面",
        "mask" or "masks" => "蒙版",
        _ => null,
    };

    private static bool IsGenericNameGuess(AssetRecord asset,string category,string engine) =>
        engine is ("Ren'Py" or "renpy" or "RPG Maker / RGSS" or "rgss" or "NScripter / ONScripter" or "nscripter"
            or "独立格式读取器" or "catalog-archives" or "LiveMaker" or "livemaker") &&
        category==asset.Category && category==AssetKinds.Classify(asset.Name,asset.Package).Category;

    private static bool IsConfiguration(string extension) => extension is ".kcs" or ".fes" or ".xml" or ".ini" or ".csv" or ".ani";
}
