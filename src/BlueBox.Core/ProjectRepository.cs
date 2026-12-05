using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
namespace BlueBox.Core;

public static class ProjectRepository
{
    private static readonly ConditionalWeakTable<ProjectSession, ScriptAudioProof.PreviewCache> AudioPreviews = new();
    private static readonly StringComparer PathNames = StringComparer.OrdinalIgnoreCase;

    private enum OpenMode { Strict, Browse, Output }

    private static string Str(JsonElement e, string name, string fallback = "") =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? fallback : fallback;
    private static int Num(JsonElement e, string name) => e.TryGetProperty(name, out var v) && v.TryGetInt32(out var n) ? n : 0;

    public static ProjectSession Open(string folder, CancellationToken token = default) => Open(folder, OpenMode.Strict, token);

    public static ProjectSession OpenForBrowse(string folder, CancellationToken token = default)
    {
        string root = Path.GetFullPath(folder);
        if (File.Exists(root)) root = Path.GetDirectoryName(root)!;
        if (!File.Exists(Path.Combine(root, CoExtractionPatchSnapshots.ProjectIndex))) return Open(root, OpenMode.Browse, token);
        using var wait = CancellationTokenSource.CreateLinkedTokenSource(token);
        wait.CancelAfter(TimeSpan.FromSeconds(15));
        IDisposable lease;
        try { lease = ProjectMutationGate.Enter(root, wait.Token); }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        { throw new IOException("项目仍在由其他任务更新，请稍后刷新。"); }
        using (lease) return Open(root, OpenMode.Browse, token);
    }

    public static ProjectSession OpenForOutput(string folder, CancellationToken token = default)
    {
        var project = Open(folder, OpenMode.Output, token);
        RecheckOutputLinks(project, token);
        return project;
    }

    private static ProjectSession Open(string folder, OpenMode mode, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        bool browse = mode == OpenMode.Browse;
        bool output = mode == OpenMode.Output;
        folder = Path.GetFullPath(folder);
        if (File.Exists(folder)) folder = Path.GetDirectoryName(folder)!;
        var path = Path.Combine(folder, "bluebox.project.json");
        if (!File.Exists(path))
        {
            var imported = Import(folder, token);
            if (browse)
            {
                imported.BrowseIndex = new(imported);
                imported.BrowseIndex.MarkPending(token);
            }
            return imported;
        }
        var document = DataJson.Load<ProjectDocument>(path);
        if (document.SchemaVersion != 1) throw new InvalidDataException("项目版本不受支持。");
        var session = new ProjectSession { Root = folder, Document = document };
        bool siglus = document.Engine == SiglusGame.Engine;
        var index = Path.Combine(folder, "assets.jsonl");
        if (File.Exists(index))
        {
            using var lines = File.ReadLines(index).GetEnumerator();
            while (lines.MoveNext())
            {
                token.ThrowIfCancellationRequested();
                if (string.IsNullOrWhiteSpace(lines.Current)) continue;
                try
                {
                    var asset = JsonSerializer.Deserialize<AssetRecord>(lines.Current, DataJson.Options) ?? throw new JsonException();
                    if (!SafeFiles.Within(asset.RawPath, folder) ||
                        (asset.PreviewPath.Length > 0 && !SafeFiles.Within(asset.PreviewPath, folder)))
                        throw new InvalidDataException("项目资源路径超出结果目录。");
                    if(!string.IsNullOrEmpty(asset.VideoMp4))_ = SafeFiles.Child(folder,asset.VideoMp4);
                    bool classify = asset.ExternalMediaFormat == null && asset.Kind == "other" && (!siglus || asset.Error.Length == 0);
                    if(classify && AssetKinds.IsVideo(asset.Name)){asset.Kind="video";asset.Category="视频";}
                    if(classify && asset.Kind=="other" && AssetKinds.Classify(asset.Name,asset.Package) is ("audio",var category)){
                        asset.Kind="audio";asset.Category=category;
                    }
                    session.Assets.Add(asset);
                }
                catch (JsonException)
                {
                    if (lines.MoveNext()) throw;
                    document.Notes.Add("中断留下的索引尾行已忽略，继续时将重做该条目。");
                    break;
                }
            }
        }
        var text = Path.Combine(folder, "文本", "台词与原语音.jsonl");
        bool verifiedSiglusIndex = File.Exists(text) && ReadDialogueIndex(session, text, siglus, token);
        var browseIndex = browse ? new BrowseProjectIndex(session) : null;
        session.BrowseIndex = browseIndex;
        RememberNativePathsWithoutHashes(session);
        var staticEvidence = document.ScriptMessageSources is { Count: > 0 } || siglus
            || (browse && document.ScriptResourceUses is { Count: > 0 } && StaticScenarioFiles.Profile(session) != null)
            ? new StaticScenarioEvidence(session, token) : null;
        if (browseIndex != null) browseIndex.ScenarioEvidence = staticEvidence;
        if (siglus) staticEvidence?.RecheckSiglusReadings(verifiedSiglusIndex);
        var proof = new ScriptAudioProof(folder, token);
        proof.RecheckNativeLinks(session, staticEvidence, browseIndex);
        staticEvidence?.RecheckMessageNames();
        var existence = new Dictionary<string, bool>(PathNames);
        bool AudioExists(string path)
        {
            if (browseIndex != null) return browseIndex.Exists(path);
            if (!existence.TryGetValue(path, out bool exists))
                existence[path] = exists = SafeFiles.Within(path, folder) && File.Exists(path);
            return exists;
        }
        if (!browse)
        {
            foreach (var row in session.Lines)
            {
                token.ThrowIfCancellationRequested();
                if ((!output || ScriptAudioProof.IsNativeVoice(row)) && row.VoicePaths.Count > 0)
                    row.VoicePaths.RemoveAll(p => !AudioExists(p));
            }
        }
        var candidateIds=session.Lines.Select(l=>l.ScriptVoiceCandidateId).OfType<string>().ToHashSet(StringComparer.OrdinalIgnoreCase);
        if(candidateIds.Count>0){
            var audio=session.Assets.Where(a=>a.Kind=="audio" && candidateIds.Contains(a.Id)).ToLookup(a=>a.Id,StringComparer.OrdinalIgnoreCase);
            foreach(var line in session.Lines.Where(l=>l.ScriptVoiceCandidateId!=null)){
                token.ThrowIfCancellationRequested();
                var matches=audio[line.ScriptVoiceCandidateId!].Take(2).ToArray();
                if(matches.Length==1 && (output || AudioExists(matches[0].RawPath)))
                    line.VoiceCandidatePath=matches[0].RawPath;
            }
        }
        var candidates=Path.Combine(folder,"诊断",BrunsVoiceCandidates.ReportName);
        if (File.Exists(candidates))
        {
            BrunsVoiceCandidates.Apply(session, DataJson.Load<List<VoiceCandidate>>(candidates),
                available: output ? static _ => true : null);
            if (output) proof.RecheckNativeLinks(session, staticEvidence);
        }
        if (document.CoExtraction != null) CoExtractionProject.RecheckExternalClaims(session, browse, token);
        browseIndex?.MarkPending(token);
        return session;
    }

    private static bool ReadDialogueIndex(ProjectSession session, string path, bool siglus, CancellationToken token)
    {
        using var input = File.OpenRead(path);
        using var sha = siglus ? SHA256.Create() : null;
        using var digesting = sha == null ? null : new CryptoStream(input, sha, CryptoStreamMode.Read, leaveOpen: true);
        using var reader = new StreamReader(digesting ?? (Stream)input, Encoding.UTF8,
            detectEncodingFromByteOrderMarks: true, bufferSize: 65536, leaveOpen: true);
        while (reader.ReadLine() is { } line)
        {
            token.ThrowIfCancellationRequested();
            if (!string.IsNullOrWhiteSpace(line))
                session.Lines.Add(JsonSerializer.Deserialize<DialogueLine>(line, DataJson.Options)
                    ?? throw new InvalidDataException("索引包含空记录。"));
        }
        token.ThrowIfCancellationRequested();
        return sha?.Hash is { } digest && session.Document.DialogueHash == Convert.ToHexString(digest);
    }

    private static void RememberNativePathsWithoutHashes(ProjectSession session)
    {
        var hashless = session.Assets.Where(asset => asset.Kind == "audio" && asset.Sha256.Length == 0)
            .Select(asset => Path.GetFullPath(asset.RawPath)).ToHashSet(PathNames);
        if (hashless.Count == 0) return;
        session.NativePathsWithoutHashes = session.Lines.Where(ScriptAudioProof.IsNativeVoice)
            .SelectMany(line => line.VoicePaths).Where(path => !string.IsNullOrEmpty(path))
            .Where(hashless.Contains).ToHashSet(PathNames);
    }

    private static void RecheckOutputLinks(ProjectSession project, CancellationToken token)
    {
        var proof = new ScriptAudioProof(project.Root, token);
        ScriptAudioProof.PreviewCache? cache = null;
        var checkedPaths = new Dictionary<string, (AssetRecord? Asset, string? Failure)>(PathNames);
        int linked = 0, candidates = 0;
        foreach (var line in project.Lines)
        {
            token.ThrowIfCancellationRequested();
            List<string>? failures = null;
            if (line.VoicePaths.Count > 0 && line.ExternalVoiceAssetId == null && !ScriptAudioProof.IsNativeVoice(line))
                line.VoicePaths.RemoveAll(path => Rejected(path, null, "关联音轨"));
            if (line.VoiceCandidatePath.Length > 0 && Rejected(line.VoiceCandidatePath,
                    line.ScriptVoiceCandidateId ?? line.CandidateAssetId, "候选音轨"))
                line.VoiceCandidatePath = "";

            if (line.VoicePaths.Count > 0) linked++;
            if (line.VoiceCandidatePath.Length > 0) candidates++;
            if (failures == null) continue;
            if (line.VoicePaths.Count == 0 && line.VoiceCandidatePath.Length == 0)
                line.VoiceStatus = line.IndexedVoiceEntries.Count > 0 ? "indexed-reference" : "missing-reference";
            string diagnostic = string.Join("；", failures);
            line.VoiceEvidence = string.IsNullOrEmpty(line.VoiceEvidence)
                ? diagnostic : $"{line.VoiceEvidence} · {diagnostic}";

            bool Rejected(string path, string? candidateId, string kind)
            {
                var verdict = VerifyPath(path);
                string? error = verdict.Failure;
                if (candidateId != null && verdict.Asset != null && !PathNames.Equals(candidateId, verdict.Asset.Id))
                    error = "与候选资源索引不符。";
                if (error == null && candidateId != null && verdict.Asset == null)
                    error = "候选文件没有对应的资源记录。";
                if (error == null) return false;
                (failures ??= []).Add($"{kind} {Path.GetFileName(path)} 未通过输出核验。{error}");
                return true;
            }
        }
        project.Document.VoiceLinks = linked;
        project.Document.VoiceCandidateCount = candidates;

        (AssetRecord? Asset, string? Failure) VerifyPath(string path)
        {
            if (checkedPaths.TryGetValue(path, out var verdict)) return verdict;
            try
            {
                string full = CheckedAudioPath(project, path);
                cache ??= GetPreviewCache(project);
                var asset = FindAudioAsset(cache, full);
                using var track = proof.OpenVerifiedPreview(full, asset, false, RequiresNativeFingerprint(project, asset), cache);
                verdict = (asset, null);
            }
            catch (Exception error) when (error is InvalidDataException || IsAudioAccessError(error))
            {
                verdict = (null, AudioErrorMessage(error));
            }
            return checkedPaths[path] = verdict;
        }
    }

    public static FileStream OpenAudioForPreview(ProjectSession project, DialogueLine? line, string path,
        CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        try
        {
            var full = CheckedAudioPath(project, path);
            var cache = GetPreviewCache(project);
            var asset = FindAudioAsset(cache, full);

            bool direct = line != null && line.VoicePaths.Any(ContainsSelected);
            bool candidate = line is { VoiceCandidatePath.Length: > 0 } && ContainsSelected(line.VoiceCandidatePath);
            if (line != null && !direct && !candidate)
                throw new InvalidDataException("当前台词没有可核验的这条音轨引用。");
            if (candidate && (line!.ScriptVoiceCandidateId ?? line.CandidateAssetId) is { } id &&
                (asset == null || !PathNames.Equals(asset.Id, id)))
                throw new InvalidDataException("候选语音与索引记录不符。");
            if (line?.ExternalVoiceAssetId != null && (!direct || asset == null || !CoExtractionProject.MatchesAudioClaim(line, asset)))
                throw new InvalidDataException("外部语音关联与音轨索引指纹不符。");
            bool native = direct && ScriptAudioProof.IsNativeVoice(line!);
            if ((line == null || native) && asset == null)
                throw new InvalidDataException("音轨未在项目的资源索引中唯一登记。");
            if (native && line!.VoiceCall?.Field == StaticScenarioContext.VoiceField &&
                !cache.ScenarioEvidence(project, token).VerifyVoice(line, asset!))
                throw new InvalidDataException("当前脚本来源或语音引用未通过核验。");

            return new ScriptAudioProof(project.Root, token).OpenVerifiedPreview(full, asset, native,
                native || RequiresNativeFingerprint(project, asset), cache);

            bool ContainsSelected(string listed) => PathNames.Equals(full, Path.GetFullPath(listed)) ||
                asset != null && PathNames.Equals(Path.GetFullPath(asset.RawPath), Path.GetFullPath(listed));
        }
        catch (Exception error) when (IsAudioAccessError(error))
        {
            throw new InvalidDataException(AudioErrorMessage(error), error);
        }
    }

    private static ScriptAudioProof.PreviewCache GetPreviewCache(ProjectSession project) =>
        AudioPreviews.GetValue(project, static session => new ScriptAudioProof.PreviewCache(session));

    private static string CheckedAudioPath(ProjectSession project, string path) =>
        SafeFiles.Child(project.Root, Path.GetRelativePath(project.Root, path));

    private static AssetRecord? FindAudioAsset(ScriptAudioProof.PreviewCache cache, string path)
    {
        var matches = cache.Assets[path];
        var asset = matches.FirstOrDefault();
        if (matches.Skip(1).Any()) throw new InvalidDataException("项目音轨路径存在多个资源记录，无法核验。");
        return asset;
    }

    private static bool RequiresNativeFingerprint(ProjectSession project, AssetRecord? asset) =>
        asset != null && project.NativePathsWithoutHashes?.Contains(Path.GetFullPath(asset.RawPath)) == true;

    private static bool IsAudioAccessError(Exception error) =>
        error is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or OverflowException;

    private static string AudioErrorMessage(Exception error) => error switch
    {
        InvalidDataException => error.Message,
        FileNotFoundException or DirectoryNotFoundException => "项目音轨已被删除或移动。",
        _ => "无法读取项目音轨，文件可能已移动、损坏或不可访问。",
    };

    private static ProjectSession Import(string folder, CancellationToken token)
    {
        if (!Directory.Exists(folder)) throw new DirectoryNotFoundException("结果文件夹不存在。");
        var session = new ProjectSession { Root = folder, Document = new() {
            Title = Path.GetFileName(folder), SourceRoot = folder, Engine = "已有导出结果",
            Status = "已有结果 · 只读浏览", Imported = true,
            Notes = ["仅浏览已经存在的文件，不调用任何旧工具；导入不等于本版已实现相应格式。"] } };
        string Checked(string p) => p.Length > 0 && SafeFiles.Within(p, folder) && File.Exists(p) ? p : "";
        var exportedFiles = SafeFiles.EnumerateFiles(folder).ToList();
        var manifests = exportedFiles.Where(p => Path.GetFileName(p).Equals("manifest.jsonl", StringComparison.OrdinalIgnoreCase)).Take(1000).ToList();
        foreach (var manifest in manifests)
        foreach (var e in ReadLegacyRows(manifest, session.Document, token))
        {
            var raw = Checked(Str(e, "raw", Str(e, "target"))); if (raw.Length == 0) continue;
            var name = Str(e, "name", Path.GetFileName(raw));
            var package = Path.GetFileName(Path.GetDirectoryName(manifest))!;
            var preview = Checked(Str(e, "png"));
            var ext = Path.GetExtension(name).ToLowerInvariant();
            if (preview.Length == 0)
                preview = Checked(Path.Combine(Path.GetDirectoryName(manifest)!, "images", name + (ext == ".png" ? "" : ".png")));
            var kind = AssetKinds.Classify(name, package);
            if (preview.Length == 0 && kind.Kind == "image" && ext is ".png" or ".jpg" or ".jpeg" or ".bmp" or ".gif")
                preview = raw;
            session.Assets.Add(new() { Id = Path.GetRelativePath(folder, raw), Package = package, Name = name,
                RawPath = raw, PreviewPath = preview, StoredSize = new FileInfo(raw).Length, DecodedSize = new FileInfo(raw).Length,
                Kind = kind.Kind, Category = kind.Category, Width = Num(e, "width"), Height = Num(e, "height"),
                State = kind.Kind == "image" && preview.Length == 0 ? "原图保留，预览待支持" : "已有文件" });
            if (session.Assets.Count >= 200000) throw new InvalidDataException("结果数量超过导入上限。");
        }
        if (session.Assets.Count == 0)
        foreach (var file in exportedFiles)
        {
            token.ThrowIfCancellationRequested();
            if ((File.GetAttributes(file) & FileAttributes.ReparsePoint) != 0) continue;
            var kind = AssetKinds.Classify(Path.GetFileName(file), Path.GetFileName(Path.GetDirectoryName(file)) ?? "");
            if (kind.Kind is not ("image" or "audio" or "video")) continue;
            var asset = new AssetRecord { Id = Path.GetRelativePath(folder, file), Package = Path.GetFileName(Path.GetDirectoryName(file))!,
                Name = Path.GetFileName(file), RawPath = file, Kind = kind.Kind, Category = kind.Category,
                StoredSize = new FileInfo(file).Length, DecodedSize = new FileInfo(file).Length };
            ExtractionService.SetPreviewState(asset); session.Assets.Add(asset);
            if (session.Assets.Count >= 200000) break;
        }
        var legacyText = exportedFiles.FirstOrDefault(p => Path.GetFileName(p).Equals("台词与语音关联.jsonl", StringComparison.OrdinalIgnoreCase));
        if (legacyText != null)
        foreach (var e in ReadLegacyRows(legacyText, session.Document, token))
        {
            var row = new DialogueLine { Id = Str(e, "id"), ScriptOffset = Num(e, "scriptOffset"), TextId = Num(e, "textId"),
                Original = Str(e, "original"), Speaker = Str(e, "speaker"), Kind = Str(e, "kind"),
                VoiceName = Str(e, "voiceName"), VoiceStatus = Str(e, "voiceStatus") };
            void AddAudio(JsonElement list)
            {
                if (list.ValueKind != JsonValueKind.Array) return;
                foreach (var item in list.EnumerateArray())
                {
                    var p = Checked(Str(item, "path"));
                    if (p.Length > 0 && AssetKinds.Classify(p).Kind == "audio") row.VoicePaths.Add(p);
                }
            }
            if (e.TryGetProperty("voiceAssets", out var a)) AddAudio(a);
            if (e.TryGetProperty("mixParts", out var parts) && parts.ValueKind == JsonValueKind.Array)
                foreach (var part in parts.EnumerateArray()) if (part.TryGetProperty("assets", out var members)) AddAudio(members);
            row.VoicePaths = row.VoicePaths.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            session.Lines.Add(row);
        }
        session.Document.AssetCount = session.Assets.Count;
        session.Document.DialogueCount = session.Lines.Count;
        session.Document.VoiceLinks = session.Lines.Count(l => l.VoicePaths.Count > 0);
        var unknown = exportedFiles.FirstOrDefault(p => Path.GetFileName(p).Equals("未解析的文本调用.jsonl", StringComparison.OrdinalIgnoreCase));
        if (unknown != null) session.Document.UnresolvedCalls = File.ReadLines(unknown).Count(l => !string.IsNullOrWhiteSpace(l));
        return session;
    }

    private static IEnumerable<JsonElement> ReadLegacyRows(string path, ProjectDocument project, CancellationToken token)
    {
        using var lines = File.ReadLines(path).GetEnumerator();
        while (lines.MoveNext())
        {
            token.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(lines.Current)) continue;
            JsonDocument? record = null;
            try { record = JsonDocument.Parse(lines.Current); }
            catch (JsonException)
            {
                if (lines.MoveNext()) throw;
                project.Notes.Add("中断留下的导入尾行已忽略：" + Path.GetFileName(path));
            }
            if (record == null) yield break;
            using (record) yield return record.RootElement;
        }
    }

    internal static void WriteAssetIndex(ProjectSession project){
        string index=SafeFiles.Child(project.Root,"assets.jsonl");ProjectOrganizer.CheckPath(project.Root,index);
        SafeFiles.WriteReplacement(index, output => {
            using var writer = new StreamWriter(output, leaveOpen: true);
            foreach (var asset in project.Assets)
                writer.WriteLine(System.Text.Json.JsonSerializer.Serialize(asset, DataJson.LineOptions));
        });
    }
}

internal sealed class BrowseProjectIndex(ProjectSession project)
{
    private static readonly StringComparer Names = StringComparer.OrdinalIgnoreCase;
    private readonly Dictionary<string, long?> lengths = new(Names);
    private readonly Dictionary<string, bool> directories = new(Names);
    private ILookup<string, AssetRecord>? audioByPath;

    internal ILookup<string, AssetRecord> AudioByPath =>
        audioByPath ??= project.Assets.Where(asset => asset.Kind == "audio").ToLookup(asset => asset.RawPath, Names);
    internal StaticScenarioEvidence? ScenarioEvidence { get; set; }

    internal bool Exists(string path) => FileLength(path) is > 0;

    internal bool AudioAvailable(AssetRecord asset, bool native = false)
    {
        var length = FileLength(asset.RawPath);
        if (asset.Error.Length != 0 || length is not > 0 || asset.DecodedSize > 0 && length != asset.DecodedSize)
            return false;
        return !HasConversion(asset) || native && asset.PayloadReader != LegacyAudio.Owner("MIO") ||
            asset.PreviewByteLength > 0 && FileLength(asset.PreviewPath) == asset.PreviewByteLength;
    }

    internal static bool HasConversion(AssetRecord asset) =>
        asset.PreviewPath.Length > 0 && !Names.Equals(asset.RawPath, asset.PreviewPath) &&
        (asset.PayloadReader != null || asset.PreviewByteLength > 0 || asset.PreviewSha256.Length > 0);

    internal void MarkPending(CancellationToken token)
    {
        if (project.Lines.Count == 0) return;
        var byPath = AudioByPath;
        int linked = 0;
        foreach (var line in project.Lines)
        {
            token.ThrowIfCancellationRequested();
            bool hadPaths = line.VoicePaths.Count > 0;
            bool native = ScriptAudioProof.IsNativeVoice(line);
            line.VoicePaths.RemoveAll(path => !Available(path, native));
            if (line.VoicePaths.Count > 0)
            {
                line.VoiceProofPending = true;
                linked++;
            }
            else if (hadPaths)
            {
                line.VoiceStatus = line.IndexedVoiceEntries.Count > 0 ? "indexed-reference" : "missing-reference";
                line.VoiceEvidence = "当前导出音轨缺失或文件长度未通过检查。";
            }
            if (line.VoiceCandidatePath.Length > 0 && !Available(line.VoiceCandidatePath, false))
                line.VoiceCandidatePath = "";
        }
        project.Document.VoiceLinks = linked;

        bool Available(string path, bool native)
        {
            var matches = byPath[path];
            return matches.FirstOrDefault() is { } asset ? !matches.Skip(1).Any() && AudioAvailable(asset, native) : Exists(path);
        }
    }

    private long? FileLength(string path)
    {
        if (lengths.TryGetValue(path, out var length)) return length;
        if (SafeFiles.Within(path, project.Root))
        {
            string full = Path.GetFullPath(path);
            var file = new FileInfo(full);
            if (IsPhysicalDirectory(Path.GetDirectoryName(full)!) && file.Exists &&
                (file.Attributes & FileAttributes.ReparsePoint) == 0)
                length = file.Length;
        }
        return lengths[path] = length;
    }

    private bool IsPhysicalDirectory(string folder)
    {
        if (directories.TryGetValue(folder, out bool safe)) return safe;
        var info = new DirectoryInfo(folder);
        safe = info.Exists && (info.Attributes & FileAttributes.ReparsePoint) == 0 &&
            (Names.Equals(Path.TrimEndingDirectorySeparator(folder), Path.TrimEndingDirectorySeparator(project.Root)) ||
             SafeFiles.Within(folder, project.Root) && info.Parent != null && IsPhysicalDirectory(info.Parent.FullName));
        return directories[folder] = safe;
    }
}
