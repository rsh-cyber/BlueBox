namespace BlueBox.Core;

internal static class BurikoProgramAudio
{
    private static readonly StringComparer Names = StringComparer.OrdinalIgnoreCase;
    private sealed record Cue(string Archive, string Name, int Slot, int StoreOffset, int PlaybackOffset);

    internal static void Collect(ProjectSession project, CancellationToken token)
    {
        var archiveRows = project.Assets.Where(asset => asset.EntranceEngine is null or "bgi" &&
            asset.ArchiveIndex.HasValue && asset.OriginalName is not null).ToArray();
        if (!archiveRows.Any(asset => asset.Kind == "audio")) return;

        var byName = archiveRows.ToLookup(asset => Key(asset.OriginalName!), Names);
        var aliases = BurikoArchiveAliases.Read(project, token);
        var audio = new ScriptAudioProof(project.Root, token);
        var uses = project.Document.ScriptResourceUses ??= [];
        var added = new HashSet<string>(uses.Where(use => use.Operation.StartsWith("BGI 音乐鉴赏表", StringComparison.Ordinal))
            .Select(use => use.AssetId), Names);
        var readable = new Dictionary<string, bool>(Names);
        foreach (var (script, program) in BurikoProgramImages.ReadPrograms(project, token))
        {
            if (!BurikoArchiveAliases.HasCompleteDirectory(project, script.Package)) continue;
            foreach (var cue in ReadCues(program))
            {
                token.ThrowIfCancellationRequested();
                aliases.TryGetValue(cue.Archive, out var alias);
                bool Matches(string package) => alias?.Matches(package) ?? Names.Equals(package, cue.Archive);
                if (!readable.TryGetValue(cue.Archive, out bool complete))
                    readable[cue.Archive] = complete = alias?.HasCompleteDirectory(project) ??
                        BurikoArchiveAliases.DirectoryIsComplete(project, Matches);
                if (!complete) continue;
                var matches = byName[Key(cue.Name)].Where(asset => Matches(asset.Package)).Take(2).ToArray();
                if (matches.Length != 1 || !BurikoArchiveAliases.HasCompleteDirectory(project, matches[0].Package) ||
                    !audio.IsVerified(matches[0]) || !added.Add(matches[0].Id)) continue;

                var track = matches[0];
                string reference = $"{cue.Archive}/{cue.Name} → {track.Package}#{track.ArchiveIndex}:{track.OriginalName}";
                if (alias != null) reference += $"（80:38 @0x{alias.ByteOffset:X}）";
                uses.Add(new(track.Id, script.Id, "音乐", $"BGI 音乐鉴赏表第 {cue.Slot + 1} 项（0x0C @0x{cue.StoreOffset:X} → A0:11）",
                    reference, cue.PlaybackOffset, alias?.ScriptId));
            }
        }
    }

    private static IEnumerable<Cue> ReadCues(BurikoProgram program)
    {
        var calls = program.Instructions.Where(ins => ins is { Opcode: 0x06, Modifier: 0x16 } && program.IsStartupReachable(ins.Offset))
            .Select(ins => ins.Operand).ToHashSet();
        for (int i = 0; i < program.Instructions.Count; i++)
            if (program.Instructions[i].Opcode == 0x10 && calls.Contains(program.Instructions[i].Offset) &&
                ReadSelection(program, i) is { } cues)
                foreach (var cue in cues) yield return cue;
    }

    private static List<Cue>? ReadSelection(BurikoProgram program, int entry)
    {
        var code = new BurikoProgram.Cursor(program, entry);
        // The selection routine takes the selected row and the alternating playback channel.
        if (!code.Op(0x10) || !code.Number(out int frame) || frame is < 12 or > ushort.MaxValue ||
            !code.Op(0x20) || !code.Op(0x11) ||
            !code.Save(out int channel) || channel != frame - 4 ||
            !code.Save(out int index) || index != frame) return null;

        var rows = new List<(int Pointer, int Store)>();
        int table = 0;
        while (code.Local(out int destination))
        {
            if (destination > frame - 8 || rows.Count != 0 && destination != table ||
                !code.Number(rows.Count) || !code.Number(2) || !code.Op(0x29) || !code.Op(0x20)) return null;
            table = destination;
            var values = new List<int>();
            while (values.Count < table / 4 && code.Pointer(out int pointer)) values.Add(pointer);
            int store = code.Offset;
            if (!code.StoreMany(out int count) || count != values.Count || rows.Count + count > table / 4) return null;
            rows.AddRange(values.Select(value => (value, store)));
        }
        if (rows.Count == 0 || !code.Pointer(out int probeArchive) ||
            !ReadRow(ref code, table, index) || !code.Op(0x80, 0x34) ||
            !code.Jump(0x15, out int skipPlayback, 1) ||
            !code.Number(out int channelBase) || channelBase is < 0 or > 14 ||
            !code.Load(channel) || !code.Op(0x20) || !code.Number(0) || !code.Op(0xa0, 0x14) ||
            !ReadChannel(ref code, channelBase, channel) || !code.Pointer(out int playbackArchive) ||
            !ReadRow(ref code, table, index) || !code.Number(out int volume) || (uint)volume > 128 ||
            !code.Number(out int pan) || (uint)pan > 128) return null;

        int playback = code.Offset;
        if (!code.Op(0xa0, 0x11) || !ReadChannel(ref code, channelBase, channel) ||
            !code.Number(1) || !code.Op(0xa0, 0x14) || !code.Enter(skipPlayback) ||
            !code.Number(channelBase) || !code.Load(channel) || !code.Number(1) ||
            !code.Op(0x27) || !code.Op(0x20) || !code.Number(out int fade) || fade < 0 ||
            !code.Op(0xa0, 0x19) || !code.Op(0x10) || !code.Number(frame) ||
            !code.Op(0x21) || !code.Op(0x11) || !code.Op(0x17)) return null;

        string? archive = program.Literal(playbackArchive, code.Offset);
        if (archive == null || !BurikoArchiveAliases.ArchiveName(archive) ||
            !Names.Equals(program.Literal(probeArchive, code.Offset), archive)) return null;
        var result = new List<Cue>(rows.Count);
        for (int i = 0; i < rows.Count; i++)
        {
            var (pointer, store) = rows[i];
            string? name = program.Literal(pointer, code.Offset);
            if (name == null || !ValidKey(name)) return null;
            result.Add(new(archive, name, i, store, playback));
        }
        return result;
    }

    private static bool ReadRow(ref BurikoProgram.Cursor code, int table, int index) =>
        code.Local(table) && code.Load(index) && code.Number(2) && code.Op(0x29) &&
        code.Op(0x20) && code.Op(0x08, 2);

    private static bool ReadChannel(ref BurikoProgram.Cursor code, int channelBase, int channel) =>
        code.Number(channelBase) && code.Load(channel) && code.Op(0x20);

    private static string Key(string name) => name.Replace('\\', '/');

    private static bool ValidKey(string name) =>
        !name.Any(c => char.IsControl(c) || c == ':') &&
        Key(name).Split('/').All(part => part is not ("" or "." or ".."));
}
