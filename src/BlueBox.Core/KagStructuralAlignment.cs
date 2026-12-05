using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using static BlueBox.Core.KagScript;

namespace BlueBox.Core;

internal static class KagStructuralAlignment
{
    internal const string EvidencePrefix = "KAG 区间结构";

    internal sealed record Interval(string Original, string Patch, string? Label, string Method, string Result,
        int OriginalStart, int OriginalEnd, int PatchStart, int PatchEnd, int OriginalPages, int PendingPages,
        string? LeftCue = null, string? RightCue = null, string? SkeletonSha256 = null);

    private sealed record Boundary(DialogueLine Original, DialogueLine Patch);

    private sealed class Speakers(IEnumerable<Boundary> anchors)
    {
        private readonly ILookup<string, string> forward = anchors.Where(HasSpeaker).ToLookup(x => x.Original.Speaker, x => x.Patch.Speaker, StringComparer.Ordinal);
        private readonly ILookup<string, string> reverse = anchors.Where(HasSpeaker).ToLookup(x => x.Patch.Speaker, x => x.Original.Speaker, StringComparer.Ordinal);

        private static bool HasSpeaker(Boundary anchor) => anchor.Original.Speaker.Length > 0 && anchor.Patch.Speaker.Length > 0;

        internal bool Match(string original, string patch)
        {
            if (original.Length == 0 || patch.Length == 0) return original == patch;
            return (forward.Contains(original) || reverse.Contains(patch))
                ? forward[original].Distinct(StringComparer.Ordinal).SequenceEqual([patch]) && reverse[patch].Distinct(StringComparer.Ordinal).SequenceEqual([original])
                : original == patch;
        }
    }

    internal static List<(DialogueLine, DialogueLine, string)> Align(StructuralSource syntax, AssetRecord originalAsset,
        List<DialogueLine> originalRows, AssetRecord patchAsset, List<DialogueLine> patchRows,
        List<(DialogueLine, DialogueLine, string)> existing, Func<DialogueLine, bool> verifiedAudio,
        List<Interval> diagnostics, bool competingPatches, CancellationToken token)
    {
        var additions = new List<(DialogueLine, DialogueLine, string)>();
        var already = existing.Select(x => x.Item2).ToHashSet();
        int pending = patchRows.Count - already.Count;
        if (pending == 0) return additions;

        void Unresolved(string reason) => diagnostics.Add(new(originalAsset.Id, patchAsset.Id, null, "script", reason,
            0, 0, 0, 0, originalRows.Count, pending));
        if (competingPatches) { Unresolved("competing-translations"); return additions; }
        if (!syntax.HasOriginalProvenance(originalAsset)) { Unresolved("original-package-unverified"); return additions; }
        string? original = syntax.Body(originalAsset.Id), patch = syntax.Body(patchAsset.Id);
        if (original == null || patch == null) { Unresolved("script-unavailable"); return additions; }

        var audio = existing.Where(pair => IsDirect(pair.Item1) && IsDirect(pair.Item2) && verifiedAudio(pair.Item1))
            .Select(pair => new Boundary(pair.Item1, pair.Item2)).ToArray();
        var pageEnd = syntax.PageEnds(originalAsset.Package, patchAsset.Package);
        var roleTag = syntax.RoleTags(originalAsset.Package, patchAsset.Package);
        var sourceLabels = ReadStructure(original, originalRows, audio.Select(x => x.Original).ToHashSet(), pageEnd, roleTag, syntax.HasMacroBinding, token);
        var patchLabels = ReadStructure(patch, patchRows, audio.Select(x => x.Patch).ToHashSet(), pageEnd, roleTag, syntax.HasMacroBinding, token);
        if (sourceLabels == null || patchLabels == null || !sourceLabels.Select(x => x.Name).SequenceEqual(patchLabels.Select(x => x.Name), StringComparer.Ordinal))
        {
            Unresolved("label-order-or-syntax");
            return additions;
        }

        var originalByLabel = originalRows.ToLookup(r => r.KagLabel);
        var patchByLabel = patchRows.ToLookup(r => r.KagLabel);
        var sourceSections = sourceLabels.ToDictionary(s => s.Name, StringComparer.Ordinal);
        var patchSections = patchLabels.ToDictionary(s => s.Name, StringComparer.Ordinal);
        var verifiedBoundaries = audio.Where(cue => cue.Original.KagLabel is { } name &&
            sourceSections.TryGetValue(name, out var source) && patchSections.TryGetValue(name, out var translated) &&
            IsBoundary(source, cue.Original) && IsBoundary(translated, cue.Patch)).ToArray();
        var speakers = new Speakers(verifiedBoundaries);
        var audioByLabel = verifiedBoundaries.ToLookup(cue => cue.Original.KagLabel);
        var existingByLabel = existing.ToLookup(cue => cue.Item1.KagLabel);
        int missingLabel = patchByLabel[null].Count(row => !already.Contains(row));
        if (missingLabel > 0) diagnostics.Add(new(originalAsset.Id, patchAsset.Id, null, "script", "unnamed-label",
            0, 0, 0, 0, originalByLabel[null].Count(), missingLabel));
        for (int i = 0; i < sourceLabels.Count; i++)
        {
            token.ThrowIfCancellationRequested();
            var source = sourceLabels[i]; var translated = patchLabels[i];
            var sourceRows = originalByLabel[source.Name].ToArray();
            var translatedRows = patchByLabel[source.Name].ToArray();
            int unpairedInLabel = translatedRows.Count(row => !already.Contains(row));
            if (unpairedInLabel == 0) continue;
            if (!Ordered(existingByLabel[source.Name]))
            {
                diagnostics.Add(new(originalAsset.Id, patchAsset.Id, source.Name, "label", "anchor-order",
                    source.Line, source.EndLine, translated.Line, translated.EndLine, sourceRows.Length, unpairedInLabel));
                continue;
            }

            var anchors = audioByLabel[source.Name].OrderBy(x => x.Original.SourceLine).ToArray();
            for (int gap = 0; gap <= anchors.Length; gap++)
            {
                Boundary? left = gap == 0 ? null : anchors[gap - 1];
                Boundary? right = gap == anchors.Length ? null : anchors[gap];
                AlignGap(source, translated, sourceRows, translatedRows, left, right, speakers, already, additions, diagnostics,
                    originalAsset.Id, patchAsset.Id);
            }
        }
        return additions;
    }

    private static bool IsDirect(DialogueLine row) => row.VoiceCall is { } cue && cue.Script == row.SourceScript &&
        cue.Line < row.SourceLine && row.DisplayPage == null && row.ScriptCall == null;

    private static bool IsBoundary(StructuralLabel label, DialogueLine row) =>
        label.Elements.Count(e => e.Kind == StructuralKind.Page && e.Row == row) == 1 &&
        label.Elements.Count(e => e.Kind == StructuralKind.Voice && e.Row == row) == 1 &&
        !label.Elements.Any(e => e.Kind == StructuralKind.Obstruction && e.Line >= row.VoiceCall!.Line && e.Line <= row.SourceLine);

    private static bool Ordered(IEnumerable<(DialogueLine, DialogueLine, string)> anchors)
    {
        int previousSource = -1, previousPatch = -1;
        foreach (var anchor in anchors.OrderBy(x => x.Item1.SourceLine))
        {
            int source = anchor.Item1.SourceLine, patch = anchor.Item2.SourceLine;
            if (source <= previousSource || patch <= previousPatch) return false;
            previousSource = source;
            previousPatch = patch;
        }
        return true;
    }

    private static void AlignGap(StructuralLabel source, StructuralLabel translated, DialogueLine[] originalRows, DialogueLine[] patchRows,
        Boundary? left, Boundary? right, Speakers speakers, HashSet<DialogueLine> already,
        List<(DialogueLine, DialogueLine, string)> pairs, List<Interval> diagnostics, string originalId, string patchId)
    {
        int originalStart = left?.Original.SourceLine + 1 ?? source.Line;
        int patchStart = left?.Patch.SourceLine + 1 ?? translated.Line;
        int originalEnd = right?.Original.SourceLine ?? source.EndLine;
        int patchEnd = right?.Patch.SourceLine ?? translated.EndLine;
        var oldPages = originalRows.Where(row => row.SourceLine >= originalStart && row.SourceLine < originalEnd).ToArray();
        var newPages = patchRows.Where(row => row.SourceLine >= patchStart && row.SourceLine < patchEnd).ToArray();
        int pending = newPages.Count(row => !already.Contains(row));
        if (pending == 0) return;
        string method = left != null && right != null ? "voice-bracket" : left == null && right == null ? "whole-label" : "label-edge";
        void Record(string reason, string? hash = null) => diagnostics.Add(new(originalId, patchId, source.Name, method, reason,
            originalStart, originalEnd, patchStart, patchEnd, oldPages.Length, pending, left?.Original.VoiceName, right?.Original.VoiceName, hash));

        if (oldPages.Length != newPages.Length) { Record("page-count"); return; }
        if (oldPages.Any(HasVoice) || newPages.Any(HasVoice) || pending != newPages.Length) { Record("unverified-voice-in-interval"); return; }
        var originalElements = Inside(source, originalStart, originalEnd);
        var patchElements = Inside(translated, patchStart, patchEnd);
        var obstruction = originalElements.Concat(patchElements).FirstOrDefault(e => e.Kind == StructuralKind.Obstruction);
        if (obstruction != null) { Record("unsupported:" + obstruction.Key); return; }
        if (!Complete(originalElements, oldPages) || !Complete(patchElements, newPages)) { Record("incomplete-page"); return; }
        if (oldPages.Zip(newPages).Any(pair => pair.First.Kind != pair.Second.Kind || !speakers.Match(pair.First.Speaker, pair.Second.Speaker)))
        { Record("speaker-or-kind"); return; }
        if (originalElements.Length != patchElements.Length || !originalElements.Zip(patchElements)
            .All(pair => Equivalent(pair.First, pair.Second, speakers, right))) { Record("control-skeleton"); return; }
        if (!DistinctSites(originalElements, method)) { Record("ambiguous-page-sites"); return; }

        string skeleton = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(
            originalElements.Select(e => new { kind = e.Kind.ToString(), e.Key, role = e.Row?.Speaker })))));
        string before = left?.Original.VoiceName ?? "标签首";
        string after = right?.Original.VoiceName ?? "标签尾";
        for (int i = 0; i < oldPages.Length; i++)
        {
            string evidence = $"{EvidencePrefix} · *{source.Name} · {before} → {after} · 第 {i + 1}/{oldPages.Length} 页 · " +
                $"原/译第 {oldPages[i].SourceLine}/{newPages[i].SourceLine} 行 · 完整页、角色及控制指令一致 · SHA-256 {skeleton}";
            pairs.Add((oldPages[i], newPages[i], evidence));
        }
        Record("paired", skeleton);
    }

    private static StructuralElement[] Inside(StructuralLabel label, int start, int end) =>
        label.Elements.Where(e => e.Line >= start && e.Line < end).ToArray();

    private static bool HasVoice(DialogueLine row) => row.VoiceName.Length > 0 || row.VoiceCall != null || row.ScriptCall != null ||
        row.VoicePaths.Count > 0 || row.IndexedVoiceEntries.Count > 0 || row.DisplayPage != null;

    private static bool Complete(StructuralElement[] elements, DialogueLine[] rows) =>
        elements.Where(e => e.Kind == StructuralKind.Page).Select(e => e.Row).SequenceEqual(rows);

    private static bool Equivalent(StructuralElement source, StructuralElement patch, Speakers speakers, Boundary? right)
    {
        if (source.Kind != patch.Kind) return false;
        if (source.Kind == StructuralKind.Speaker)
        {
            int separator = source.Key.IndexOf('\t');
            return patch.Key.StartsWith(source.Key[..(separator + 1)], StringComparison.Ordinal) &&
                speakers.Match(source.Key[(separator + 1)..], patch.Key[(separator + 1)..]);
        }
        if (source.Key != patch.Key) return false;
        return source.Kind != StructuralKind.Voice || (right != null && source.Row == right.Original && patch.Row == right.Patch);
    }

    private static bool DistinctSites(StructuralElement[] elements, string method)
    {
        // Repeated silent pages with no distinct cue between them can be reordered
        // without changing the visible syntax. The enclosing anchors alone cannot disambiguate that run.
        var unique = elements.Where(e => e.Landmark).GroupBy(e => e.Key, StringComparer.Ordinal)
            .Where(group => group.Count() == 1).Select(group => group.Key).ToHashSet(StringComparer.Ordinal);
        int[] pages = elements.Select((e, i) => (e, i)).Where(x => x.e.Kind == StructuralKind.Page).Select(x => x.i).ToArray();
        if (method != "voice-bracket" && unique.Count == 0) return false;
        int segment = 0;
        var roles = new HashSet<(int Segment, string Role)>();
        int lastPage = -1;
        foreach (int page in pages)
        {
            if (elements[(lastPage + 1)..page].Any(e => e.Landmark && unique.Contains(e.Key))) segment++;
            if (!roles.Add((segment, elements[page].Row!.Speaker))) return false;
            lastPage = page;
        }
        return true;
    }
}
