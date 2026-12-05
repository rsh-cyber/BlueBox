using System.Text.Json;
using System.Text.RegularExpressions;

namespace BlueBox.Core;

internal static partial class KagScript
{
    internal static class KagFlatPageAlignment
    {
        private static readonly Regex LabelName = new(@"\A[A-Za-z0-9_.-]+\z", RegexOptions.CultureInvariant);
        private static readonly Regex DynamicCaption = new(@"\A&(?:f|tf|sf)\." + FlowIdentifier + @"\z", RegexOptions.CultureInvariant);
        private static readonly HashSet<string> PageFormatting = new(StringComparer.Ordinal)
            { "r", "hr", "indent", "endindent", "font", "resetfont", "ruby", "style", "resetstyle" };

        private sealed record Bookmark(string Name, string Caption, int Line, int Depth)
        {
            internal string Signature => Name + "|" + Caption;
        }
        private sealed record Page(string Section, string Marker, string End, string[] Shape, DialogueLine[] Rows, DialogueLine? Cue);
        private sealed record ScriptPages(string[] Sections, Page?[] Slots);

        internal static HashSet<string> AdjacentBookmarks(string body, CancellationToken token)
        {
            if (!body.Contains("|&", StringComparison.Ordinal)) return [];
            var syntax = ScanBookmarks(body.ReplaceLineEndings("\n").Split('\n'), token);
            return syntax == null ? [] : RepeatedBookmarks(syntax.Value.Bookmarks, syntax.Value.Targets) ?? [];
        }

        internal static void AddPairs(StructuralSource syntax, AssetRecord original, List<DialogueLine> originalRows,
            AssetRecord patch, List<DialogueLine> patchRows, List<(DialogueLine, DialogueLine, string)> anchors,
            List<(DialogueLine, DialogueLine, string)> structural, Func<DialogueLine, bool> verifiedAudio, CancellationToken token)
        {
            var left = Read(syntax, original, originalRows, token);
            var right = Read(syntax, patch, patchRows, token);
            if (left == null || right == null || !left.Sections.SequenceEqual(right.Sections, StringComparer.Ordinal)) return;
            var occupiedLeft = anchors.Concat(structural).Select(pair => pair.Item1).ToHashSet();
            var occupiedRight = anchors.Concat(structural).Select(pair => pair.Item2).ToHashSet();
            var oldCues = originalRows.Where(row => row.VoiceName.Length > 0).ToLookup(row => row.VoiceName, KagNames);
            var newCues = patchRows.Where(row => row.VoiceName.Length > 0).ToLookup(row => row.VoiceName, KagNames);
            var translated = right.Slots.OfType<Page>().Where(page => page.Cue != null).ToLookup(page => page.Cue!.VoiceName, KagNames);

            foreach (var source in left.Slots.OfType<Page>())
            {
                token.ThrowIfCancellationRequested();
                if (source.Cue is not { } voice || oldCues[voice.VoiceName].Count() != 1 || newCues[voice.VoiceName].Count() != 1 ||
                    translated[voice.VoiceName].SingleOrDefault() is not { Cue: { } reading } target ||
                    voice.VoicePaths.Count != 1 || reading.VoicePaths.Count != 1 ||
                    !KagNames.Equals(voice.VoicePaths[0], reading.VoicePaths[0]) || !verifiedAudio(voice) || !verifiedAudio(reading) ||
                    !SamePage(source, target) || Array.IndexOf(source.Rows, voice) != Array.IndexOf(target.Rows, reading) ||
                    occupiedLeft.Contains(voice) || occupiedRight.Contains(reading)) continue;
                var proof = $"XP3 根层条目与底本唯一同名 · KAG 存档标记 {source.Marker} · " +
                    $"同一完整页的唯一语音引用 {voice.VoiceName}，实际音轨与导出指纹一致";
                anchors.Add((voice, reading, proof));
                occupiedLeft.Add(voice);
                occupiedRight.Add(reading);
            }
        }

        private static bool SamePage(Page source, Page patch) => source.Section == patch.Section && source.Marker == patch.Marker &&
            source.End == patch.End && source.Shape.SequenceEqual(patch.Shape, StringComparer.Ordinal) &&
            source.Rows.Length == patch.Rows.Length && source.Rows.Zip(patch.Rows).All(pair =>
                pair.First.Kind == pair.Second.Kind && (pair.First.Speaker.Length == 0) == (pair.Second.Speaker.Length == 0) &&
                pair.First.SpeakerBindingStatus == pair.Second.SpeakerBindingStatus);

        private static ScriptPages? Read(StructuralSource syntax, AssetRecord asset, List<DialogueLine> rows, CancellationToken token)
        {
            if (syntax.Body(asset.Id) is not { } body) return null;
            var lines = body.ReplaceLineEndings("\n").Split('\n');
            var byLine = rows.ToLookup(row => row.SourceLine - 1);
            if (ScanBookmarks(lines, token) is not { } labels ||
                RepeatedBookmarks(labels.Bookmarks, labels.Targets) is not { Count: > 0 } repeated) return null;
            var pages = new List<Page?>();
            var sections = new List<string>();
            string section = "";
            var bookmarks = labels.Bookmarks;
            for (int i = 0; i < bookmarks.Count; i++)
            {
                var marker = bookmarks[i];
                if (!repeated.Contains(marker.Name))
                {
                    section = marker.Name;
                    sections.Add(section);
                    continue;
                }
                int end = i + 1 < bookmarks.Count ? bookmarks[i + 1].Line : lines.Length;
                pages.Add(marker.Depth == 0 && section.Length != 0
                    ? ReadPage(syntax, asset.Id, lines, byLine, marker, section, end) : null);
            }
            return new(sections.ToArray(), pages.ToArray());
        }

        private static (List<Bookmark> Bookmarks, HashSet<string> Targets)? ScanBookmarks(string[] lines, CancellationToken token)
        {
            var bookmarks = new List<Bookmark>();
            var targets = new HashSet<string>(KagNames);
            int depth = 0;
            string opaque = "";
            for (int i = 0; i < lines.Length; i++)
            {
                token.ThrowIfCancellationRequested();
                string line = lines[i].Trim();
                if (line.Length == 0 || line[0] == ';') continue;
                if (opaque.Length == 0 && line[0] == '*')
                {
                    var label = line[1..].Split('|', 2);
                    if (!LabelName.IsMatch(label[0])) return null;
                    bookmarks.Add(new(label[0], label.Length == 2 ? label[1].Trim() : "", i, depth));
                    continue;
                }
                foreach (var tag in Tokens(line))
                {
                    if (opaque.Length > 0)
                    {
                        if (tag.Name == opaque) opaque = "";
                        continue;
                    }
                    if (tag.Name is "macro" or "ignore" or "iscript")
                    {
                        opaque = tag.Name == "iscript" ? "endscript" : "end" + tag.Name;
                        continue;
                    }
                    if (tag.Name == "if") depth++;
                    if (tag.Name == "endif" && --depth < 0) return null;
                    string target = Value(tag, "target");
                    if (target.StartsWith('*')) targets.Add(target[1..]);
                }
            }
            return depth == 0 && opaque.Length == 0 ? (bookmarks, targets) : null;
        }

        private static HashSet<string>? RepeatedBookmarks(List<Bookmark> bookmarks, HashSet<string> targets)
        {
            var repeated = new HashSet<string>(KagNames);
            foreach (var group in bookmarks.GroupBy(b => b.Name, KagNames).Where(g => g.Skip(1).Any()))
            {
                var first = group.First();
                if (targets.Contains(first.Name) || !DynamicCaption.IsMatch(first.Caption) ||
                    group.Any(b => b.Signature != first.Signature)) return null;
                repeated.Add(first.Name);
            }
            return repeated;
        }

        private static Page? ReadPage(StructuralSource syntax, string id, string[] lines,
            ILookup<int, DialogueLine> byLine, Bookmark marker, string section, int end)
        {
            var shape = new List<string>();
            var rows = new List<DialogueLine>();
            for (int lineNo = marker.Line + 1; lineNo < Math.Min(end, marker.Line + 65); lineNo++)
            {
                string line = lines[lineNo].Trim();
                if (line.Length == 0 || line[0] == ';') continue;
                rows.AddRange(byLine[lineNo]);
                string? ending = null;
                foreach (var tag in Tokens(line))
                {
                    if (tag.Name.Length == 0 && tag.Data.Trim().Length > 0 && ending == null)
                    {
                        shape.Add("text");
                        continue;
                    }
                    if (tag.Name.Length == 0 && tag.Data.Trim().Length == 0) continue;
                    if (ending == null && ExactArgs(tag) && syntax.FlatPageEnd(id, tag.Name) is { } pageEnd)
                    {
                        if (rows.Count == 0) return null;
                        ending = pageEnd;
                        continue;
                    }
                    if (PageFormatting.Contains(tag.Name) && syntax.FlatMacroDigest(id, tag.Name) == null &&
                        StructuralArguments(tag, out var formatting))
                    {
                        shape.Add(tag.Name + " " + JsonSerializer.Serialize(formatting));
                        continue;
                    }
                    if (ending != null || rows.Count > byLine[lineNo].Count()) return null;
                    if (tag.Name == "eval" && ExactArgs(tag, "exp") && TryFlowAssignment(tag, out var key, out var expression) &&
                        key.StartsWith("tf.", StringComparison.Ordinal) && FlowLiteral(expression).Type != ValueType.Unknown)
                    {
                        shape.Add("eval " + key);
                        continue;
                    }
                    if (TryReplay(tag, out var replay))
                    {
                        shape.Add(tag.Name + " " + replay.Operation + " " + Key(replay.Storage));
                        continue;
                    }
                    if (syntax.FlatMacroDigest(id, tag.Name) is { } digest && StructuralArguments(tag, out var parameters))
                    {
                        shape.Add(digest + " " + JsonSerializer.Serialize(parameters));
                        continue;
                    }
                    return null;
                }
                if (ending == null) continue;
                var referenced = rows.Where(row => row.VoiceName.Length > 0 || row.VoiceCall != null).Take(2).ToArray();
                if (referenced.Length > 1 || rows.Any(row => row.SourceLine < marker.Line + 2 || row.SourceLine > lineNo + 1 ||
                    row.SpeakerBindingStatus is "unresolved" or "conflict" or "missing")) return null;
                return new(section, marker.Signature, ending, shape.ToArray(), rows.ToArray(), referenced.SingleOrDefault());
            }
            return null;
        }
    }
}
