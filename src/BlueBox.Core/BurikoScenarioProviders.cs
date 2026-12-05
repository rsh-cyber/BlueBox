namespace BlueBox.Core;

internal static class BurikoScenarioProviders
{
    private const string SystemPrograms = "sysprg.arc";
    private static readonly StringComparer Names = StringComparer.OrdinalIgnoreCase;

    internal sealed record Driver(string ScriptId, int Table, IReadOnlyDictionary<string, int> Modules);

    internal static Driver? Read(ProjectSession project, CancellationToken token)
    {
        if (!BurikoArchiveAliases.HasCompleteDirectory(project, SystemPrograms)) return null;
        var drivers = project.Assets.Where(asset => asset.EntranceEngine is null or "bgi" && asset.ArchiveIndex.HasValue &&
            Names.Equals(asset.Package, SystemPrograms) && Names.Equals(asset.OriginalName, "scrdrv._bp")).Take(2).ToArray();
        if (drivers is not [var script] || !BurikoProgramImages.IsProgramAsset(script) ||
            BurikoProgram.ReadVerified(project, script, token) is not { } program) return null;

        int? table = null;
        var modules = new Dictionary<string, int>(Names);
        for (int i = 0; i < program.Instructions.Count; i++)
        {
            token.ThrowIfCancellationRequested();
            if (!program.IsStartupReachable(program.Instructions[i].Offset)) continue;
            if (ReadTable(program, i) is int address)
            {
                if (table.HasValue) return null;
                table = address;
            }
            var cursor = new BurikoProgram.Cursor(program, i);
            if (!cursor.Pointer(out int archive) || !cursor.Pointer(out int name)) continue;
            int load = cursor.Offset;
            if (!cursor.Op(0x80, 0x40) || !cursor.Save(out int handle) || !cursor.Load(handle) || !cursor.Op(0x16) ||
                !Names.Equals(program.Literal(archive, cursor.Offset), SystemPrograms) ||
                program.Literal(name, cursor.Offset) is not string module) continue;
            if (!modules.TryAdd(module, load)) return null;
        }
        return table is int dispatch && modules.Count > 0 ? new(script.Id, dispatch, modules) : null;
    }

    private static int? ReadTable(BurikoProgram program, int index)
    {
        var cursor = new BurikoProgram.Cursor(program, index);
        int loop = cursor.Offset;
        // The driver fills the 0x400 dword opcode slots with its fallback handler.
        if (!cursor.Number(out int table) || table <= 0 || (table & 3) != 0 ||
            !cursor.Local(out int counter) || !cursor.Op(0x08, 2) || !cursor.Number(2) ||
            !cursor.Op(0x29) || !cursor.Op(0x20) || !cursor.Jump(0, out _) || !cursor.Op(0x09, 2) ||
            !cursor.Local(counter) || !cursor.Load(counter) || !cursor.Number(1) ||
            !cursor.Op(0x20) || !cursor.Op(0x09, 2) || !cursor.Load(counter) || !cursor.Number(0x400) ||
            !cursor.Op(0x34) || !cursor.Jump(0x15, out int repeat, 0) || repeat != loop) return null;
        return table;
    }
}
