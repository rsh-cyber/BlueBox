using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
namespace BlueBox.Core;

public static partial class ProjectRepository
{
    private static readonly ConditionalWeakTable<ProjectSession, ScriptAudioProof.PreviewCache> AudioPreviews = new();
    private static readonly StringComparer PathNames = StringComparer.OrdinalIgnoreCase;

    private enum OpenMode { Strict, Browse, Output, VoiceAlignment, PatchAssets }

    private static string Str(JsonElement e, string name, string fallback = "") =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? fallback : fallback;
    private static int Num(JsonElement e, string name) => e.TryGetProperty(name, out var v) && v.TryGetInt32(out var n) ? n : 0;

    public static ProjectSession Open(string folder, CancellationToken token = default)
    {
        string root = Path.GetFullPath(folder);
        if (File.Exists(root)) root = Path.GetDirectoryName(root)!;
        using var guard = ProjectMutationGate.Enter(root, token);
        return Open(root, OpenMode.Strict, token);
    }

    internal static ProjectSession OpenForDiagnostics(string folder, CancellationToken token, DiagnosticTimings? metrics) =>
        Open(folder, OpenMode.Strict, token, diagnosis: true, metrics: metrics);

    public static ProjectDocument ReadLibraryHeader(string folder)
    {
        var header = AgentCommands.TryReadWorkspaceProject(AgentPaths.Input(folder, directory: true));
        if (header == null || header.Imported)
            throw new InvalidDataException("请选择含有效 bluebox.project.json 的蓝匣原生项目。");
        return header;
    }

    public static ProjectSession OpenLibraryRecord(RecentProject record, CancellationToken token = default)
    {
        string root = AgentPaths.Input(record.Root, directory: true);
        if (record.ProjectId == null && record.IndexRoot == null &&
            !File.Exists(Path.Combine(root, CoExtractionPatchSnapshots.ProjectIndex)) &&
            record.Availability(true, null) == "loose-results")
            return OpenForBrowse(root, token);

        using var wait = CancellationTokenSource.CreateLinkedTokenSource(token);
        wait.CancelAfter(TimeSpan.FromSeconds(15));
        IDisposable lease;
        try { lease = ProjectMutationGate.Enter(root, wait.Token); }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        { throw new IOException("项目正在更新，请稍后重试。"); }
        using (lease)
        {
            if (record.IndexRoot != null)
                return OpenLibraryProject(root, record.IndexRoot, record.ProjectId, token);
            var header = AgentCommands.TryReadWorkspaceProject(root);
            if (header == null || record.Availability(true, header) != "ready")
                throw new InvalidDataException("请核对项目索引和资源库记录，必要时重新定位。");
            return Open(root, OpenMode.Browse, token);
        }
    }

    // Callers hold the project mutex until any corresponding settings update is committed.
    internal static ProjectSession OpenLibraryProject(string root, string? indexRoot = null,
        string? expectedId = null, CancellationToken token = default)
    {
        var header = ReadLibraryHeader(root);
        if (expectedId != null && header.ProjectId != expectedId)
            throw new InvalidDataException("目标目录的项目 ID 与原记录不同，请核对选中的项目。");
        if (indexRoot != null && !Path.IsPathFullyQualified(indexRoot))
            throw new InvalidDataException("原项目目录无效。");
        ProjectMutationGate.VerifyNoPendingTransaction(root);
        AgentPaths.CheckProjectTree(root, token);
        var session = Open(root, OpenMode.Browse, token, indexRoot ?? root);
        if (session.Document.ProjectId != header.ProjectId || session.Assets.Count != header.AssetCount ||
            session.Lines.Count != header.DialogueCount || session.Lines.Count == 0 && session.Assets.Count == 0 ||
            !CoverageSummary.HasOutput(session))
            throw new InvalidDataException("项目索引不完整或只有诊断信息，请先检查提取结果。");
        return session;
    }

    public static ProjectSession OpenForBrowse(string folder, CancellationToken token = default) =>
        OpenForBrowse(folder, token, OpenMode.Browse);

    // Private preview only. Lines may be empty by design. The writer always reopens the full session.
    internal static ProjectSession OpenPatchAssets(string folder, CancellationToken token) =>
        OpenForBrowse(folder, token, OpenMode.PatchAssets);

    private static ProjectSession OpenForBrowse(string folder, CancellationToken token, OpenMode mode)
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
        using (lease) return Open(root, mode, token);
    }

    public static ProjectSession OpenForOutput(string folder, CancellationToken token = default) =>
        OpenVerifiedLinks(folder, OpenMode.Output, token);

    // Output validation can remove stale voices or invalidate source-bound readings. Retain only
    // fields that the validators can change, and only until validation completes.
    internal static ProjectSession OpenForPatch(string folder, CancellationToken token, out bool unchanged)
    {
        Func<bool>? stillCurrent = null;
        void Capture(ProjectSession session)
        {
            bool checkNames = session.Document.ScriptMessageSources is { Count: > 0 };
            bool checkReadings = checkNames || session.Document.Engine == SiglusGame.Engine;
            bool bruns = File.Exists(Path.Combine(folder, "诊断", BrunsVoiceCandidates.ReportName));
            var tracked = session.Lines.Where(row => bruns || checkNames || row.ExternalSpeaker != null ||
                row.VoicePaths.Count != 0 || row.ExternalVoiceAssetId != null || row.ScriptVoiceCandidateId != null ||
                (checkReadings && row.PatchReadings != null))
                .Select(row => new
                {
                    Row = row, Paths = row.VoicePaths.ToArray(), row.VoiceStatus, row.VoiceName, row.VoiceEvidence,
                    row.CandidateAssetId, row.Speaker, row.SpeakerEvidence, row.SpeakerBindingStatus,
                    row.Kind, row.Original, row.NativeSectionEvidence,
                    Readings = checkReadings ? row.PatchReadings?.ToArray() : null
                }).ToArray();
            stillCurrent = () => tracked.All(t => t.Paths.SequenceEqual(t.Row.VoicePaths) &&
                t.VoiceStatus == t.Row.VoiceStatus && t.VoiceName == t.Row.VoiceName && t.VoiceEvidence == t.Row.VoiceEvidence &&
                t.CandidateAssetId == t.Row.CandidateAssetId && t.Speaker == t.Row.Speaker &&
                t.SpeakerEvidence == t.Row.SpeakerEvidence && t.SpeakerBindingStatus == t.Row.SpeakerBindingStatus &&
                t.Kind == t.Row.Kind && t.Original == t.Row.Original && t.NativeSectionEvidence == t.Row.NativeSectionEvidence &&
                (t.Readings == null || t.Readings.SequenceEqual(t.Row.PatchReadings!)));
        }

        var project = Open(folder, OpenMode.Output, token, captureIndex: Capture);
        RecheckOutputLinks(project, token);
        unchanged = stillCurrent?.Invoke() == true;
        return project;
    }

    internal static ProjectSession OpenForVoiceAlignment(string folder, CancellationToken token) =>
        OpenVerifiedLinks(folder, OpenMode.VoiceAlignment, token);

    private static ProjectSession OpenVerifiedLinks(string folder, OpenMode mode, CancellationToken token)
    {
        var project = Open(folder, mode, token);
        RecheckOutputLinks(project, token);
        return project;
    }

    private static ProjectSession Open(string folder, OpenMode mode, CancellationToken token, string? indexRoot = null,
        bool diagnosis = false, DiagnosticTimings? metrics = null, Action<ProjectSession>? captureIndex = null)
    {
        token.ThrowIfCancellationRequested();
        bool browse = mode is OpenMode.Browse or OpenMode.PatchAssets;
        bool output = mode is OpenMode.Output or OpenMode.VoiceAlignment;
        bool verifyStaticScripts = mode != OpenMode.VoiceAlignment;
        folder = Path.GetFullPath(folder);
        if (File.Exists(folder)) folder = Path.GetDirectoryName(folder)!;
        if (ProjectCgJournal.Pending(folder))
            throw new InvalidDataException("项目有未完成的 CG 续合事务，请重新打开项目后重试。");
        var path = Path.Combine(folder, "bluebox.project.json");
        if (!File.Exists(path))
        {
            var imported = Import(folder, token);
            metrics?.IndexComplete(folder);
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
        string BrowsePath(string value)
        {
            if (indexRoot == null) return value;
            if (!Path.IsPathFullyQualified(value))
                throw new InvalidDataException("项目路径不是绝对路径，无法安全定位。");
            string resolved;
            if (SafeFiles.Within(value, folder)) resolved = Path.GetFullPath(value);
            else
            {
                if (!SafeFiles.Within(value, indexRoot))
                    throw new InvalidDataException("原有索引引用了项目外路径，无法安全定位。");
                resolved = SafeFiles.Child(folder, Path.GetRelativePath(indexRoot, value));
                session.BrowseIndexRoot = indexRoot;
            }
            SafeFiles.CheckProjectPath(folder, resolved);
            if (!File.Exists(resolved)) throw new InvalidDataException("新目录中的项目文件不完整，请核对资源和预览。");
            return resolved;
        }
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
                    if (indexRoot != null)
                    {
                        asset.RawPath = BrowsePath(asset.RawPath);
                        if (asset.PreviewPath.Length > 0) asset.PreviewPath = BrowsePath(asset.PreviewPath);
                    }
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
                    if (indexRoot != null || lines.MoveNext()) throw;
                    document.Notes.Add("中断留下的索引尾行已忽略，继续时将重做该条目。");
                    break;
                }
            }
        }
        var text = Path.Combine(folder, "文本", "台词与原语音.jsonl");
        if (mode == OpenMode.PatchAssets && !siglus && document.ScriptMessageSources is not { Count: > 0 } &&
            !File.Exists(Path.Combine(folder, "诊断", BrunsVoiceCandidates.ReportName)) &&
            CurrentDialogueIndex(document, text, token))
            return session;
        bool verifiedSiglusIndex = File.Exists(text) && ReadDialogueIndex(session, text, siglus, token);
        captureIndex?.Invoke(session);
        if (mode == OpenMode.PatchAssets) document.DialogueCount = session.Lines.Count;
        metrics?.IndexComplete(folder);
        if (indexRoot != null)
        {
            foreach (var line in session.Lines)
            {
                token.ThrowIfCancellationRequested();
                for (int i = 0; i < line.VoicePaths.Count; i++)
                    line.VoicePaths[i] = BrowsePath(line.VoicePaths[i]);
            }
            // This is only the in-memory view. Editing an index that still contains old absolute paths is unsafe.
            if (session.BrowseIndexRoot != null) session.Document.Imported = true;
        }
        var browseIndex = browse ? new BrowseProjectIndex(session) : null;
        session.BrowseIndex = browseIndex;
        RememberNativePathsWithoutHashes(session);
        // Alignment checks audio links here and reserves script reads for its bounded scanner.
        var staticEvidence = verifyStaticScripts && (document.ScriptMessageSources is { Count: > 0 } || siglus
            || (browse && document.ScriptResourceUses is { Count: > 0 } && StaticScenarioFiles.Profile(session) != null))
            ? new StaticScenarioEvidence(session, token) : null;
        if (browseIndex != null) browseIndex.ScenarioEvidence = staticEvidence;
        if (siglus) staticEvidence?.RecheckSiglusReadings(verifiedSiglusIndex);
        if (siglus && !verifyStaticScripts && !verifiedSiglusIndex && session.Lines.Count > 0)
            throw new InvalidDataException("Siglus 台词索引指纹未通过核验，无法试配语音。");
        var proof = new ScriptAudioProof(folder, token);
        proof.RecheckNativeLinks(session, staticEvidence, browseIndex, verifyStaticSource: verifyStaticScripts);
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
            if (output) proof.RecheckNativeLinks(session, staticEvidence, verifyStaticSource: verifyStaticScripts);
        }
        if (document.CoExtraction != null || !verifyStaticScripts)
            CoExtractionProject.RecheckExternalClaims(session, browse, token, diagnosis, metrics);
        metrics?.AudioComplete();
        browseIndex?.MarkPending(token);
        return session;
    }

    // Use only a complete, fingerprinted index. Legacy or edited files must still go through the
    // ordinary reader, including its normal exceptions for malformed rows and null records.
    private static bool CurrentDialogueIndex(ProjectDocument document, string path, CancellationToken token)
    {
        if (!File.Exists(path)) return document.DialogueCount == 0;
        if (document.DialogueCount < 0 || !CoExtractionPatchSnapshots.IsDigest(document.DialogueHash)) return false;
        var fields = DataJson.Options.GetTypeInfo(typeof(DialogueLine)).Properties
            .Where(p => p.Set != null).ToDictionary(p => p.Name, p => p.PropertyType, StringComparer.OrdinalIgnoreCase);
        using var input = File.OpenRead(path);
        using var sha = SHA256.Create();
        using var hashing = new CryptoStream(input, sha, CryptoStreamMode.Read);
        using var reader = new StreamReader(hashing, Encoding.UTF8, detectEncodingFromByteOrderMarks: true, bufferSize: 65536);
        int count = 0;
        while (reader.ReadLine() is { } row)
        {
            token.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(row)) continue;
            if (++count > document.DialogueCount) return false;
            // A matching hash alone cannot validate field types. Check simple values directly.
            // Complex claims use the same converters as the reader, without building a second session.
            try
            {
                using var parsed = JsonDocument.Parse(row);
                if (parsed.RootElement.ValueKind != JsonValueKind.Object) return false;
                foreach (var property in parsed.RootElement.EnumerateObject())
                {
                    if (!fields.TryGetValue(property.Name, out var type)) continue;
                    var value = property.Value;
                    if (type == typeof(string) && value.ValueKind == JsonValueKind.String) continue;
                    if (type == typeof(int) && value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out _)) continue;
                    if (type == typeof(bool) && value.ValueKind is JsonValueKind.True or JsonValueKind.False) continue;
                    if (value.ValueKind == JsonValueKind.Null) return false;
                    if (type == typeof(List<string>) && value.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var item in value.EnumerateArray())
                            if (item.ValueKind != JsonValueKind.String) return false;
                        continue;
                    }
                    _ = value.Deserialize(type, DataJson.Options);
                }
            }
            catch (JsonException) { return false; }
        }
        token.ThrowIfCancellationRequested();
        return count == document.DialogueCount && sha.Hash is { } digest && document.DialogueHash == Convert.ToHexString(digest);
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

    internal static void WriteAssetIndex(ProjectSession project, CoCommitIo? io = null){
        string index=SafeFiles.Child(project.Root,"assets.jsonl");ProjectOrganizer.CheckPath(project.Root,index);
        SafeFiles.WriteReplacement(index, output => {
            using var writer = new StreamWriter(output, leaveOpen: true);
            foreach (var asset in project.Assets)
            {
                writer.WriteLine(System.Text.Json.JsonSerializer.Serialize(asset, DataJson.LineOptions));
                io?.Advance();
            }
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
            if (line.VoicePaths.RemoveAll(path => !Available(path, native)) > 0 && line.AdditionalVoiceTracks != null)
                line.VoicePaths.Clear();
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
