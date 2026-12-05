namespace BlueBox.Core;

internal static class BurikoProgramImages
{
    private static readonly StringComparer Names = StringComparer.OrdinalIgnoreCase;
    private const string SystemGraphics = "sysgrp.arc";

    internal static bool IsProgramAsset(AssetRecord asset) =>
        asset.EntranceEngine is null or "bgi" && asset.ArchiveIndex.HasValue && asset.State == "DSC 已展开" &&
        asset.OriginalName?.EndsWith("._bp", StringComparison.OrdinalIgnoreCase) == true;

    internal static IEnumerable<(AssetRecord Script, BurikoProgram Program)> ReadPrograms(ProjectSession project, CancellationToken token)
    {
        var candidates = project.Assets.Where(IsProgramAsset);
        foreach (var script in candidates)
            if (BurikoProgram.ReadVerified(project, script, token) is BurikoProgram program)
                yield return (script, program);
    }

    internal static void Collect(ProjectSession project, CancellationToken token)
    {
        var images = project.Assets.Where(a => a.EntranceEngine is null or "bgi" && a.ArchiveIndex.HasValue &&
                Names.Equals(a.Package, SystemGraphics) && a.OriginalName is not null).ToLookup(a => a.OriginalName!, Names);
        var uses = project.Document.ScriptResourceUses ??= [];
        if (images.Count > 0)
            CollectInterface(project, token, images, uses);
        BurikoGallery.Collect(project, uses, token);
    }

    private static void CollectInterface(ProjectSession project, CancellationToken token,
        ILookup<string, AssetRecord> images, List<ScriptResourceUse> uses)
    {
        var added = new HashSet<string>(uses.Where(u => u.Category == "界面").Select(u => u.AssetId), Names);
        bool complete = BurikoArchiveAliases.HasCompleteDirectory(project, SystemGraphics);
        foreach (var (script, program) in ReadPrograms(project, token))
        {
            foreach (var (name, offset, loader) in ReadUses(program, complete))
            {
                var hits = images[name].Take(2).ToArray();
                if (hits is not [{ Kind: "image", State: "DSC 位图已转 PNG", Error.Length: 0 } image] || !added.Add(image.Id))
                    continue;
                string operation = loader is int target
                    ? $"BGI 系统程序 06:16 → 90:10 @0x{target:X}"
                    : "BGI 系统程序 90:10";
                uses.Add(new(image.Id, script.Id, "界面", operation, SystemGraphics + "/" + name, offset));
            }
        }
    }

    private static IEnumerable<(string Name, int Offset, int? Loader)> ReadUses(BurikoProgram program, bool allowHelpers)
    {
        var instructions = program.Instructions;
        var helpers = allowHelpers ? FindLoadHelpers(program) : [];
        var dispatch = BurikoProgramDispatch.ReachableWithHandlers(program);
        for (int i = 2; i < instructions.Count; i++)
        {
            var call = instructions[i];
            if (!program.IsStartupReachable(call.Offset) && !dispatch.Contains(call.Offset)) continue;
            var first = instructions[i - 2];
            var second = instructions[i - 1];
            if (call is { Opcode: 0x90, Operand: 0x10 } && first.Opcode == 0x05 && second.Opcode == 0x05 &&
                program.IsStraightRun(i - 2, i + 1) && Names.Equals(program.Literal(first.Operand, call.Next), SystemGraphics) &&
                program.Literal(second.Operand, call.Next) is string directName)
            {
                yield return (directName, call.Offset, null);
            }
            if (call is { Opcode: 0x06, Modifier: 0x16 } && helpers.TryGetValue(call.Operand, out int loader) &&
                first.Opcode == 0x05 && second.IsInteger && second.Operand is > 0 and <= 128 &&
                program.IsStraightRun(i - 2, i + 1) && program.Literal(first.Operand, call.Next) is string helperName)
            {
                yield return (helperName, call.Offset, loader);
            }
        }
    }

    private static Dictionary<int, int> FindLoadHelpers(BurikoProgram program)
    {
        var result = new Dictionary<int, int>();
        var code = program.Instructions;
        for (int i = 0; i + 14 < code.Count; i++)
        {
            // Entry spills three caller values into locals. The middle value is the name passed to BmpLoad.
            if (!program.IsEntry(code[i].Offset) || code[i].Opcode != 0x10 || !code[i + 1].IsInteger ||
                code[i + 1].Operand is < 12 or > ushort.MaxValue || code[i + 2].Opcode != 0x20 || code[i + 3].Opcode != 0x11)
                continue;
            int frame = code[i + 1].Operand;
            if (code[i + 4] is not { Opcode: 0x04 } third || third.Operand != frame - 8 ||
                code[i + 5] is not { Opcode: 0x0a, Operand: 2 } ||
                code[i + 6] is not { Opcode: 0x04 } name || name.Operand != frame - 4 ||
                code[i + 7] is not { Opcode: 0x0a, Operand: 2 } ||
                code[i + 8] is not { Opcode: 0x04 } first || first.Operand != frame ||
                code[i + 9] is not { Opcode: 0x0a, Operand: 2 } ||
                !code[i + 10].IsInteger || code[i + 10].Operand < 0 ||
                code[i + 11] is not { Opcode: 0x05 } archive ||
                code[i + 12] is not { Opcode: 0x04 } loadName || loadName.Operand != name.Operand ||
                code[i + 13] is not { Opcode: 0x08, Operand: 2 } ||
                code[i + 14] is not { Opcode: 0x90, Operand: 0x10 } load ||
                !program.IsStraightRun(i, i + 15) || !Names.Equals(program.Literal(archive.Operand, load.Next), SystemGraphics))
                continue;
            result.Add(code[i].Offset, load.Offset);
        }
        return result;
    }
}
