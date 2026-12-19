using System.Text;

namespace BlueBox.Core;

// A name followed by a message is a lead, never an attribution. Only consume mappings
// rechecked by ScriptMapAudit in the current diagnosis. Never modify dialogue or voice data.
internal static class SpeakerCandidates
{
    private static readonly HashSet<string> Reserved = new(StringComparer.OrdinalIgnoreCase)
    {
        "unknown", "narrator", "system", "menu", "save", "load", "skip", "auto", "back", "start", "end",
        "未知", "不明", "旁白", "系统", "系統", "菜单", "選項", "存档", "读档", "メニュー", "ナレーション",
        "セーブ", "ロード", "システム", "スキップ", "オート", "戻る"
    };

    internal sealed record Candidate(string Name, string SourceScript, string WitnessScript, int LabelLine,
        int MessageLine, int LabelOffset, int MessageOffset, int GapBytes, string Confidence, string Evidence);
    internal sealed record Report(string State, int Total, int Labels, int AmbiguousLabels, int WithoutCandidate,
        int ExternalMessages, int AlreadyNamed, int DetailSkip, bool Truncated, int? NextDetailSkip, List<Candidate> Items)
    {
        public string Scope => "仅按同一编译映射内相邻的姓名标签与正文提出候选。位置指向见证行和展开原件偏移。引号只增强线索，人物与语音均未绑定。";
    }

    internal static Report? Inspect(ProjectSession project, ScriptMappingReview? verification,
        int skip, int limit, CancellationToken token)
    {
        if (project.Document.CoExtraction?.ScriptMaps is not { Length: > 0 } maps) return null;
        if (verification?.State != "mapped")
            return new("conflict", 0, 0, 0, 0, 0, 0, skip, false, null, []);

        var known = project.Lines.Where(row => row.Speaker.Length != 0 || row.DeclaredSpeaker is { Length: > 0 } ||
            row.ExternalSpeaker != null || row.SpeakerBindingStatus is "conflict" or "narrator" || row.PatchOnly)
            .ToLookup(row => row.SourceScript, row => row.SourceLine, StringComparer.OrdinalIgnoreCase);
        int total = 0, labels = 0, ambiguous = 0, eligible = 0, external = 0, named = 0;
        var items = new List<Candidate>(limit);
        foreach (var map in maps)
        {
            token.ThrowIfCancellationRequested();
            string witness = map.WitnessScript.Replace('\\', '/');
            var excluded = known[witness].ToHashSet();
            var entries = map.Entries;
            for (int i = 0; i < entries.Length; i++)
            {
                var row = entries[i];
                if ((i & 255) == 0) token.ThrowIfCancellationRequested();
                if (map.Encoding == "external")
                {
                    if (row.Kind == "message") external++;
                    continue;
                }
                if (row.Kind == "message")
                {
                    if (excluded.Contains(row.SourceLine)) named++;
                    else eligible++;
                }
                if (!IsLabel(row)) continue;
                labels++;
                string name = row.Text.Trim()[1..^1].Trim();
                if (!IsName(name) || (i > 0 && IsLabel(entries[i - 1])) ||
                    (i + 1 < entries.Length && IsLabel(entries[i + 1])))
                {
                    ambiguous++;
                    continue;
                }
                if (i + 1 == entries.Length || entries[i + 1] is not { Kind: "message" } message ||
                    excluded.Contains(message.SourceLine)) continue;
                var last = row.Spans[^1];
                int gap = message.Spans[0].Offset - (last.Offset + last.Length);
                // Adjacent witness lines may skip a large block of commands in the original.
                if (gap is < 0 or > 256) continue;
                if (total++ < skip || items.Count >= limit) continue;
                bool quoted = message.Text.TrimStart()[0] is '「' or '『' or '“' or '"';
                items.Add(new(name, map.SourceScript.Replace('\\', '/'), witness, row.SourceLine, message.SourceLine,
                    row.Spans[0].Offset, message.Spans[0].Offset, gap,
                    quoted ? "medium" : "low", quoted ? "adjacent-label-quoted-message" : "adjacent-label-message"));
            }
        }
        int end = skip + items.Count;
        return new(total > 0 ? "candidates" : "unknown", total, labels, ambiguous, eligible - total, external, named,
            skip, end < total, end < total && items.Count > 0 ? end : null, items);
    }

    private static bool IsLabel(ScriptMapEntry row) => row.Kind == "system" && row.Text.Trim() is
        ['【', .., '】'] or ['[', .., ']'] or ['〔', .., '〕'];

    private static bool IsName(string text)
    {
        if (text.Length is 0 or > 32 || Reserved.Contains(text)) return false;
        bool hasLetter = false;
        foreach (var rune in text.EnumerateRunes())
        {
            if (Rune.IsLetter(rune)) hasLetter = true;
            else if (!Rune.IsDigit(rune) && rune.Value is not (' ' or '　' or '·' or '・' or '-' or '\'' or '’'))
                return false;
        }
        return hasLetter;
    }
}
