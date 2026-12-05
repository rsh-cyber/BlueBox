using System.Globalization;

namespace BlueBox.Core;

internal static class LiveMakerNarrative
{
    private const byte Label = 0x03;
    private const byte TextIns = 0x14;
    private const byte ReturnGlyph = 0x03;
    private const byte PageBreak = 1;
    private const byte EventGlyph = 0x06;

    internal static void Apply(LiveMakerScript script,
        IReadOnlyDictionary<(string ScriptId, int Offset), ScriptResourceUse>? audio, CancellationToken token)
    {
        LiveMakerCommand? label = null;
        foreach (var command in script.Commands)
        {
            token.ThrowIfCancellationRequested();
            if (command.Muted) continue;

            // Labels anchor the physical script layout. A nested label can be local
            // to a branch. Its scope requires more than the command's indentation.
            if (command.Opcode == Label && command.Indent == 0)
                label = command.Name is { Length: > 0 and <= 256 } name &&
                    !string.IsNullOrWhiteSpace(name) && !name.Any(char.IsControl) ? command : null;
            if (command.Opcode != TextIns || command.Fragments.Count == 0) continue;

            ApplySection(command, label, ReadPageAudio(script.Asset.Id, command, audio, token), token);
        }
    }

    private static void ApplySection(LiveMakerCommand text, LiveMakerCommand? label,
        Dictionary<int, List<ScriptResourceUse>>? audioByPage, CancellationToken token)
    {
        string anchor = label == null ? $"TextIns {text.Line.ToString(CultureInfo.InvariantCulture)}" : $"标签 {label.Name}";
        string commandEvidence = FormattableString.Invariant($"LiveMaker LSB 116 / TextIns L{text.Line}@0x{text.Offset:X}");
        if (label != null)
            commandEvidence += FormattableString.Invariant($" / Label L{label.Line}@0x{label.Offset:X}");

        int page = 1;
        int nextGlyph = 0;
        string section = anchor + " · 第 1 页";
        string evidence = commandEvidence + " / TpWord102 page 1";
        foreach (var fragment in text.Fragments)
        {
            token.ThrowIfCancellationRequested();
            while (nextGlyph < text.Glyphs.Count && text.Glyphs[nextGlyph].Offset < fragment.ScriptOffset)
            {
                var glyph = text.Glyphs[nextGlyph++];
                if (glyph.Kind != ReturnGlyph || glyph.Mode != PageBreak) continue;

                page++;
                section = FormattableString.Invariant($"{anchor} · 第 {page} 页");
                evidence = FormattableString.Invariant($"{commandEvidence} / TpWord102 page {page} / Return(1)@0x{glyph.Offset:X}");
            }

            fragment.NativeSection = section;
            fragment.NativeSectionEvidence = evidence;
            // The first fragment of a page carries its shared event evidence.
            if (audioByPage?.Remove(page, out var events) == true) fragment.NativePageAudioEvents = events;
        }
    }

    private static Dictionary<int, List<ScriptResourceUse>>? ReadPageAudio(string scriptId, LiveMakerCommand text,
        IReadOnlyDictionary<(string ScriptId, int Offset), ScriptResourceUse>? audio, CancellationToken token)
    {
        if (audio is not { Count: > 0 }) return null;
        var byPage = new Dictionary<int, List<ScriptResourceUse>>();
        int page = 1;
        foreach (var glyph in text.Glyphs)
        {
            token.ThrowIfCancellationRequested();
            if (glyph.Kind == ReturnGlyph && glyph.Mode == PageBreak) page++;
            if (glyph.Kind != EventGlyph || !audio.TryGetValue((scriptId, glyph.Offset), out var use)) continue;
            if (!byPage.TryGetValue(page, out var events)) byPage.Add(page, events = []);
            events.Add(use);
        }
        return byPage;
    }
}
