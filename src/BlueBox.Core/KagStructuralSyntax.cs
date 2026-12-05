using System.Text.Json;

namespace BlueBox.Core;

internal static partial class KagScript
{
    internal sealed class StructuralSource(ProjectSession project, IEnumerable<(AssetRecord Asset, string Body)> scripts, CancellationToken token,
        Func<string, string, string?>? flatPageEnd = null, Func<string, string, string?>? flatMacroDigest = null)
    {
        private readonly Dictionary<string, string> bodies = scripts.ToDictionary(s => s.Asset.Id, s => s.Body, StringComparer.OrdinalIgnoreCase);
        private readonly Lazy<StructuralPageEnds> endings = new(() =>
            new StructuralPageEnds(scripts.Select(s => (s.Asset.Package, s.Asset.Name, s.Body)), token));
        private readonly Dictionary<string, bool> originalPackages = new(StringComparer.OrdinalIgnoreCase);

        internal string? Body(string id) => bodies.GetValueOrDefault(id);
        internal Func<string, string?> PageEnds(string originalPackage, string patchPackage) => endings.Value.ForPair(originalPackage, patchPackage);
        internal Func<string, bool> RoleTags(string originalPackage, string patchPackage) => endings.Value.RolesForPair(originalPackage, patchPackage);
        internal bool HasMacroBinding(string tag) => endings.Value.HasMacroBinding(tag);
        internal string? FlatPageEnd(string id, string tag) => flatPageEnd?.Invoke(id, tag);
        internal string? FlatMacroDigest(string id, string tag) => flatMacroDigest?.Invoke(id, tag);

        internal bool HasOriginalProvenance(AssetRecord asset)
        {
            if (asset.IsLooseScenario || !asset.Package.EndsWith(".xp3", StringComparison.OrdinalIgnoreCase) ||
                !Path.IsPathFullyQualified(project.Document.SourceRoot)) return false;
            if (originalPackages.TryGetValue(asset.Package, out bool found)) return found;
            bool valid = false;
            try
            {
                string path = SafeFiles.Child(project.Document.SourceRoot, asset.Package);
                if (project.Document.SourceFingerprints.TryGetValue(path, out var fingerprint) &&
                    fingerprint is { Length: 64 } && fingerprint.All(char.IsAsciiHexDigit))
                {
                    // A project can be opened offline using its recorded provenance and the verified script bytes.
                    valid = !Directory.Exists(project.Document.SourceRoot);
                    if (!valid)
                    {
                        token.ThrowIfCancellationRequested();
                        ProjectOrganizer.CheckPath(project.Document.SourceRoot, path);
                        valid = SafeFiles.HashFile(path).Equals(fingerprint, StringComparison.OrdinalIgnoreCase);
                    }
                }
            }
            catch (Exception e) when (e is IOException or InvalidDataException or ArgumentException or UnauthorizedAccessException) { }
            return originalPackages[asset.Package] = valid;
        }
    }

    internal enum StructuralKind { Page, Control, Speaker, Voice, Obstruction }
    internal sealed record StructuralElement(int Line, StructuralKind Kind, string Key, DialogueLine? Row = null, bool Landmark = false);
    internal sealed record StructuralLabel(string Name, int Line, List<StructuralElement> Elements)
    {
        internal int EndLine { get; set; }
    }

    private static readonly HashSet<string> StructuralControls = new(StringComparer.Ordinal)
    {
        "image", "freeimage", "backlay", "layopt", "trans", "wt", "position", "current",
        "playbgm", "stopbgm", "fadeinbgm", "fadeoutbgm", "wb", "bgmopt",
        "playse", "stopse", "fadeinse", "fadeoutse", "ws", "seopt", "wait", "cm", "ct", "er", "locate"
    };
    private static readonly HashSet<string> StructuralMedia = new(StringComparer.Ordinal)
        { "image", "playbgm", "fadeinbgm", "playse", "fadeinse" };

    internal static List<StructuralLabel>? ReadStructure(string body, List<DialogueLine> rows, HashSet<DialogueLine> voices,
        Func<string, string?> pageEnd, Func<string, bool> roleTag, Func<string, bool> hasMacroBinding, CancellationToken token)
    {
        var labels = new List<StructuralLabel>();
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var byLine = rows.ToLookup(row => row.SourceLine);
        var cueLines = voices.Where(row => row.VoiceCall != null && row.VoiceCall.Script == row.SourceScript && row.VoiceCall.Line < row.SourceLine)
            .ToLookup(row => row.VoiceCall!.Line);
        using var script = new StringReader(body);
        StructuralLabel? label = null;
        string block = "";
        int number = 0, depth = 0;
        bool displayOpen = false;
        while (script.ReadLine() is { } raw)
        {
            token.ThrowIfCancellationRequested();
            number++;
            string line = raw.Trim();
            if (line.Length == 0 || line.StartsWith(';')) continue;
            if (block.Length == 0 && line.StartsWith('*'))
            {
                string name = line[1..].Split('|', 2)[0].Trim();
                if (name.Length is 0 or > 256 || name.Any(c => char.IsWhiteSpace(c) || char.IsControl(c) || "&%[]*".Contains(c)) || !names.Add(name))
                    return null;
                if (label != null) label.EndLine = number;
                label = new(name, number, []);
                if (depth != 0 || displayOpen) label.Elements.Add(new(number, StructuralKind.Obstruction, "label-in-open-context"));
                labels.Add(label);
                continue;
            }

            var terms = Tokens(line).Where(t => t.Name.Length > 0 || t.Data.Length == 0 || !string.IsNullOrWhiteSpace(t.Data)).ToArray();
            if (block.Length == 0 && terms.Any(t => t.Name.Length == 0 && t.Data.Length == 0))
            {
                label?.Elements.Add(new(number, StructuralKind.Obstruction, "malformed-command"));
                terms = terms.Where(t => t.Name.Length > 0 || t.Data.Length > 0).ToArray();
            }
            var display = byLine[number].Take(2).ToArray();
            if (block.Length == 0 && depth == 0 && terms.Length is 2 or 3 && terms[0].Name.Length == 0 &&
                ExactArgs(terms[1]) && pageEnd(terms[1].Name) is { } ending &&
                (terms.Length == 2 || terms[2].Name == "r" && ExactArgs(terms[2]) && !hasMacroBinding("r")))
            {
                if (!displayOpen && display.Length == 1 && display[0].KagLabel == label?.Name &&
                    terms[0].Data.Trim().Equals(display[0].Original, StringComparison.Ordinal))
                    label?.Elements.Add(new(number, StructuralKind.Page, ending + (terms.Length == 3 ? "/r" : ""), display[0]));
                else label?.Elements.Add(new(number, StructuralKind.Obstruction, "incomplete-page"));
                displayOpen = false;
                continue;
            }

            if (block.Length == 0 && terms.Any(t => t.Name.Length == 0))
            {
                label?.Elements.Add(new(number, StructuralKind.Obstruction, "incomplete-page"));
                if (depth == 0) displayOpen = !terms.Any(t => t.Name.Length > 0 && ExactArgs(t) && pageEnd(t.Name) != null);
            }
            var nextVoice = cueLines[number].Take(2).ToArray();
            foreach (var term in terms)
            {
                if (block.Length > 0)
                {
                    if (term.Name == block) block = "";
                    continue;
                }
                if (term.Name.Length == 0) continue;
                if (term.Name is "macro" or "ignore" or "iscript")
                {
                    label?.Elements.Add(new(number, StructuralKind.Obstruction, term.Name));
                    block = term.Name == "iscript" ? "endscript" : "end" + term.Name;
                    continue;
                }
                if (term.Name == "if") depth++;
                if (depth > 0 || term.Name is ("else" or "elsif" or "endif"))
                {
                    label?.Elements.Add(new(number, StructuralKind.Obstruction, "conditional-flow"));
                    if (term.Name == "endif")
                    {
                        if (depth == 0) return null;
                        depth--;
                    }
                    continue;
                }
                if (ExactArgs(term) && pageEnd(term.Name) != null)
                {
                    displayOpen = false;
                    if (display.Length == 0) label?.Elements.Add(new(number, StructuralKind.Obstruction, "empty-page"));
                    continue;
                }
                if (term.Name == "r" && ExactArgs(term) && display.Length == 0 && !hasMacroBinding("r")) continue;
                if (!StructuralArguments(term, out var args))
                {
                    label?.Elements.Add(new(number, StructuralKind.Obstruction, "dynamic-or-malformed-command"));
                    continue;
                }
                if (term.Name is "speaker" or "name" && args.Count == 1 && args.GetValueOrDefault("name") is { Length: > 0 } speaker)
                {
                    label?.Elements.Add(roleTag(term.Name)
                        ? new(number, StructuralKind.Speaker, term.Name + "\t" + speaker)
                        : new(number, StructuralKind.Obstruction, "unverified-speaker-command"));
                    continue;
                }
                string fields = term.Name + " " + JsonSerializer.Serialize(args);
                if (nextVoice.Length == 1 && IsStructuralVoice(term, args, nextVoice[0]) &&
                    (term.Name == "playse" ? !hasMacroBinding("playse") : roleTag(term.Name)))
                {
                    label?.Elements.Add(new(number, StructuralKind.Voice, fields, nextVoice[0]));
                    continue;
                }
                bool media = StructuralMedia.Contains(term.Name) && args.GetValueOrDefault("storage") is { } storage && SafeLiteral(storage);
                if (StructuralControls.Contains(term.Name) && !hasMacroBinding(term.Name) && !LooksLikeVoice(term.Name, args))
                {
                    label?.Elements.Add(new(number, StructuralKind.Control, fields, Landmark: media));
                    if (term.Name is "cm" or "ct" or "er") displayOpen = false;
                }
                else label?.Elements.Add(new(number, StructuralKind.Obstruction, term.Name == "invalid" ? "malformed-command" : term.Name));
            }
        }
        if (label != null) label.EndLine = number + 1;
        return block.Length == 0 && depth == 0 ? labels : null;
    }

    private static bool StructuralArguments(Token term, out SortedDictionary<string, string> values)
    {
        values = new(StringComparer.Ordinal);
        if (term.Name == "invalid" || term.Data.Contains('`') || Attribute.Replace(term.Data, "").Trim().Length != 0)
            return false;
        foreach (System.Text.RegularExpressions.Match match in Attribute.Matches(term.Data))
        {
            string key = match.Groups[1].Value.ToLowerInvariant();
            string value = match.Groups[2].Success ? match.Groups[2].Value : match.Groups[3].Success ? match.Groups[3].Value : match.Groups[4].Value;
            if (key is "cond" or "exp" || value.IndexOfAny(['&', '%', '`']) >= 0 || value.Any(char.IsControl) || !values.TryAdd(key, value))
                return false;
        }
        return true;
    }

    private static bool IsStructuralVoice(Token term, SortedDictionary<string, string> arguments, DialogueLine row)
    {
        string? name = term.Name switch { "voice" => "file", "playse" => "storage", _ => null };
        return name != null && (term.Name != "voice" || arguments.Count == 1) && row.VoiceName.Length > 0 &&
            arguments.TryGetValue(name, out string? reference) &&
            string.Equals(reference, row.VoiceName, StringComparison.OrdinalIgnoreCase);
    }

    private static bool LooksLikeVoice(string name, SortedDictionary<string, string> args) => name == "playse" &&
        args.GetValueOrDefault("storage", "").Replace('\\', '/').Split('/').SkipLast(1).Contains("voice", StringComparer.OrdinalIgnoreCase);
}
