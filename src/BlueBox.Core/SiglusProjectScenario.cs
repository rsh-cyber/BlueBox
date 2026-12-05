using System.Globalization;

namespace BlueBox.Core;

internal sealed record SiglusPairingReport(int OriginalScenes, int PatchScenes, string OriginalEncoding, string PatchEncoding,
    bool CatalogsMatch, int StructureMatches, int OriginalDisplays, int PatchDisplays, int AlignedDisplays,
    int ChangedPairs, int UnchangedPairs, int OriginalOnly, int PendingPatchDisplays);

internal static class SiglusProjectScenario
{
    internal const string PairEvidence = "Siglus 同根场景索引 · 同名同序 · 编译指令、分支和字符串槽位一致";
    private const int MaxEmittedCharacters = 32 * 1024 * 1024;
    private sealed record Edition(StaticScenarioSource Source, SiglusCompiledScene Scene);

    internal static void Read(StaticScenarioContext context)
    {
        var original = new List<Edition>();
        var patch = new List<Edition>();
        foreach (var source in context.Sources)
        {
            context.Token.ThrowIfCancellationRequested();
            if (!SiglusCompiledScene.TryParse(source.Data, out var scene, out string issue))
                context.Reject(source, issue);
            else
            {
                context.Parsed(source);
                (source.Overlay == null ? original : patch).Add(new(source, scene));
            }
        }
        original.Sort(ByOrdinal);
        patch.Sort(ByOrdinal);
        bool catalogsMatch = context.HasCompleteSiglusSceneLayers(original.Count, patch.Count) &&
            original.Zip(patch).All(pair => pair.First.Source.Asset.ArchiveIndex == pair.Second.Source.Asset.ArchiveIndex &&
                StaticScenarioFiles.Names.Equals(pair.First.Source.Member, pair.Second.Source.Member));
        if (!catalogsMatch && patch.Count > 0)
            context.Pending("原版与汉化场景目录的数量、同名索引或完整性待核。");
        var originalEncoding = EncodingOf(original);
        var patchEncoding = EncodingOf(patch);
        int structures = 0, originals = 0, translations = 0, aligned = 0, changed = 0, unchanged = 0, pending = 0;
        var pairedSlots = new HashSet<(string Script, int Instruction)>();
        int remainingCharacters = MaxEmittedCharacters;

        for (int index = 0; index < original.Count; index++)
        {
            var basis = original[index];
            var lines = ReadEdition(context, basis, originalEncoding);
            originals += lines.Count;
            Edition? localized = catalogsMatch ? patch[index] : null;
            if (localized != null && !basis.Scene.MatchesStructure(localized.Scene))
            {
                context.Pending(basis.Source.Member + " · 汉化版编译指令、跳转或字符串槽位结构不一致。");
                localized = null;
            }
            if (localized != null) structures++;
            var patchSlots = localized == null ? null :
                SiglusScenario.Read(localized.Scene, context.Token, patchEncoding).Lines.ToDictionary(line => line.InstructionOffset);
            foreach (var line in lines)
            {
                if (!Reserve(line)) continue;
                var row = Add(context, basis, line);
                if (line.Voice is { } cue)
                {
                    string raw = cue.Number.ToString(CultureInfo.InvariantCulture);
                    string member = context.SiglusVoiceMember(cue.Number);
                    string operation = "Siglus " + cue.Operation + " · KOE " + raw +
                        (cue.CharacterNumber is int character ? " · 角色槽 " + character.ToString(CultureInfo.InvariantCulture) : "");
                    context.Use(basis.Source, member, "语音", operation, cue.Offset, row, lineNumber: line.SourceLine, rawId: raw);
                }
                if (localized == null || patchSlots == null ||
                    !patchSlots.TryGetValue(line.InstructionOffset, out var translation) ||
                    (line.StringSlot, line.NameSlot, line.SourceLine, line.ReadFlag) !=
                    (translation.StringSlot, translation.NameSlot, translation.SourceLine, translation.ReadFlag))
                {
                    if (localized != null)
                        context.Pending(Location(basis, line) + " · 汉化显示槽为空、缺失或待核。");
                    continue;
                }
                bool same = line.Text == translation.Text && line.Speaker == translation.Speaker;
                if (!same && !Reserve(translation)) continue;
                pairedSlots.Add((localized.Source.Asset.Id, translation.InstructionOffset));
                aligned++;
                if (same) unchanged++;
                else
                {
                    row.PatchReadings = [Reading(localized, translation, PairEvidence)];
                    changed++;
                }
            }
        }

        foreach (var localized in patch)
        {
            var lines = ReadEdition(context, localized, patchEncoding);
            translations += lines.Count;
            foreach (var line in lines)
            {
                if (pairedSlots.Contains((localized.Source.Asset.Id, line.InstructionOffset)) || !Reserve(line)) continue;
                var row = Add(context, localized, line);
                row.PatchOnly = true;
                row.PatchReadings = [Reading(localized, line, "Siglus 汉化场景 · 原版显示槽位待核")];
                pending++;
            }
        }
        context.SiglusPairing = new(original.Count, patch.Count, originalEncoding.ToString(), patchEncoding.ToString(),
            catalogsMatch, structures, originals, translations, aligned, changed, unchanged, originals - aligned, pending);

        bool Reserve(SiglusDisplayLine line)
        {
            int count = line.Text.Length + line.Speaker.Length;
            if (count > remainingCharacters)
            {
                context.Pending("Siglus 文案达到项目字数预算，其余原件已保留待核。");
                return false;
            }
            remainingCharacters -= count;
            return true;
        }
    }

    private static int ByOrdinal(Edition left, Edition right) => Nullable.Compare(left.Source.Asset.ArchiveIndex, right.Source.Asset.ArchiveIndex);

    private static SiglusStringEncoding EncodingOf(IEnumerable<Edition> editions) =>
        editions.Aggregate(SiglusStringEncoding.Either, (allowed, edition) => allowed & edition.Scene.StringEncodings);

    private static IReadOnlyList<SiglusDisplayLine> ReadEdition(StaticScenarioContext context, Edition edition, SiglusStringEncoding allowed)
    {
        var parsed = SiglusScenario.Read(edition.Scene, context.Token, allowed);
        foreach (string issue in parsed.Pending) context.Pending(edition.Source.Asset.Id + " · " + issue);
        return parsed.Lines;
    }

    private static DialogueLine Add(StaticScenarioContext context, Edition edition, SiglusDisplayLine line)
    {
        string evidence = Location(edition, line) +
            (line.NameOffset is int name ? $" · CD_NAME 0x{name:X} 槽 {line.NameSlot}" : "") + $" · 读档槽 {line.ReadFlag}";
        var row = context.AddLine(edition.Source, line.Text, line.Speaker, line.Offset, line.SourceLine,
            Path.GetFileNameWithoutExtension(edition.Source.Member), evidence, line.Kind);
        row.SourceScope = evidence;
        return row;
    }

    private static PatchReading Reading(Edition edition, SiglusDisplayLine line, string proof) =>
        new(line.Text, line.Speaker, edition.Source.Asset.Id, Location(edition, line), line.SourceLine, proof);

    private static string Location(Edition edition, SiglusDisplayLine line) =>
        $"{edition.Source.Member} · CD_TEXT 0x{line.Offset:X} · 指令 +0x{line.InstructionOffset:X} · UTF-16LE 槽 {line.StringSlot} @0x{line.StringOffset:X}";
}
