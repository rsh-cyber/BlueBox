using System.Buffers;
using System.Buffers.Binary;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using BlueBox.Core.Workflows;

namespace BlueBox.Core;

public sealed class ExtractionService
{
    private const long MaxBrunsBytes = 512L * 1024 * 1024;
    private const uint BrunsUm3Signature = 0xAC9898B0, BrunsEencSignature = 0x434E4545, BrunsEenzSignature = 0x5A4E4545;
    private static readonly byte[] BrunsUm3Mask = Enumerable.Repeat((byte)0xff, 0x800).ToArray();

    public ProjectSession Extract(GameCandidate game, string outputRoot, IProgress<WorkProgress>? progress = null,
        CancellationToken token = default, bool enableSemantic = true) =>
        Extract(game, outputRoot, progress, token, enableSemantic, null);

    internal ProjectSession ExtractWorkflow(GameCandidate game, string outputRoot, IProgress<WorkProgress>? progress,
        CancellationToken token, bool enableSemantic, WorkflowCheckpoint state) =>
        Extract(game, outputRoot, progress, token, enableSemantic, null, workflow: state);

    private ProjectSession Extract(GameCandidate game, string outputRoot, IProgress<WorkProgress>? progress,
        CancellationToken token, bool enableSemantic, ExtractionProgress? sharedProgress, MountedDiscInput? mount = null,
        WorkflowCheckpoint? workflow = null)
    {
        if (!game.CanStart) throw new NotSupportedException("当前版本暂不支持提取该引擎，可打开已有导出结果。");
        void Fingerprint(ProjectDocument project, string path, CancellationToken cancellation)
        {
            cancellation.ThrowIfCancellationRequested();
            if (workflow?.VerifiedSources.Get(path) is not { } hash)
            {
                ExtractionService.Fingerprint(project, path, cancellation);
                return;
            }
            if (project.SourceFingerprints.TryGetValue(path, out var old) && old != hash)
                throw new IOException("输入文件已变化，不能继续旧项目：" + Path.GetFileName(path));
            project.SourceFingerprints[path] = hash;
        }
        string sourceRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(game.Root));
        outputRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(outputRoot));
        if (outputRoot.Equals(sourceRoot, StringComparison.OrdinalIgnoreCase) ||
            SafeFiles.Within(outputRoot, sourceRoot) || SafeFiles.Within(sourceRoot, outputRoot))
            throw new IOException("输出位置须与游戏原目录分开，请选择互不包含的目录。");
        using var protectedWrites = SafeFiles.ProtectProjectWrites(outputRoot);
        using var mutation = ProjectMutationGate.Enter(outputRoot, token);
        var projectFile = SafeFiles.CheckWritePath(Path.Combine(outputRoot, "bluebox.project.json"));
        if (Directory.Exists(outputRoot) && !File.Exists(projectFile) && Directory.EnumerateFileSystemEntries(outputRoot).Any())
            throw new IOException("输出位置已有非项目内容，请新建空文件夹。");
        string assetsFile = SafeFiles.CheckWritePath(Path.Combine(outputRoot, "assets.jsonl"));
        string textFolder = SafeFiles.CheckWritePath(Path.Combine(outputRoot, "文本"));
        string diagnostics = SafeFiles.CheckWritePath(Path.Combine(outputRoot, "诊断"));
        SafeFiles.CheckWritePath(Path.Combine(textFolder, "台词与原语音.jsonl"));
        Directory.CreateDirectory(outputRoot);
        bool existingProject = File.Exists(projectFile);
        var session = existingProject ? ProjectRepository.Open(outputRoot, token) : new ProjectSession {
            Root = outputRoot, Document = new() { Title = game.Title, Engine = game.Engine, SourceRoot = sourceRoot } };
        ProjectMutationGate.VerifyCurrent(session);
        byte[] GuideBytes()
        {
            const string heading = "蓝匣项目输出\r\n打开“整理结果”可按用途直接浏览文件。也可在蓝匣资源库打开本项目，点击“打开分类文件夹”或“整理到分类文件夹”。\r\n资源：按来源保存的原文件或已还原媒体。\r\n文本：全部字符串、台词与原语音。\r\n诊断：未解析调用。\r\n\r\n";
            string notes = string.Join("\r\n", (mount == null ? session.Document.Notes : session.Document.Notes.Select(mount.Clean)).Distinct());
            return [.. Encoding.UTF8.GetPreamble(), .. Encoding.UTF8.GetBytes(heading + notes)];
        }
        var originalGuide = existingProject ? GuideBytes() : null;
        if (session.Document.Imported) throw new IOException("导入结果为只读，请使用新目录进行原生提取。");
        if (CoExtractionProject.HasInstalledCoExtraction(session.Document))
            throw new IOException("项目含外部入库或补丁。可继续使用补全，或选择新目录进行原生提取。");
        mount?.Bind(session.Document, sourceRoot, existingProject);
        if (!Path.IsPathFullyQualified(session.Document.SourceRoot) ||
            !Path.TrimEndingDirectorySeparator(Path.GetFullPath(session.Document.SourceRoot)).Equals(sourceRoot, StringComparison.OrdinalIgnoreCase))
            throw new IOException("此项目属于另一个输入目录，请新建项目。");
        if (session.Document.SelectedDiscImage is { } previousImage && !ScanInventory.Same(previousImage, game.SelectedDiscImage ?? ""))
            throw new IOException("此项目属于另一个光盘镜像，请新建项目。");
        session.Document.SelectedDiscImage = game.SelectedDiscImage;
        var opticalDiscs = game.OpticalDiscs.Concat(game.AdditionalEntrances.SelectMany(entry => entry.OpticalDiscs)).ToList();
        session.Document.OpticalDiscs = opticalDiscs.Count > 0 ? opticalDiscs : null;
        if (game.EngineId == SiglusGame.Id && session.Document.Engine != SiglusGame.Engine)
            throw new IOException("已有工程记录了不同引擎的导出索引。请新建项目提取 Siglus 资源。");
        var fingerprints = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (path, fingerprint) in session.Document.SourceFingerprints)
        {
            if (fingerprints.TryGetValue(path, out string? previous) && previous != fingerprint)
                throw new InvalidDataException("来源指纹记录冲突，不能继续旧项目：" + Path.GetFileName(path));
            fingerprints[path] = fingerprint;
        }
        session.Document.SourceFingerprints = fingerprints;
        foreach (var asset in session.Assets)
        {
            token.ThrowIfCancellationRequested();
            SafeFiles.CheckWritePath(asset.RawPath);
            if (asset.PreviewPath.Length > 0 && asset.PreviewPath != asset.RawPath)
                SafeFiles.CheckWritePath(asset.PreviewPath);
            if (!string.IsNullOrEmpty(asset.VideoMp4))
                SafeFiles.CheckWritePath(SafeFiles.Child(outputRoot, asset.VideoMp4));
        }
        string? staticProfile = StaticScenarioFiles.Profile(game);
        var archiveCompanions = new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase);
        if (session.Document.ArchiveCompanions is { } previousCompanions)
        {
            archiveCompanions = new(previousCompanions, StringComparer.OrdinalIgnoreCase);
            session.Document.ArchiveCompanions = archiveCompanions;
            foreach (string path in archiveCompanions.Values.SelectMany(paths => paths).Distinct(StringComparer.OrdinalIgnoreCase))
            {
                ProjectOrganizer.CheckPath(game.Root, path);
                if (!File.Exists(path)) throw new IOException("封包索引缺失，不能继续旧项目：" + Path.GetFileName(path));
                Fingerprint(session.Document, path, token);
            }
        }
        var checkedArchiveCompanions = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var checkedSources = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (game.EngineId == "kirikiri")
        {
            foreach (string pack in game.Packages)
            {
                if (!SafeFiles.Within(pack, game.Root)) throw new InvalidDataException("封包路径越出所选目录。");
                if (checkedSources.Add(pack)) Fingerprint(session.Document, pack, token);
            }
            // Recovery can reuse a streamed XP3 asset only after its source identity is durable.
            if (checkedSources.Count > 0) DataJson.Save(projectFile, session.Document);
        }
        Directory.CreateDirectory(textFolder);
        Directory.CreateDirectory(diagnostics);
        DataJson.Save(Path.Combine(diagnostics,"读取器试读记录.json"),game.ReaderTrials);
        var memberPaths = new ArchiveMemberPaths(session, existingProject);
        var indexed = session.Assets.ToDictionary(a => a.Id, StringComparer.OrdinalIgnoreCase);
        string stagedIndex=assetsFile+"."+Guid.NewGuid().ToString("N")+".part";
        try{
            using(var file=new FileStream(stagedIndex,FileMode.CreateNew,FileAccess.Write,FileShare.None))
            using(var snapshot=new StreamWriter(file,new UTF8Encoding(false))){
                foreach(var existing in session.Assets){
                    token.ThrowIfCancellationRequested();
                    snapshot.WriteLine(JsonSerializer.Serialize(existing,DataJson.LineOptions));
                }
            }
            token.ThrowIfCancellationRequested();
            SafeFiles.CheckWritePath(assetsFile);
            File.Move(stagedIndex,assetsFile,true);
        }finally{if(File.Exists(stagedIndex))File.Delete(stagedIndex);}
        using var writer = new StreamWriter(assetsFile, true, new UTF8Encoding(false));
        bool hadAssetsBeforeRun = session.Assets.Count > 0;
        if (!hadAssetsBeforeRun) session.Document.ExtractionSource = ExtractionSource.DiagnosticAttempt();
        session.Document.AppVersion = new ProjectDocument().AppVersion;
        session.Document.DetachedVideoSignatures=game.DetachedVideoSignatures;
        if (game.EngineId == SiglusGame.Id)
            session.Document.SiglusLooseVoiceSources = SiglusGame.LooseVoiceSources(game);
        session.Document.Status = "处理中";
        if (game.CanExtract && (session.Document.Engine == "未知引擎" || game.EngineId=="kinetic" && session.Document.Engine.StartsWith("RealLive / NWK",StringComparison.Ordinal))) session.Document.Engine = game.Engine;
        DataJson.Save(projectFile, session.Document);
        workflow?.Attach(session);
        var coverageGame = game;
        var selectedPackages = workflow?.SelectedPackages;
        var previousCoverage = session.Document.PackageCoverage;
        if (selectedPackages != null)
        {
            bool Selected(string path) => selectedPackages.Contains(Path.GetRelativePath(game.Root, path));
            game = new GameCandidate
            {
                Root = game.Root, Engine = game.Engine, EngineId = game.EngineId, Title = game.Title,
                CanExtract = game.CanExtract, EntryKind = game.EntryKind, PackageOrigins = game.PackageOrigins,
                Packages = game.Packages.Where(Selected).ToList(), PackageReaders = game.PackageReaders,
                IndependentSources = game.IndependentSources.Where(kv => Selected(kv.Key))
                    .ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.OrdinalIgnoreCase),
                PackageCoverage = game.PackageCoverage.Where(row => selectedPackages.Contains(row.Source)).ToList(),
                AuxiliarySources = game.AuxiliarySources, LocalEngineFallbackAllowed = false,
                LocalEnginePortableRoot = game.LocalEnginePortableRoot
            };
        }
        var extractionProgress = sharedProgress ?? (progress == null ? null : new ExtractionProgress(game, progress));
        using var expandedDisc = new DiscProjectExtraction();
        var verifiedThisRun=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (selectedPackages != null)
            foreach (var asset in session.Assets)
                if (!selectedPackages.Contains(asset.Package)) verifiedThisRun.Add(asset.Id);
        var localExtractions = new List<LocalEngineFallback.Extraction>();
        var archiveRejections = new Dictionary<string, List<PackageEntryRejection>>(StringComparer.OrdinalIgnoreCase);
        var rejectionReasons = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var archiveErrors = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var mediaAudit = game.EngineId=="kirikiri" ? new Xp3Archive.MediaAudit() : null;
        var xp3Protection = game.EngineId=="kirikiri"
            ? new Dictionary<string,Xp3ProtectionCoverage>(StringComparer.OrdinalIgnoreCase) : null;
        bool assetIndexChanged = false;
        bool revisedPayload = false;
        bool contributionRecorded = false;
        void RecordContribution()
        {
            if (contributionRecorded) return;
            var previous = session.Document.ExtractionSource;
            var source = ExtractionSource.Native(previous, hadAssetsBeforeRun);
            session.Document.ExtractionSource = source;
            if (!ReferenceEquals(previous, source)) DataJson.Save(projectFile, session.Document);
            contributionRecorded = true;
        }
        void Commit(AssetRecord asset,string? expectedReader=null,string? archiveReader=null)
        {
            string? expectedAudio=expectedReader!=null && GameAudioAssets.Owner(expectedReader)!=null?expectedReader:null;
            string ext=Path.GetExtension(asset.Name).ToLowerInvariant();
            bool zip=archiveReader is "ZIP" or "AIR" or VnMakerFiles.ZipTag;
            bool includeWebp=archiveReader!=PsbResources.Tag && (game.EngineId!="kirikiri" || expectedReader==WebpImages.Tag || zip);
            bool nativeScript = staticProfile != null && (asset.IsLooseScenario ||
                StaticScenarioFiles.IsCatalogProfile(staticProfile) && archiveReader != null &&
                StaticScenarioFiles.IsArchive(staticProfile, archiveReader) && StaticScenarioFiles.IsScript(staticProfile, asset.Name));
            bool deferredIpt = staticProfile == StaticScenarioFiles.Artemis && archiveReader == "PFS" && ext == ".ipt";
            bool framed = staticProfile != null && archiveReader != null && StaticScenarioFiles.IsArchive(staticProfile, archiveReader) &&
                CatalogScenarioFrames.Restore(session, asset, staticProfile, token);
            if(framed && asset.Error.Length>0)session.Document.Notes.Add(asset.Id+"："+asset.Error);
            bool probeOther=asset.DecodedSize is >0 and <=64*1024*1024;
            bool probeWebp=includeWebp && (ext==".webp" || asset.DecodedSize is >0 and <=KirikiriMedia.MaxWebpBytes);
            bool webp=false;
            string? pictureIssue=null;
            if(!nativeScript && !deferredIpt && !framed && expectedAudio==null && (probeOther || probeWebp) &&
                (asset.PreviewPath.Length==0 || asset.PreviewPath==asset.RawPath || expectedReader!=null ||
                 probeWebp && asset.MediaExtension==".webp")){
                string? picture=null,script=null;
                try{
                    using var sourceStream=File.OpenRead(asset.RawPath);
                    Span<byte> prefix=stackalloc byte[(int)Math.Min(WrappedPictures.ProbeLength(ext),sourceStream.Length)];sourceStream.ReadExactly(prefix);
                    webp=probeWebp && WebpImages.IsCandidate(prefix,ext);
                    if(webp)picture=WebpImages.Tag;
                    else if(probeOther){
                        picture=WrappedPictures.Candidate(prefix,ext,sourceStream.Length,archiveReader);
                        script=ScriptPayloads.Candidate(prefix,asset.OriginalName??asset.Name,sourceStream.Length);
                    }
                    if(script=="ISD" && picture=="IBM/ICE")
                    {
                        bool bitmap=expectedReader=="IBM/ICE" || expectedReader!="ISD" &&
                            LegacyCompression.TpwBitmap(LegacyCompression.Tpw(File.ReadAllBytes(asset.RawPath),token));
                        if(bitmap)script=null;
                        else picture=null;
                    }
                    if(script!=null)ScriptPayloads.Publish(asset,outputRoot,script,token);
                    else if(picture!=null)WrappedPictures.Publish(asset,outputRoot,picture,expectedReader==picture,token,game.Root,archiveReader);
                }catch(Exception ex) when(ex is InvalidDataException or IOException or OverflowException or System.Text.DecoderFallbackException){
                    if(script!=null || expectedReader!=null && ScriptPayloads.Owner(expectedReader)!=null){asset.Error=ex.Message;asset.PreviewPath="";asset.State="原始脚本已保留，解码待核";session.Document.Notes.Add(asset.Id+"："+ex.Message);}
                    else if(picture!=null || expectedReader!=null && WrappedPictures.Owner(expectedReader)!=null)pictureIssue=ex.Message;
                }
            }
            if(webp && pictureIssue!=null){
                asset.Kind="other";asset.Category="待解码资源";asset.Error=pictureIssue;
                asset.PreviewPath="";asset.PreviewByteLength=0;asset.PreviewSha256="";asset.MediaExtension="";
                asset.MediaInspected=true;asset.State="WebP 原件已保留，载荷待核";
                session.Document.Notes.Add(asset.Id+"："+pictureIssue);
            }
            if(!webp && ext is (".tga" or ".aif" or ".aiff")){
                try{
                    if(ext==".tga")TargaImage.Convert(asset,outputRoot,token);
                    else AiffAudio.Convert(asset,outputRoot,token);
                }catch(Exception e) when(e is InvalidDataException or IOException or OverflowException){
                    asset.Error=e.Message;asset.State="已保留原件，转换待核";
                    session.Document.Notes.Add(asset.Id+"："+e.Message);
                }
            }
            if(!nativeScript && !deferredIpt && !framed && !webp && asset.PayloadReader==null && (expectedAudio!=null || pictureIssue!=null || asset.Kind!="image" && asset.Kind!="video" || ext is ".ogv" or ".dat")){
                try{GameAudioAssets.Publish(asset,outputRoot,game.Root,expectedAudio,token,archiveReader);}
                catch(Exception e) when(e is IOException or InvalidDataException or OverflowException){
                    asset.Error=pictureIssue==null?e.Message:pictureIssue+"；"+e.Message;
                    asset.PreviewPath="";asset.State=pictureIssue==null?"原始音频已保留，转换待核":"原件已保留，载荷待核";
                    session.Document.Notes.Add(asset.Id+"："+asset.Error);
                }
            }
            if(pictureIssue!=null && asset.PayloadReader==null && asset.Error.Length==0){
                asset.Error=pictureIssue;asset.PreviewPath="";asset.State="原始图像已保留，像素待核";
                session.Document.Notes.Add(asset.Id+"："+pictureIssue);
            }
            if(!webp && Hg3Conversion.Matches(asset))Hg3Conversion.Convert(session,asset,token);
            Append(asset);
        }

        void Append(AssetRecord asset)
        {
            if (mount != null)
            {
                asset.Error = mount.Clean(asset.Error);
                asset.Dependency = mount.Clean(asset.Dependency);
                asset.VideoIssue = mount.Clean(asset.VideoIssue);
            }
            writer.WriteLine(JsonSerializer.Serialize(asset, DataJson.LineOptions)); writer.Flush();
            indexed.Add(asset.Id, asset); session.Assets.Add(asset);verifiedThisRun.Add(asset.Id);
            RecordContribution();
        }
        void CheckExisting(AssetRecord a)
        {
            SafeFiles.CheckWritePath(a.RawPath);
            if (!File.Exists(a.RawPath) || new FileInfo(a.RawPath).Length != a.DecodedSize || SafeFiles.HashFile(a.RawPath) != a.Sha256)
                throw new IOException("已导出文件发生变化，请保留修改并新建项目：" + a.Name);
            verifiedThisRun.Add(a.Id);
        }
        void Tick(string message) => extractionProgress?.Advance(message);
        try
        {
            expandedDisc.Run(game, session, progress, token, enableSemantic, checkedSources,
                (entry, folder, source) => Extract(entry, folder, progress, token, enableSemantic, extractionProgress, source),
                asset =>
                {
                    if (indexed.TryGetValue(asset.Id, out var existing))
                    {
                        CheckExisting(existing);
                        if (existing.Sha256 != asset.Sha256 || !ScanInventory.Same(existing.RawPath, asset.RawPath))
                            throw new IOException("盘内资源与当前项目的已导出记录不符：" + asset.Name);
                    }
                    else Append(asset);
                });
            bool specialEngine = game.Engine.StartsWith("Softpal", StringComparison.Ordinal) || game.Engine.StartsWith("Bruns", StringComparison.Ordinal);
            if (game.CanExtract && game.Engine.StartsWith("Softpal", StringComparison.Ordinal))
            {
                foreach (var path in game.Packages.OrderBy(p => Path.GetFileName(p).Equals("data.pac", StringComparison.OrdinalIgnoreCase) ? 0 : 1).ThenBy(p => p))
                {
                    token.ThrowIfCancellationRequested();
                    var package = Path.GetRelativePath(game.Root,path);
                    var leaf = Path.GetFileName(path);
                    // Older projects stored PAC provenance by leaf. Reuse it only for an unambiguous old source.
                    if (package!=leaf && session.Document.SourceFingerprints.ContainsKey(path) &&
                        game.Packages.Count(p=>Path.GetFileName(p).Equals(leaf,StringComparison.OrdinalIgnoreCase))==1 &&
                        session.Assets.Any(a=>a.Package.Equals(leaf,StringComparison.OrdinalIgnoreCase))) package=leaf;
                    extractionProgress?.CheckSource(package);
                    Fingerprint(session.Document, path, token);
                    SoftpalPac archive;
                    try { archive = new SoftpalPac(path); }
                    catch (Exception error) when (error is InvalidDataException or EndOfStreamException or OverflowException)
                    {
                        if (!LocalEngineFallback.CanRecover(game, path, token)) throw;
                        session.Document.Notes.Add(package + "：官方读取失败，继续核对本机规则。" + error.Message);
                        continue;
                    }
                    if (archive.HasKnownFooter)
                    {
                        var valid = archive.VerifyChecksum(token);
                        session.Document.PackageChecksums[path] = valid;
                        if (!valid){
                            if(game.IndependentSources.Count==0 && game.AdditionalEntrances.Count==0 && game.Packages.Count==1 &&
                               game.LooseVideos.Count==0 && !LocalEngineFallback.CanRecover(game, path, token))
                                throw new InvalidDataException(package+" 尾部校验不符，提取已停止。");
                            session.Document.Notes.Add(package+" 尾部校验不符，继续处理其他来源。");continue;
                        }
                    }
                    else session.Document.Notes.Add(package + "：索引边界通过，尾部不属于已验证配置。");
                    foreach (var entry in archive.Entries)
                    {
                        token.ThrowIfCancellationRequested();
                        var id = package.Replace('\\','/') + "/" + entry.Name;
                        if (indexed.TryGetValue(id, out var old)) CheckExisting(old);
                        else
                        {
                            var target = SafeFiles.Child(Path.Combine(outputRoot, "资源", package), entry.Name);
                            var sha = SafeFiles.CopyRange(path, entry.Offset, entry.Size, target, token);
                            var kind = AssetKinds.Classify(entry.Name, package);
                            var asset = new AssetRecord { Id = id, Name = entry.Name, Package = package, RawPath = target,
                                Offset = entry.Offset, StoredSize = entry.Size, DecodedSize = entry.Size,
                                Sha256 = sha, Kind = kind.Kind, Category = kind.Category };
                            SetPreviewState(asset); Commit(asset);
                        }
                        Tick(package + " · " + entry.Name);
                    }
                    DataJson.Save(projectFile, session.Document);
                }
                session.Document.Notes.Add("PGD 原文件已保留；PNG 在项目图像转换阶段生成，PGD3 按来源解析基底依赖。");
                foreach (var path in game.ProtectedFiles)
                {
                    token.ThrowIfCancellationRequested();
                    var target = SafeFiles.Child(Path.Combine(outputRoot, "汉化层_未解码"), Path.GetRelativePath(game.Root, path));
                    SafeFiles.CopyRange(path, 0, new FileInfo(path).Length, target, token);
                    if (File.Exists(path + ".sign")) SafeFiles.CopyRange(path + ".sign", 0, new FileInfo(path + ".sign").Length, target + ".sign", token);
                }
                if (game.ProtectedFiles.Count > 0)
                    session.Document.Notes.Add("发现 " + game.ProtectedFiles.Count + " 个 PSWJ 汉化包：已保留，尚未解码既有中文译文。");
                try
                {
                    var result = new SoftpalText().Extract(session, progress, token);
                    session.Document.StringCount = result.Strings;
                    session.Document.DialogueCount = session.Lines.Count;
                    session.Document.VoiceLinks = session.Lines.Count(l => l.VoicePaths.Count > 0);
                    session.Document.UnresolvedCalls = result.Unresolved;
                    if (result.Unresolved > 0) session.Document.Notes.Add(result.Unresolved + " 处动态文本/选项调用待解析。");
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception e) when (e is IOException or InvalidDataException or ArgumentException or OverflowException)
                { session.Document.Notes.Add("原始脚本已保留，文案解析未完成：" + e.Message); }
            }
            else if (game.CanExtract && game.Engine.StartsWith("Bruns", StringComparison.Ordinal))
            {
                var inputs = new[] { "effect", "font", "image", "music", "parts", "scene", "voice" }
                    .Select(g => Path.Combine(game.Root, g)).Where(Directory.Exists)
                    .SelectMany(p => SafeFiles.EnumerateFiles(p))
                    .Where(p => (File.GetAttributes(p) & FileAttributes.ReparsePoint) == 0).ToList();
                if (inputs.Count == 0)
                {
                    inputs = game.Packages.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
                    session.Document.Notes.Add("当前选择的是资源子目录，本项目仅覆盖此目录中已识别的资源。");
                }
                inputs=inputs.Concat(game.Packages.Where(path=>SafeFiles.Within(path,game.Root))).Where(path=>!game.IndependentSources.ContainsKey(path))
                    .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
                if (inputs.Count == 0) throw new InvalidDataException("此入口没有可提取资源，请选择完整游戏目录。");
                foreach (var path in inputs)
                {
                    token.ThrowIfCancellationRequested();
                    var relative = Path.GetRelativePath(game.Root, path);
                    var id = relative.Replace('\\', '/');
                    if (indexed.TryGetValue(id, out var old)) CheckExisting(old);
                    else
                    {
                        using var source = File.OpenRead(path);
                        long storedSize = source.Length;
                        if (storedSize > MaxBrunsBytes) throw new InvalidDataException("资源超过本版处理上限。");
                        Fingerprint(session.Document, path, token);
                        uint signature = PeekBrunsSignature(source);
                        bool um3 = signature == BrunsUm3Signature;
                        var rel = um3 ? Path.ChangeExtension(relative, ".ogg") : relative;
                        var target = SafeFiles.Child(Path.Combine(outputRoot, "资源"), rel);
                        string sha, transform;
                        long decodedSize = storedSize;
                        if (signature is BrunsEencSignature or BrunsEenzSignature)
                        {
                            source.Position = 0;
                            var wrapped = new byte[(int)storedSize];
                            source.ReadExactly(wrapped);
                            (byte[] Data, string Transform) decoded;
                            try { decoded = DecodeBruns(wrapped, token); }
                            catch (InvalidDataException ex)
                            {
                                if (game.IndependentSources.Count == 0 && game.AdditionalEntrances.Count == 0 && inputs.Count <= 1 &&
                                    !LocalEngineFallback.CanRecover(game, path, token)) throw;
                                session.Document.Notes.Add(relative + "：" + ex.Message);
                                continue;
                            }
                            sha = SafeFiles.WriteNew(target, decoded.Data);
                            transform = decoded.Transform;
                            decodedSize = decoded.Data.Length;
                        }
                        else
                        {
                            sha = um3 ? SafeFiles.CopyRanges([new(path, 0, storedSize) { PrefixXorMask = BrunsUm3Mask }], target, token) :
                                SafeFiles.CopyRange(path, 0, storedSize, target, token);
                            transform = um3 ? "UM3" : "原文件";
                        }
                        var package = relative.Split(Path.DirectorySeparatorChar)[0];
                        var kind = AssetKinds.Classify(Path.GetFileName(rel), package);
                        var asset = new AssetRecord { Id = id, Name = Path.GetFileName(rel), Package = package, RawPath = target,
                            StoredSize = storedSize, DecodedSize = decodedSize, Sha256 = sha,
                            Kind = kind.Kind, Category = kind.Category, State = transform + " 已导出" };
                        SetPreviewState(asset); Commit(asset);
                    }
                    Tick(relative);
                }
                session.Document.Notes.Add("BSO 文件外层已还原；剧情语义与配音自动关联尚未实现。");
            }
            if (game.IndependentSources.Count>0 || game.LocalArchiveSources.Count > 0 || game.CanTrial ||
                specialEngine && game.LocalEngineFallbackAllowed ||
                game.EngineId is "valkyria" or "catalog-archives" or "livemaker" or "fvp" or "kinetic" or "reallive" or "advdx" or "reallive-voice" or "bgi" or "systemnnn" or "catsystem2" or "avg32" or "kirikiri" or "yuris" or "renpy" or "nscripter" or "rgss" or SiglusGame.Id or UnityGame.Id or LocalEngineFallback.EngineId)
            {
                var notes = new List<string>();
                notes.AddRange(game.Warnings);
                if(game.EngineId=="systemnnn"){
                    foreach(string pack in game.Packages.Where(p=>Path.GetExtension(p).ToLowerInvariant() is ".gpk" or ".vpk")){
                        string table=SystemNnn.IndexPath(pack);
                        if(!SafeFiles.Within(table,game.Root))throw new InvalidDataException("索引路径越出游戏目录。");
                        Fingerprint(session.Document,table,token);
                    }
                }
                if(game.EngineId=="kirikiri"){
                    var voiceNames=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    foreach(string pack in game.Packages){
                        token.ThrowIfCancellationRequested();
                        string source=Path.GetRelativePath(game.Root,pack).Replace('\\','/');
                        try{
                            foreach(string name in Xp3Archive.MappedNames(pack,game.PackageOrigins.GetValueOrDefault(pack),token))
                                if(AssetKinds.Classify(name).Kind=="audio")voiceNames.Add(source+"/"+name);
                        }catch(Exception ex) when(ex is InvalidDataException or EndOfStreamException or OverflowException){
                            notes.Add(source+"：语音目录未通过校验，继续检查其他入口。"+ex.Message);
                        }
                    }
                    session.Document.IndexedVoiceNames=voiceNames.Order(StringComparer.OrdinalIgnoreCase).ToList();
                    foreach(string file in game.LooseScenarios.Distinct(StringComparer.OrdinalIgnoreCase)){
                        token.ThrowIfCancellationRequested();
                        if(!SafeFiles.Within(file,game.Root))throw new InvalidDataException("场景文件越出所选游戏目录。");
                        string relative=Path.GetRelativePath(game.Root,file).Replace('\\','/');
                        Fingerprint(session.Document,file,token);
                        if(indexed.TryGetValue(relative,out var old)){CheckExisting(old);Tick(relative);continue;}
                        var target=SafeFiles.Child(Path.Combine(outputRoot,"散装剧本"),relative);
                        long size=new FileInfo(file).Length;
                        string sha=SafeFiles.CopyRange(file,0,size,target,token);
                        bool configuration=Path.GetExtension(relative).Equals(".tjs",StringComparison.OrdinalIgnoreCase);
                        Commit(new(){Id=relative,Name=relative,Package=relative.Contains('/')?relative[..relative.IndexOf('/')]:".",Kind="script",Category=configuration?"脚本与配置":"剧情脚本",
                            IsLooseScenario=!configuration,RawPath=target,StoredSize=size,DecodedSize=size,Sha256=sha});
                        Tick(relative);
                    }
                }
                if (staticProfile != null)
                {
                    foreach (string file in game.LooseScenarios.Distinct(StringComparer.OrdinalIgnoreCase))
                    {
                        token.ThrowIfCancellationRequested();
                        string relative = Path.GetRelativePath(game.Root, file).Replace('\\', '/');
                        if (indexed.TryGetValue(relative, out var previous))
                        {
                            ProjectOrganizer.CheckPath(game.Root, file);
                            Fingerprint(session.Document, file, token);
                            CheckExisting(previous);
                        }
                        else Commit(StaticScenarioFiles.CopyLooseScript(session, staticProfile, file, token));
                        Tick(relative);
                    }
                    session.Document.StaticScenarioLooseCollected = true;
                }
                var rejectedEntries = new List<object>();
                var decoders = new Dictionary<string,int>();
                void RecordFailure(string path,string name,string reason,bool archiveError=false,bool missingMember=false,
                    string? parent=null,string stage="entry-payload")
                {
                    if (missingMember) stage = "directory-member";
                    if (archiveError) stage = "archive-read";
                    string code = ArchiveDiagnostic.Classify(stage, reason);
                    if (mount != null) reason = mount.Clean(reason);
                    string package = Path.GetRelativePath(game.Root, path);
                    string summary = reason.Length > 300 ? reason[..300] + "…" : reason;
                    if (archiveError) archiveErrors.TryAdd(package,summary);
                    else
                    {
                        if (!archiveRejections.TryGetValue(package, out var members))
                        {
                            archiveRejections[package] = members = [];
                            rejectionReasons[package] = summary;
                        }
                        members.Add(new(name.Replace('\\','/'),missingMember,stage,code,parent?.Replace('\\','/')));
                    }
                    rejectedEntries.Add(new {
                        package,name,reason,stage=stage=="entry-payload" ? "payload" : stage,reasonCode=code,
                        nextCheck=Path.GetExtension(path).Equals(".nwk",StringComparison.OrdinalIgnoreCase)?"复核 NWK 槽号、来源范围及 NWA 分块":game.EngineId=="reallive-voice"?"复核轨道长度、Vorbis 页序及 CRC":
                            game.EngineId=="kirikiri"?"复核条目分段、变体参数及完整性校验":"核对该条目的边界、内部标识与实际解码结果"
                    });
                }
                void RecordRejection(string path,string name,string reason) => RecordFailure(path,name,reason);
                void RecordNested(string path,string name,string reason,string parent,string stage) =>
                    RecordFailure(path,name,reason,parent:parent,stage:stage);
                void RecordMissingMember(string path,string name,string reason) => RecordFailure(path,name,reason,missingMember:true);
                void RecordArchiveError(string path,string reason) => RecordFailure(path,Path.GetFileName(path),reason,archiveError:true);
                void RecordRetainedIssue(ResourceSlice slice, AssetRecord asset)
                {
                    string name = slice.OriginalName ?? slice.Name;
                    RecordRejection(slice.Source, name, slice.Issue);
                    if (game.EngineId == "avg32") notes.Add(name + "：" + slice.Issue);
                    asset.Kind = "other";
                    asset.Category = "待解码资源";
                    asset.State = slice.Issue;
                }
                IEnumerable<ResourceSlice> primary = !game.CanTrial && !specialEngine &&
                    game.EngineId != LocalEngineFallback.EngineId && (game.CanExtract || game.EngineId=="kirikiri")
                        ? NativeArchives.Read(game,notes,token,RecordRejection,(path,report)=>
                        {
                            if(xp3Protection!=null)xp3Protection[Path.GetRelativePath(game.Root,path)]=report;
                        },RecordArchiveError,RecordMissingMember,mediaAudit) : [];
                var fallback = LocalEngineFallback.Extract(game,
                    session.Assets.Where(asset => verifiedThisRun.Contains(asset.Id)), localExtractions, notes, token);
                var slices = PsbResources.Expand(IndependentResources.Read(game,token,RecordRejection,RecordArchiveError,RecordMissingMember).Concat(primary)
                    .Concat(fallback).Concat(TrialAfterFallback()),token,RecordRejection,RecordNested);
                IEnumerable<ResourceSlice> TrialAfterFallback()
                {
                    if ((game.CanTrial || game.EngineId == LocalEngineFallback.EngineId) && !localExtractions.Any(result => result.Count > 0))
                        foreach (var row in TrialExtractor.Read(game, notes, token)) yield return row;
                }
                foreach(var slice in slices){
                    token.ThrowIfCancellationRequested();
                    if(!SafeFiles.Within(slice.Source,game.Root))throw new InvalidDataException("资源路径越出所选游戏目录。");
                    string source=Path.GetRelativePath(game.Root,slice.Source);
                    var local = localExtractions.FirstOrDefault(result => string.Equals(result.Path, slice.Source, StringComparison.OrdinalIgnoreCase));
                    if(checkedSources.Add(slice.Source))
                    {
                        extractionProgress?.CheckSource(source);
                        Fingerprint(session.Document,slice.Source,token);
                        if (local != null) DataJson.Save(projectFile, session.Document);
                        if(CompanionArchives.Owner(slice.Decoder)!=null)
                        {
                            string indexFile=CompanionArchives.IndexName(slice.Source,slice.Decoder);
                            ProjectOrganizer.CheckPath(game.Root,indexFile);
                            Fingerprint(session.Document,indexFile,token);
                        }
                        else if(slice.RequiredSourcePaths==null && slice.Decoder is not ("EPK" or "DAT/MPF2"))
                        {
                            foreach(string companion in LegacyArchives.CompanionPaths(slice.Source,slice.Decoder,game.Root))
                            {
                                if(!File.Exists(companion) || !checkedSources.Add(companion))continue;
                                ProjectOrganizer.CheckPath(game.Root,companion);
                                Fingerprint(session.Document,companion,token);
                            }
                        }
                    }
                    if ((slice.RequiredSourcePaths != null || archiveCompanions.ContainsKey(slice.Source)) &&
                        checkedArchiveCompanions.Add(slice.Source))
                    {
                        string[]? required = slice.RequiredSourcePaths;
                        if (archiveCompanions.TryGetValue(slice.Source, out var recorded) &&
                            (required == null || !recorded.ToHashSet(StringComparer.OrdinalIgnoreCase).SetEquals(required)))
                            throw new IOException("封包索引来源已变化，不能继续旧项目：" + Path.GetFileName(slice.Source));
                        if (required != null)
                        {
                            foreach (string path in required)
                            {
                                ProjectOrganizer.CheckPath(game.Root, path);
                                if (checkedSources.Add(path)) Fingerprint(session.Document, path, token);
                            }
                            if (recorded == null)
                            {
                                archiveCompanions.Add(slice.Source, required);
                                session.Document.ArchiveCompanions = archiveCompanions;
                                DataJson.Save(projectFile, session.Document);
                            }
                        }
                    }
                    if (expandedDisc.SkipDirectExport(slice)) { extractionProgress?.Advance(source + " · " + slice.Name); continue; }
                    if(slice.Regions!=null)
                    {
                        foreach(var part in slice.Regions)
                        {
                            ProjectOrganizer.CheckPath(game.Root,part.Path);
                            if(checkedSources.Add(part.Path))Fingerprint(session.Document,part.Path,token);
                        }
                    }
                    string storedId=source.Replace('\\','/')+"/"+(slice.ArchiveIndex is int number ? $"{number:D6}-" : "")+slice.Name;
                    bool generatedModelPreview=slice.Decoder==PsbResources.PreviewImageTag;
                    string id=generatedModelPreview ? "psb-preview|"+storedId : storedId;
                    if (local != null && verifiedThisRun.Contains(id))
                    {
                        if (PackageCoverage.IsBootstrap(slice.Name)) continue;
                        storedId = ".bluebox-local-recovery/" + storedId;
                        id = generatedModelPreview ? "psb-preview|" + storedId : storedId;
                    }
                    bool sidecar=game.IndependentSources.ContainsKey(slice.Source);
                    if(slice.Decoder.Length>0)decoders[slice.Decoder]=decoders.GetValueOrDefault(slice.Decoder)+1;
                    if(indexed.TryGetValue(id,out var old)){
                        CheckExisting(old);
                        if(slice.Decoded is {} decoded && Convert.ToHexString(SHA256.HashData(decoded)) is string nextHash &&
                            !nextHash.Equals(old.Sha256,StringComparison.OrdinalIgnoreCase))
                        {
                            bool versionedPreview=generatedModelPreview && DynamicPortraitModels.IsGeneratedPreview(old) &&
                                old.ParentResource!=null && old.ParentResource.Equals(slice.ParentResource,StringComparison.OrdinalIgnoreCase);
                            bool versionedMetadata=slice.Decoder==PsbResources.ModelMetadataTag && old.State==slice.Decoder &&
                                PsbResources.IsPriorModelMetadata(old.RawPath,decoded);
                            if(!versionedPreview && !versionedMetadata)
                                throw new InvalidDataException("新解码结果与旧版导出内容不同，已保留旧文件。请在新项目中提取："+id);
                            string versioned=versionedPreview
                                ? SafeFiles.Child(Path.Combine(outputRoot,".bluebox-model-preview-revisions"),nextHash+"/"+storedId)
                                : SafeFiles.Child(Path.Combine(outputRoot,"资源","模型元数据索引"),id+"/"+nextHash+".json");
                            ProjectOrganizer.CheckPath(outputRoot,versioned);
                            old.Sha256=SafeFiles.WriteNew(versioned,decoded);
                            revisedPayload = true;
                            old.RawPath=versioned;
                            old.DecodedSize=old.StoredSize=decoded.Length;
                            if(versionedPreview)
                            {
                                old.Width=slice.W;old.Height=slice.H;
                                old.PreviewPath=versioned;old.PreviewSha256=nextHash;old.PreviewByteLength=decoded.Length;
                            }
                            assetIndexChanged=true;
                        }
                        if (!sidecar && game.EngineId == "avg32" && slice.Issue.Length > 0)
                        {
                            assetIndexChanged |= old.State != slice.Issue;
                            RecordRetainedIssue(slice, old);
                            if (old.Offset != slice.Offset || old.StoredSize != slice.Length)
                            {
                                verifiedThisRun.Remove(old.Id);
                                notes.Add(old.Id + "：旧 PACK 导出范围与当前已确认的边界不同。保留旧文件及索引，未计入本次导出。");
                            }
                        }
                        if (!sidecar && slice.Decoder is "SWF" or "MSU" && slice.Issue.Length > 0)
                        {
                            assetIndexChanged |= old.State != slice.Issue;
                            RecordRetainedIssue(slice, old);
                        }
                        if (slice.ArchiveLayout == AvgPack.UncompressedPaclLayout && old.ArchiveLayout != slice.ArchiveLayout)
                        {
                            old.ArchiveLayout = slice.ArchiveLayout;
                            assetIndexChanged = true;
                        }
                        if (slice.UnityScript is { } schema && old.UnityScript == null)
                        {
                            old.UnityScript = schema;
                            old.UnityClassId = slice.UnityClassId;
                            assetIndexChanged = true;
                        }
                        if (slice.UnityScript != null && old.UnityVirtualPath == null && slice.UnityVirtualPath is { } virtualPath)
                        {
                            old.UnityVirtualPath = virtualPath;
                            old.UnityPathSource = slice.UnityPathSource;
                            old.OriginalName = slice.OriginalName ?? old.OriginalName;
                            assetIndexChanged = true;
                        }
                        if (local != null && old.ParentResource == null) local.ExportedIds.Add(old.Id);
                        extractionProgress?.Advance(source + " · " + slice.Name);
                        continue;
                    }
                    bool loose=!sidecar && (game.EngineId is "avg32" or "catsystem2") && !game.Packages.Contains(slice.Source);
                    string target=generatedModelPreview
                        ? SafeFiles.Child(Path.Combine(outputRoot,".bluebox-model-previews"),storedId)
                        : loose ? SafeFiles.Child(Path.Combine(outputRoot, "资源"), source)
                        : memberPaths.Allocate(source, slice, id);
                    if(generatedModelPreview)ProjectOrganizer.CheckPath(outputRoot,target);
                    string sha=slice.Decoded!=null?SafeFiles.WriteNew(target,slice.Decoded):
                        slice.OpenPayload is { } open?SafeFiles.CopyPayload(open,slice.Length,target,token):
                        slice.Regions!=null?SafeFiles.CopyRanges(slice.Regions,target,token,slice.XorKey):
                        SafeFiles.CopyRange(slice.Source,slice.Offset,slice.Length,target,token,slice.XorKey);
                    var kind=!sidecar && game.EngineId=="fvp"?FvpArchive.Classify(slice):AssetKinds.Classify(slice.Name,source);
                    if (slice.Role == "script" && slice.Decoder is "DTS/SRPG" or "PGMM/PROJECT" or "GC/JSON")
                        kind = ("script", "脚本与配置");
                    if (slice.Role == "music" && MusicSequenceFormats.Handles(slice.Decoder))
                        kind = ("audio", "音乐");
                    if (slice.Role == "music-metadata" && MusicSequenceFormats.Handles(slice.Decoder))
                        kind = ("metadata", "索引与元数据");
                    if (slice.Role == "image" && slice.Decoder is "ICNS" or "JP2" or "J2K")
                        kind = ("image", "其他图像");
                    if (slice.Decoder == DiscImages.ReaderKey && slice.ArchiveLayout == DiscImages.AudioLayout)
                    {
                        using var wave = File.OpenRead(target);
                        if (!AudioProof.CompletePcm(wave, token)) throw new InvalidDataException("导出的 CD-DA 音轨未通过 PCM 验真。");
                        kind = ("audio", "音乐");
                    }
                    if (!sidecar && staticProfile != null && StaticScenarioFiles.Member(slice.Name) is { } member &&
                        StaticScenarioFiles.IsScript(staticProfile, member) &&
                        (!StaticScenarioFiles.IsCatalogProfile(staticProfile) ||
                            StaticScenarioFiles.IsArchive(staticProfile, game.PackageReaders.GetValueOrDefault(slice.Source, slice.Decoder))))
                        kind = ("script", "脚本与配置");
                    if(slice.Decoder is "BIN/HED" or "DAT/WEAPON" && slice.Role.Length>0)
                        kind=(slice.Role=="语音"?"audio":"image",slice.Role);
                    if(slice.Decoder is "VAFS" or "BIN/PAC" && slice.Role.Length>0)kind=("audio",slice.Role);
                    if(slice.Decoder=="HZC/MULTI")kind=("image","其他图像");
                    if(slice.Decoder=="ODN")kind=ValkyriaArchive.Classify(slice);
                    if(slice.Decoder==LegacyArchives.HibikiDatArchive)kind=LegacyArchives.ClassifyHibikiDat(source,kind);
                    if(game.EngineId=="systemnnn" && !sidecar)kind=SystemNnn.Classify(slice.Name,source);
                    if(game.EngineId=="kirikiri")kind=KirikiriAssets.AuxiliaryAsset(slice.Name,target,outputRoot)??kind;
                    if(slice.Decoder=="OVK-Vorbis" && game.EngineId!="reallive")kind=("audio",OrganizationChecks.VoiceDirectory(slice.Source)?"语音":"其他音频");
                    if(slice.Decoder is "SERAPH/VOICE" or "CMB/VOICE" || slice.Decoder=="DAT/PAPRIKA" && Path.GetExtension(slice.Name)==".WAV")
                        kind=("audio","语音");
                    var entryExtension=Path.GetExtension(slice.Name).ToLowerInvariant();
                    if(slice.Decoder=="PAZ" && entryExtension==".sc")kind=("script","脚本与配置");
                    if(slice.Decoder is "DAT/ACTGS" or "CG/ACTGS" or "CG/ACTGS/2" && entryExtension==".scr")kind=("script","脚本与配置");
                    if(slice.Decoder=="PBZ" && entryExtension==".scr")kind=("script","脚本与配置");
                    if(slice.Decoder=="TCD" && entryExtension is ".tct" or ".tsf")kind=("script","脚本与配置");
                    if(slice.Decoder=="MMA" && slice.Role=="蒙版")kind=("image","蒙版");
                    if(slice.Decoder is "RIO" or LegacyArchives.MusicaPakArchive && slice.Role.Length>0)
                        kind=(slice.Role switch {"其他图像" or "背景" or "立绘"=>"image","脚本与配置"=>"script",_=>"audio"},slice.Role);
                    if(slice.Decoder is "LST" or "MBL" or "SEC5" or "SEP5" or "MIP" && slice.Role=="script")kind=("script","脚本与配置");
                    if(slice.Decoder=="PAK/VC" && entryExtension==".cs")kind=("script","脚本与配置");
                    if(slice.Decoder=="PAK/KCAP" && entryExtension is ".sdt" or ".scr" or ".amp")kind=("script","脚本与配置");
                    if(slice.Decoder=="MGS" && entryExtension==".mid")kind=("audio","音乐");
                    if(slice.Decoder=="MBF" && entryExtension==".seq")kind=("script","脚本与配置");
                    if(slice.Decoder=="ARC/AI5WIN" && entryExtension==".mes")kind=("script","剧情脚本");
                    if(slice.Decoder is "SCN/ARCH" or "SERAPH/SCN" or "DNS" ||
                       slice.Decoder is "PD" or "PD/2" or "PD/3" && entryExtension is ".def" or ".dsf" ||
                       slice.Decoder=="PAC/TMR-HIRO" && entryExtension==".srp" ||
                       slice.Decoder=="GRP/MINK" && entryExtension==".msc")kind=("script","脚本与配置");
                    if(slice.Decoder is "WSM0" or "WSM2")kind=("audio","音乐");
                    if(slice.Decoder is "AMI" or "PK/BANANA" && entryExtension==".scr" ||
                       slice.Decoder=="ARC/DAF" && entryExtension==".snr" || slice.Decoder=="PAK/MINA/SPT")
                        kind=("script","脚本与配置");
                    if(slice.Decoder=="PAK/SP" ||
                       slice.Decoder=="KAR" && entryExtension is ".ns5" or ".ns6" ||
                       slice.Decoder=="NFS" && entryExtension==".scb" ||
                       slice.Decoder=="PAC1" && entryExtension==".scp" ||
                       slice.Decoder=="PACK/FACTOR" && entryExtension==".res" ||
                       slice.Decoder=="ARC/ARI" && entryExtension is ".tbl" or ".mes" ||
                       slice.Decoder=="ARC/ADVENGINE" && entryExtension==".acd" ||
                       slice.Decoder=="GAMEDAT" && Path.GetFileName(slice.Name).Equals("textdata.bin",StringComparison.OrdinalIgnoreCase))
                        kind=("script","脚本与配置");
                    if(slice.Decoder=="MAJIRO" && entryExtension==".mjo" ||
                       slice.Decoder=="FJSYS" && entryExtension==".msd" ||
                       slice.Decoder is "IGA" or "PACKDAT" && entryExtension==".s" ||
                       slice.Decoder is "CPZ1" or "CPZ2" && entryExtension==".pss" ||
                       slice.Decoder=="PKZ" && entryExtension is ".svs" or ".svs18" ||
                       slice.Decoder=="DAT/ARCH" && entryExtension==".scr" ||
                       slice.Decoder=="PK/UME" && entryExtension is ".scr" or ".tbl" ||
                       slice.Decoder=="BIN/?" && Path.GetFileNameWithoutExtension(source).Equals("msg",StringComparison.OrdinalIgnoreCase) ||
                       slice.Decoder=="BND" && Path.GetFileNameWithoutExtension(source).Equals("SCR",StringComparison.OrdinalIgnoreCase) ||
                       slice.Decoder=="ARC/Will" && entryExtension is ".wsc" or ".scr" ||
                       slice.Decoder=="ARC/WillV2" && entryExtension is ".ws2" or ".json")
                        kind=("script","脚本与配置");
                    if(slice.Decoder=="BOX")kind=("script","脚本与配置");
                    if(slice.Decoder=="PAK/vav" && slice.Role=="语音")kind=("audio","语音");
                    if(slice.Decoder=="CMB" && slice.Role=="音频")kind=("audio","其他音频");
                    if(slice.Decoder=="SDAT" && entryExtension is ".se" or ".voice")
                        kind=("audio",entryExtension==".voice"?"语音":"其他音频");
                    if(slice.Decoder=="GAR/SAS5" && slice.Role=="video")kind=("video","视频");
                    if(slice.Decoder=="EME" && slice.Role=="script")kind=("script","脚本与配置");
                    if(slice.Decoder=="CG/DESERT")kind=("image","CG");
                    if(slice.Decoder==PsbResources.Tag && slice.Role.Length>0)kind=("image",slice.Role);
                    if(slice.Decoder==PsbResources.ModelMetadataTag)kind=("metadata","索引与元数据");
                    if(slice.Decoder==PsbResources.ViewerModelTag)kind=("other","PSB 对象");
                    if(slice.Decoder==PsbResources.PreviewImageTag)kind=("image","静态预览");
                    var asset=new AssetRecord{ArchiveIndex=slice.ArchiveIndex,ArchiveLayout=slice.ArchiveLayout,ArchiveMember=slice.ArchiveMember,OriginalName=slice.OriginalName,ParentResource=slice.ParentResource,Id=id,Package=source,Name=slice.Name,RawPath=target,Sha256=sha,
                        Kind=kind.Kind,Category=kind.Category,Offset=slice.Offset,StoredSize=slice.Length,DecodedSize=slice.Decoded?.Length??slice.Length};
                    asset.UnityVirtualPath = slice.UnityVirtualPath;
                    asset.UnityPathSource = slice.UnityPathSource;
                    asset.UnityClassId = slice.UnityClassId;
                    asset.UnityScript = slice.UnityScript;
                    if (slice.UnityClassId == 49 && asset.Kind == "other" && MetaAssets.CouldBeTextName(asset.Name))
                        asset.Kind = "script";
                    if (!sidecar && game.EngineId=="bgi")
                    {
                        asset.ArchiveIndex=slice.ArchiveIndex; asset.OriginalName=slice.OriginalName;
                        switch (slice.Decoder)
                        {
                            case "CompressedBG-raw": case "DSC-CompressedBG": asset.Kind="image"; asset.Category="其他图像"; break;
                            case "DSC-scenario": asset.Kind="script"; asset.Category="剧情脚本"; break;
                            case "BF-Movie-raw": asset.Kind="video"; asset.Category="视频"; asset.MediaExtension=".bm"; break;
                            case "DSC-bitmap":
                                asset.Width=System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(slice.Decoded!.AsSpan(16));
                                asset.Height=System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(slice.Decoded.AsSpan(20));
                                asset.State="DSC 位图已转 PNG";
                                break;
                            case "DSC": asset.State="DSC 已展开"; break;
                        }
                    }
                    if (!sidecar && (game.EngineId is "bgi" or "avg32" || slice.Decoder is "SWF" or "MSU") && slice.Issue.Length>0)
                        RecordRetainedIssue(slice, asset);
                    if(slice.Decoder is "AOS" or "AOSv2" or "FGA" && Path.GetExtension(slice.Name).Equals(".scr",StringComparison.OrdinalIgnoreCase)){
                        asset.Kind="script";asset.Category="脚本与配置";
                    }
                    if(!sidecar && game.EngineId=="reallive")RealLiveGame.Classify(asset,slice);
                    if(!sidecar && game.EngineId==SiglusGame.Id)SiglusGame.Prepare(session,asset,slice,token);
                    if(slice.Decoder=="Kinetic-覆盖目录"){asset.Kind="metadata";asset.Category="索引与元数据";asset.State=slice.Decoder;}
                    if(slice.Decoder is "Kinetic-配置" or "Kinetic-元数据"){
                        asset.Kind="metadata";asset.Category=slice.Decoder=="Kinetic-配置"?"脚本与配置":"动画与色调数据";asset.State=slice.Decoder;
                    }
                    if(slice.Decoder=="Kinetic-原载荷"){asset.Kind="metadata";asset.Category="封包原件";asset.State=slice.Decoder;}
                    if(slice.Decoder is PsbResources.ModelMetadataTag or PsbResources.ViewerModelTag)asset.State=slice.Decoder;
                    if(slice.Decoder==PsbResources.PreviewImageTag){asset.State=slice.Decoder;asset.Width=slice.W;asset.Height=slice.H;}
                    if(slice.Decoder==PsbResources.Tag && asset.Kind=="image"){
                        if(slice.Role=="动画纹理")asset.State=slice.Decoder;
                        asset.OffsetX=slice.X;asset.OffsetY=slice.Y;asset.Width=slice.W;asset.Height=slice.H;
                        asset.LayerWidth=slice.W;asset.LayerHeight=slice.H;
                        asset.ImageVariant=slice.FrameInfo;
                    }
                    if(slice.FrameInfo.Length>0 && slice.W>0 && slice.H>0 && LegacyArchives.Owner(slice.Decoder)!=null){
                        asset.OffsetX=slice.X;asset.OffsetY=slice.Y;asset.Width=slice.W;asset.Height=slice.H;
                        asset.ImageVariant=slice.FrameInfo;
                        if(slice.Decoder=="CHR/GAMESYSTEM")asset.Category="立绘";
                        if(slice.Decoder=="BG/Xuse")asset.Category="背景";
                        if(slice.Decoder=="WIP/MULTI" && Path.GetExtension(source).Equals(".msk",StringComparison.OrdinalIgnoreCase)){
                            asset.Kind="image";asset.Category="蒙版";
                        }
                    }
                    if(slice.Decoder is "Kinetic-G00" or "Kinetic-PDT" or "Kinetic-覆盖图像"){
                        asset.Kind="image";asset.Category="其他图像";asset.State=slice.Decoder;asset.ImageVariant=slice.FrameInfo;
                        if(slice.Decoder=="Kinetic-覆盖图像")asset.Category="本机覆盖图像";
                        asset.OffsetX=slice.X;asset.OffsetY=slice.Y;asset.Width=slice.W;asset.Height=slice.H;
                    }
                    if(slice.Decoder is "Kinetic-Vorbis" or "Kinetic-OVK"){
                        asset.Kind="audio";asset.State=slice.Decoder;
                        asset.Category=slice.Decoder=="Kinetic-OVK"?"语音":System.Text.RegularExpressions.Regex.IsMatch(slice.Name,@"^BGM\d",System.Text.RegularExpressions.RegexOptions.IgnoreCase)?"音乐":
                            System.Text.RegularExpressions.Regex.IsMatch(slice.Name,@"^SE\d",System.Text.RegularExpressions.RegexOptions.IgnoreCase)?"音效":"其他音频";
                    }
                    if(slice.Decoder=="Kinetic-SEEN"){asset.Kind="script";asset.Category="剧情脚本";asset.State="Kinetic 基础场景字节码";}
                    if(slice.Decoder is "Kinetic-已读表" or "Kinetic-目录" or "Kinetic-容器"){
                        asset.Kind="other";asset.Category="索引与元数据";asset.State=slice.Decoder;
                    }
                    if(slice.Decoder=="OVK-Vorbis")asset.State="OVK 音轨已校验";
                    if(slice.Decoder=="NWK-NWA-PCM"){
                        asset.Kind="audio";asset.Category="语音";asset.State="NWK 音轨已转 WAV";
                    }
                    if(slice.Decoder=="散装媒体" && asset.Kind=="image")asset.Category="其他图像";
                    SetPreviewState(asset);
                    if(slice.PreviewPng is {} preview)
                    {
                        string png=SafeFiles.Child(Path.Combine(outputRoot,"PNG"),id+".png");
                        asset.PreviewSha256=SafeFiles.WriteNew(png,preview);
                        asset.PreviewPath=png;asset.PreviewByteLength=preview.Length;
                        asset.Kind="image";asset.Category="其他图像";asset.State="已转 PNG";
                    }
                    if(slice.Decoder=="HZC/MULTI"){
                        try{HzcImage.PreviewFrame(slice,asset,outputRoot,token);}
                        catch(Exception e) when(e is IOException or InvalidDataException or OverflowException){asset.Error=e.Message;asset.State="保留 HZC 帧";notes.Add(id+"："+e.Message);}
                    }
                    if(slice.Decoder=="ODN" && slice.Role=="image"){
                        try{ValkyriaImage.Preview(asset,outputRoot,token);}
                        catch(Exception ex) when(ex is IOException or InvalidDataException or OverflowException){asset.Error=ex.Message;asset.State="ODN 图像原件已保留";notes.Add(id+"："+ex.Message);}
                    }
                    if(slice.Decoder=="BIN/FVP" && slice.Name.EndsWith(".hzc",StringComparison.OrdinalIgnoreCase)){
                        try{HzcImage.Convert(asset,outputRoot,token);}
                        catch(Exception ex) when(ex is InvalidDataException or IOException or OverflowException){
                            asset.Error=ex.Message;asset.State="HZC 原件已保留";notes.Add(id+"："+ex.Message);
                        }
                    }
                    if (slice.Decoder is "CompressedBG-raw" or "DSC-CompressedBG")
                    {
                        try
                        {
                            if (asset.DecodedSize>64*1024*1024) throw new InvalidDataException("单幅图像超过处理上限。");
                            var raster=BurikoImage.Decode(File.ReadAllBytes(target),token);
                            string png=SafeFiles.Child(Path.Combine(outputRoot,"PNG"),Path.ChangeExtension(id,".png"));
                            byte[] pixels=PgdPng.Encode(raster,token);
                            asset.PreviewSha256=SafeFiles.WriteNew(png,pixels);
                            asset.PreviewPath=png; asset.PreviewByteLength=pixels.Length; asset.Width=raster.Width; asset.Height=raster.Height;
                            asset.State="CompressedBG 已转 PNG";
                        }
                        catch (Exception ex) when (ex is InvalidDataException or OverflowException)
                        { asset.Error=ex.Message; asset.State="图像原件已保留："+ex.Message; notes.Add(id+"："+ex.Message); }
                    }
                    bool pdt=game.EngineId=="avg32" && slice.Name.EndsWith(".pdt",StringComparison.OrdinalIgnoreCase);
                    bool webp=false;
                    bool genericWebp=slice.Decoder==WebpImages.Tag ||
                        entryExtension==".webp" && slice.Decoder is ("ZIP" or "AIR" or VnMakerFiles.ZipTag);
                    if(!genericWebp && (game.EngineId=="kirikiri" || slice.Decoder==PsbResources.Tag)){
                        try{webp=KirikiriMedia.Prepare(asset,outputRoot,token);}
                        catch(Exception ex) when(ex is InvalidDataException or IOException or System.ComponentModel.Win32Exception){
                            webp=asset.MediaExtension==".webp";asset.Error=ex.Message;asset.State="保留原格式："+ex.Message;
                            notes.Add(slice.Name+"："+ex.Message);
                        }
                    }
                    bool tlg=!webp && slice.Name.EndsWith(".tlg",StringComparison.OrdinalIgnoreCase);
                    if(tlg && asset.DecodedSize<=64*1024*1024){
                        try{TlgImage.WritePreview(asset,outputRoot,loose?source:id,token);}
                        catch(InvalidDataException ex){notes.Add(slice.Name+"："+ex.Message);}
                    }else if(pdt && asset.DecodedSize<=64*1024*1024){
                        try{
                            var raw=File.ReadAllBytes(target);
                            var image=Pdt10.Decode(raw,token);
                            string png=SafeFiles.Child(Path.Combine(outputRoot,"PNG"),Path.ChangeExtension(loose?source:id,".png"));
                            byte[] bytes=PgdPng.Encode(image,token);
                            asset.PreviewSha256=SafeFiles.WriteNew(png,bytes);
                            asset.PreviewPath=png;asset.PreviewByteLength=bytes.Length;asset.Width=image.Width;asset.Height=image.Height;
                            asset.State="PDT10 已转 PNG";
                        }catch(InvalidDataException ex){notes.Add(slice.Name+"："+ex.Message);}
                    }
                    if(slice.Decoder==Hg2Image.ArchiveKey)
                    {
                        asset.Kind="image";asset.Category="其他图像";
                        try{Hg2Image.PublishFrame(asset,outputRoot,token);}
                        catch(Exception ex) when(ex is IOException or InvalidDataException or OverflowException)
                        {
                            asset.Error=ex.Message;asset.State="HG-2 帧像素待核";
                            RecordRejection(slice.Source,slice.OriginalName??slice.Name,ex.Message);
                        }
                    }
                    Commit(asset,ScriptPayloads.Owner(slice.Decoder)!=null || GameAudioAssets.Owner(slice.Decoder)!=null || WrappedPictures.Owner(slice.Decoder)!=null?slice.Decoder:null,slice.Decoder);
                    if (local != null && asset.ParentResource == null) local.ExportedIds.Add(asset.Id);
                    extractionProgress?.Advance(source + " · " + slice.Name);
                }
                if(game.EngineId=="kirikiri"){
                    // The current UI and readme should describe this run. Preserve earlier archive
                    // diagnostics separately so a successful retry does not keep reporting a failure.
                    var sources=game.PackageCoverage.Select(row=>row.Source.Replace('\\','/')).ToArray();
                    bool IsArchiveNote(string note)=>sources.Any(s=>note.StartsWith(s+"：",StringComparison.OrdinalIgnoreCase) ||
                        note.StartsWith(s+"/",StringComparison.OrdinalIgnoreCase));
                    var previous=session.Document.Notes.Where(IsArchiveNote).Distinct().ToArray();
                    if(previous.Length>0 && !previous.SequenceEqual(notes.Take(12).Where(IsArchiveNote))){
                        string key=Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join("\n",previous))))[..12];
                        DataJson.Save(Path.Combine(outputRoot,"诊断","历史检查",key+".json"),previous);
                    }
                    session.Document.Notes.RemoveAll(IsArchiveNote);
                }
                if (mount != null) notes = notes.Select(mount.Clean).ToList();
                session.Document.Notes.AddRange(notes.Take(12));
                DataJson.Save(Path.Combine(outputRoot,"诊断","提取模块报告.json"),new {game.EngineId,assets=session.Assets.Count,decoders,notes,rejectedEntries});
            }
            else if(!specialEngine && game.LooseVideos.Count==0)throw new NotSupportedException("找不到该入口对应的提取模块。");
            else if(!specialEngine)session.Document.Notes.Add("当前封包变体待支持，本次仅整理目录中的散装视频。");
            foreach(var movie in game.LooseVideos.Distinct(StringComparer.OrdinalIgnoreCase)){
                token.ThrowIfCancellationRequested();
                if(!SafeFiles.Within(movie,game.Root) || !AssetKinds.IsVideo(movie))continue;
                string relative=Path.GetRelativePath(game.Root,movie);
                string id=relative.Replace('\\','/');
                if(indexed.TryGetValue(id,out var old)){CheckExisting(old);Tick(relative);continue;}
                Fingerprint(session.Document,movie,token);
                var target=SafeFiles.Child(Path.Combine(outputRoot,"散装视频"),relative);
                long size=new FileInfo(movie).Length;
                string sha=SafeFiles.CopyRange(movie,0,size,target,token);
                Commit(new(){Id=id,Name=Path.GetFileName(movie),Package=relative,Kind="video",Category="视频",
                    StoredSize=size,DecodedSize=size,RawPath=target,Sha256=sha});
                Tick(relative);
            }
            var supplementaryMatches = new List<LocalEngineMatch>();
            var supplementary=GameEntrances.ExtractAdditional(game,session,progress,token,enableSemantic,
                (entry, folder) => Extract(entry, folder, progress, token, enableSemantic, extractionProgress, mount), asset=>{
                if(indexed.TryGetValue(asset.Id,out var existing)){
                    CheckExisting(existing);
                    if(existing.Sha256!=asset.Sha256)throw new InvalidDataException("两个入口返回了不同内容："+asset.Id);
                }else Commit(asset);
            }, supplementaryMatches);
            session.Document.Status = session.Assets.Count==0 ? "探测结束，未提取到资源" : "提取完成，部分能力待支持";
            if(game.CanTrial && verifiedThisRun.Count>0 && session.Assets.Where(a=>verifiedThisRun.Contains(a.Id)).All(a=>Path.GetExtension(a.Package).Equals(".exe",StringComparison.OrdinalIgnoreCase)))
                session.Document.Status="仅找到程序内嵌资源，游戏主体待验证";
            writer.Dispose();
            if(game.EngineId=="systemnnn")NnnScenario.ExportGlyphMap(session,token);
            assetIndexChanged |= LocalEngineFallback.Complete(game, session, verifiedThisRun, localExtractions, supplementaryMatches, supplementary, token);
            supplementary.AddRange(expandedDisc.Coverage);
            if (selectedPackages != null)
                supplementary.AddRange(previousCoverage.Where(p => !selectedPackages.Contains(p.Source)));
            PackageCoverage.Complete(coverageGame,session,verifiedThisRun,supplementary,source=>archiveRejections.GetValueOrDefault(source),xp3Protection,
                expandedDisc.ExpandedMembers, expandedDisc.OmittedMembers,rejectionReasons,archiveErrors,mediaAudit);
            session.Document.HasVerifiedOutput = session.Assets.Any(a => verifiedThisRun.Contains(a.Id) &&
                !(game.EngineId == "kirikiri" && PackageCoverage.IsBootstrap(a.Name)) &&
                !a.State.StartsWith(AvgPack.RetainedPackState, StringComparison.Ordinal) &&
                a.ArchiveLayout != SiglusGame.Retained);
            if(staticProfile==StaticScenarioFiles.Artemis && ArtemisScenarioPictures.Restore(session,token)) assetIndexChanged = true;
            int indexedBeforeDiscovery = session.Assets.Count;
            assetIndexChanged |= MetaAssets.Discover(session, game.MetaLooseSources, token);
            assetIndexChanged |= DynamicPortraitModels.Discover(session, token);
            if (assetIndexChanged)
            {
                ProjectRepository.WriteAssetIndex(session);
                if (revisedPayload || session.Assets.Count > indexedBeforeDiscovery) RecordContribution();
            }
            DataJson.Save(Path.Combine(outputRoot,"诊断","提取入口.json"),new {
                session.Document.ExtractionSource, root=session.Document.DiscSource?.Image??game.Root,mainEngine=game.Engine,entries=new[]{coverageGame}.Concat(coverageGame.AdditionalEntrances).Select(g=>new{
                    engine=g.Engine,packages=g.Packages.Select(path=>new{source=Path.GetRelativePath(game.Root,path),origin=g.PackageOrigins.GetValueOrDefault(path)}),
                    independent=g.IndependentSources.Select(kv=>new{source=Path.GetRelativePath(game.Root,kv.Key),format=kv.Value}),
                    videos=g.LooseVideos.Select(p=>Path.GetRelativePath(game.Root,p)),scenarios=g.LooseScenarios.Select(p=>Path.GetRelativePath(game.Root,p))})
            });
            ResourceGroups.Apply(session,token);
            SafeFiles.CheckWritePath(Path.Combine(outputRoot, "分类索引.json"));
            if(!ResourceGroups.WriteIndex(session))session.Document.Notes.Add("分类索引.json 已有编辑，保留原文件。");
            var guidePath = SafeFiles.CheckWritePath(Path.Combine(outputRoot, "开始这里.txt"));
            bool publish = !File.Exists(guidePath);
            if (!publish)
            {
                using var original = File.OpenRead(guidePath);
                // Detach a hard link atomically. Ordinary user notes stay at their
                // existing path unless they still equal our prior generated bytes.
                publish = ProbeSource.HasMultipleLinks(original) || originalGuide != null &&
                    original.Length == originalGuide.Length &&
                    SafeFiles.HashStream(original, token) == Convert.ToHexString(SHA256.HashData(originalGuide));
            }
            if (publish) SafeFiles.WriteReplacement(guidePath, stream => stream.Write(GuideBytes()));
            else session.Document.Notes.Add("开始这里.txt 已有修改，已保留原说明。");
            if (sharedProgress == null) extractionProgress?.Complete(session.Assets.Count);
        }
        catch (OperationCanceledException) { session.Document.Status = "已暂停，可继续"; throw; }
        catch { session.Document.Status = "遇到问题，可查看已导出的部分"; throw; }
        finally
        {
            memberPaths.Save(session);
            session.Document.AssetCount = session.Assets.Count;
            session.Document.Notes = session.Document.Notes.Distinct().ToList();
            DataJson.Save(projectFile, session.Document);
        }
        return session;
    }

    private sealed class ExtractionProgress(GameCandidate game, IProgress<WorkProgress> progress)
    {
        private int done;
        private int total = Estimate(game);

        internal void Advance(string message)
        {
            if (done < int.MaxValue) done++;
            // Expanded resources are streamed and may outgrow the scanned directory counts.
            if (done > total) total = done;
            if (done % 25 == 0 || done == total)
                progress.Report(new() { Stage = "提取与整理", Message = message, Current = done, Total = total });
        }

        internal void CheckSource(string package) => progress.Report(new()
            { Stage = "核对来源", Message = package + " · SHA256 与封包校验", Current = done, Total = total });

        internal void Complete(int assets) => progress.Report(new()
            { Stage = "资源提取完成", Message = assets.ToString("N0") + " 个资源已保留", Current = total, Total = total });

        private static int Estimate(GameCandidate entry)
        {
            var directories = entry.PackageCoverage.Where(row => !row.Temporary && row.DirectoryReadable)
                .ToLookup(row => row.Source.Replace('\\', '/'), StringComparer.OrdinalIgnoreCase);
            long sources = entry.Packages.Concat(entry.IndependentSources.Keys).Distinct(StringComparer.OrdinalIgnoreCase)
                .Sum(path => directories[Path.GetRelativePath(entry.Root, path).Replace('\\', '/')]
                    .Select(row => Math.Clamp(row.DirectoryEntries, 1, int.MaxValue)).DefaultIfEmpty(1).Max());
            long loose = entry.LooseScenarios.Distinct(StringComparer.OrdinalIgnoreCase).LongCount() +
                entry.LooseVideos.Distinct(StringComparer.OrdinalIgnoreCase).LongCount();
            long additional = entry.AdditionalEntrances.Sum(child => (long)Estimate(child));
            // The scanner already includes some loose sources and additional entrances in its estimate.
            return (int)Math.Min(int.MaxValue, Math.Max(entry.EstimatedEntries, sources + loose + additional));
        }
    }

    internal static void Fingerprint(ProjectDocument project, string path, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        using var stream = File.OpenRead(path);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        byte[] buffer = ArrayPool<byte>.Shared.Rent(1024 * 1024);
        try
        {
            int count;
            while ((count = stream.Read(buffer)) > 0)
            {
                token.ThrowIfCancellationRequested();
                hash.AppendData(buffer, 0, count);
            }
        }
        finally { ArrayPool<byte>.Shared.Return(buffer); }
        token.ThrowIfCancellationRequested();
        var digest = Convert.ToHexString(hash.GetHashAndReset());
        if (project.SourceFingerprints.TryGetValue(path, out var old) && old != digest)
            throw new IOException("输入文件已变化，不能继续旧项目：" + Path.GetFileName(path));
        project.SourceFingerprints[path] = digest;
    }

    private static uint PeekBrunsSignature(Stream source)
    {
        Span<byte> head = stackalloc byte[4];
        return source.ReadAtLeast(head, head.Length, false) == head.Length ? BinaryPrimitives.ReadUInt32LittleEndian(head) : 0;
    }

    public static (byte[] Data, string Transform) DecodeBruns(byte[] data, CancellationToken token = default)
    {
        if (data.Length < 4) return (data, "原文件");
        var signature = BinaryPrimitives.ReadUInt32LittleEndian(data);
        if (signature == BrunsUm3Signature)
        {
            var decoded = (byte[])data.Clone();
            for (var i = 0; i < Math.Min(0x800, decoded.Length); i++) decoded[i] ^= 0xFF;
            return (decoded, "UM3");
        }
        if (signature is not (BrunsEencSignature or BrunsEenzSignature)) return (data, "原文件");
        if (data.Length < 8) throw new InvalidDataException("EENC/EENZ 头部被截断。");
        var key = BitConverter.ToUInt32(data, 4) ^ 0xDEADBEEFu;
        var payload = new byte[data.Length - 8];
        for (var i = 0; i < payload.Length; i++) payload[i] = (byte)(data[i + 8] ^ (byte)(key >> ((i & 3) * 8)));
        if (signature == BrunsEencSignature) return (payload, "EENC");
        using var input = new MemoryStream(payload, false);
        using var zlib = new ZLibStream(input, CompressionMode.Decompress);
        using var output = new MemoryStream();
        var buffer = new byte[65536]; int count;
        while ((count = zlib.Read(buffer)) > 0)
        {
            token.ThrowIfCancellationRequested();
            if (output.Length + count > MaxBrunsBytes) throw new InvalidDataException("展开数据超过本版上限。");
            output.Write(buffer, 0, count);
        }
        return (output.ToArray(), "EENZ");
    }

    public static void SetPreviewState(AssetRecord asset)
    {
        if (asset.Kind != "image") return;
        var ext = Path.GetExtension(asset.Name).ToLowerInvariant();
        if (ext is ".png" or ".jpg" or ".jpeg" or ".bmp" or ".gif" or ".tif" or ".tiff")
        { asset.PreviewPath = asset.RawPath; return; }
        asset.State = "原文件已保留，图像解码待支持";
        if (ext != ".pgd") return;
        asset.State = "PGD 已提取，等待自动转为 PNG";
        using var input = File.OpenRead(asset.RawPath); var head = new byte[48];
        if (input.Read(head, 0, head.Length) == head.Length && head.AsSpan(0, 4).SequenceEqual("PGD3"u8))
        {
            var end = Array.IndexOf(head, (byte)0, 14, 34); if (end < 0) end = 48;
            try { asset.Dependency = DataJson.Japanese.GetString(head, 14, end - 14); }
            catch (DecoderFallbackException) { asset.Dependency = ""; }
            asset.Width = BitConverter.ToUInt16(head, 8); asset.Height = BitConverter.ToUInt16(head, 10);
            asset.State = "PGD3 差分已提取，等待自动转为 PNG";
        }
    }
}
