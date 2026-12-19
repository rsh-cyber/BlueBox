using System.Security.Cryptography;
using System.Text;

namespace BlueBox.Core;

public sealed record IntakeIssue(string Code, string Field, string Message, int Count = 1,
    string Severity = "error", int? Record = null, int? InputLine = null, string? SourceScript = null, int? SourceLine = null);

public sealed record DialogueReview(string ReviewId, int Total, int Accepted, int Rejected,
    int Dialogue, int Narration, int Choices, int Other, int VoiceReferences, int UnresolvedVoices,
    IReadOnlyList<IntakeIssue> Issues)
{
    public bool CanProceed => Rejected == 0 && !Issues.Any(issue => issue.Severity == "error");
    public string? ManifestSha256 { get; init; }
    public string Scope => "核对普通台词字段、暂存引用和混合清单的规则覆盖。编译映射另见 binaryMappings。普通原文、音轨和整体覆盖须另核。";
    public string RuleVersion => DialogueChecks.Version;
}

// Historic counts must not mask a later patch or claim the current project is verified.
public sealed record OriginalIntake(int Declared, int Imported, int Rejected, string? PrimaryCode);

internal sealed record DialogueProblem(string Code, string Field, string Message);

internal static class DialogueChecks
{
    internal const string Version = "dialogue-v2";

    internal static string Kind(ExternalDialogueInput row) =>
        row.Kind ?? (string.IsNullOrWhiteSpace(row.Speaker) ? "narration" : "dialogue");

    internal static DialogueProblem? Check(ExternalDialogueInput row)
    {
        if (row.SourceLine <= 0) return new("invalid-line", "sourceLine", "行号必须大于 0。");
        if (string.IsNullOrWhiteSpace(row.Original)) return new("empty-text", "original", "台词原文不能为空。");
        if (Kind(row) is not ("narration" or "dialogue" or "script-text" or "system-text" or "test-text" or "credits-text" or "technical-text" or "choice"))
            return new("invalid-dialogue-kind", "kind", "台词类型不受支持。正文有说话人用 dialogue，旁白用 narration，选项用 choice。message 仅用于剧本规则或映射。其他可用类型为 script-text / system-text / test-text / credits-text / technical-text。");
        if (string.IsNullOrWhiteSpace(row.SourceScript)) return new("missing-script", "sourceScript", "脚本路径无效。");
        if (!ScriptWitnessAudit.SameReading(row.RawOriginal ?? row.Original, row.Original))
            return new("inconsistent-original", "rawOriginal", "rawOriginal 与 original 的换行转义无法对应。");
        return null;
    }

    // The fingerprint binds declarations and the candidate inventory, never a cached media verdict.
    internal static DialogueReview Review(string root, IReadOnlyList<ExternalAssetInput> files,
        IReadOnlyList<ExternalDialogueInput> lines, List<int> positions, string manifestHash, string dialogueHash,
        CancellationToken token)
    {
        using var id = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        void Include(string name) => id.AppendData(Encoding.UTF8.GetBytes(name + "\0"));
        Include(Version);
        Include(manifestHash);
        Include(dialogueHash);
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in files)
        {
            token.ThrowIfCancellationRequested();
            paths.Add(file.Path);
            Include(file.Path);
        }
        var totals = new Dictionary<(string Code, string Field), IntakeIssue>();
        var known = new HashSet<(string, int, string)>();
        var normalized = new Dictionary<string,string?>(StringComparer.Ordinal);
        int dialogue = 0, narration = 0, choices = 0, other = 0, voices = 0, unresolved = 0, rejected = 0;
        for (int i = 0; i < lines.Count; i++)
        {
            token.ThrowIfCancellationRequested();
            var item = lines[i];
            var issue = Check(item);
            string? relative = issue == null ? Resolve(item.SourceScript) : null;
            if (issue == null && relative == null)
                issue = new("invalid-script-path", "sourceScript", "脚本必须使用暂存区内的合法相对路径。");
            if (issue == null && !paths.Contains(relative!))
                issue = new("missing-script", "sourceScript", "暂存资产中未找到所引用的脚本，检查相对路径和 ignore。");
            string kind = Kind(item);
            if (issue == null && kind != "choice" && !known.Add((relative!.ToUpperInvariant(), item.SourceLine, item.Original!)))
                issue = new("duplicate-dialogue", "original", "同一来源与行号存在重复正文。");
            if (issue != null)
            {
                rejected++;
                Add(issue, "error");
                continue;
            }
            switch (kind)
            {
                case "dialogue": dialogue++; break;
                case "narration": narration++; break;
                case "choice": choices++; break;
                default: other++; break;
            }
            if (!string.IsNullOrEmpty(item.VoiceRelativePath))
            {
                voices++;
                if (Resolve(item.VoiceRelativePath) is not { } audio || !paths.Contains(audio))
                {
                    unresolved++;
                    Add(new("unresolved-voice", "voiceRelativePath", "找不到音轨或路径越界。正文和语音分开核验。"), "warning");
                }
            }
            void Add(DialogueProblem p, string severity)
            {
                var key = (p.Code, p.Field);
                if (totals.TryGetValue(key, out var prior)) totals[key] = prior with { Count = prior.Count + 1 };
                else totals[key] = new(p.Code, p.Field, p.Message, 1, severity, i + 1, positions[i] == 0 ? null : positions[i],
                    item.SourceScript is { Length: > 0 and <= 256 } script && Resolve(script) != null ? script : null, item.SourceLine);
            }
        }
        return new(Convert.ToHexString(id.GetHashAndReset()), lines.Count, lines.Count - rejected, rejected,
            dialogue, narration, choices, other, voices, unresolved,
            totals.Values.OrderBy(p => p.Severity != "error").ThenByDescending(p => p.Count).ToArray())
            { ManifestSha256 = manifestHash.Length == 0 ? null : manifestHash };

        string? Resolve(string path)
        {
            if (normalized.TryGetValue(path, out var found)) return found;
            try { return normalized[path] = ExternalIntake.Relative(root, SafeFiles.Child(root, path)); }
            catch (Exception error) when (ExternalIntake.IsInputFailure(error)) { return normalized[path] = null; }
        }
    }
}

internal sealed class DialogueDeclined(ScriptAcceptance? acceptance, int rejected, int imported)
    : Exception("严格入库发现文案拒收或剧本见证不一致，未发布项目。")
{
    internal ScriptAcceptance? Acceptance => acceptance;
    internal int Rejected => rejected;
    internal int Imported => imported;
}
