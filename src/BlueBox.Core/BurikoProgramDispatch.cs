namespace BlueBox.Core;

internal static class BurikoProgramDispatch
{
    internal readonly record struct Registration(int Table, int Opcode, int Offset, int Handler);

    internal static IReadOnlyList<Registration> Read(BurikoProgram program)
    {
        var code = program.Instructions;
        var rows = new List<Registration>();
        for (int i = 0; i + 6 < code.Count; i++)
        {
            var item = code[i];
            if (!program.IsStartupReachable(item.Offset)) break;
            if (i > 0 && (code[i - 1].Next != item.Offset || program.IsEntry(item.Offset)) ||
                item.Opcode is 0x14 or 0x17 || item is { Opcode: 0xff, Operand: 0xf8 } ||
                item.Opcode == 0x06 && item.Modifier != 0) break;
            if (!item.IsInteger || item.Operand < 0x100 || !code[i + 1].IsInteger ||
                code[i + 1].Operand is < 0 or >= 0x400 || !code[i + 2].IsInteger ||
                (code[i + 2].Operand, code[i + 3].Opcode) is not ((2, 0x29) or (4, 0x22)) ||
                code[i + 4].Opcode != 0x20 || code[i + 5] is not { Opcode: 0x06, Modifier: 0 } address ||
                code[i + 6] is not { Opcode: 0x09, Operand: 2 } || !program.IsStraightRun(i, i + 7))
                continue;
            rows.Add(new(item.Operand, code[i + 1].Operand, item.Offset, address.Operand));
            i += 6;
        }
        return rows;
    }

    internal static HashSet<int> ReachableWithHandlers(BurikoProgram program)
    {
        var reached = new HashSet<int>();
        var roots = new Stack<int>(Read(program).Select(item => item.Handler).Concat(LocalDispatch(program)));
        while (roots.TryPop(out int entry))
        {
            if (reached.Contains(entry)) continue;
            foreach (var item in Function(program, entry))
                if (reached.Add(item.Offset) && item is { Opcode: 0x06, Modifier: 0x16 })
                    roots.Push(item.Operand);
        }
        return reached;
    }

    // A local array populated with program offsets and immediately consumed by the indexed call.
    private static IReadOnlyList<int> LocalDispatch(BurikoProgram program)
    {
        if (program.Instructions.Count < 15) return [];
        var cursor = new BurikoProgram.Cursor(program, 0);
        if (!cursor.Op(0x10) || !cursor.Number(out int frame) || !cursor.Op(0x20) ||
            !cursor.Op(0x11) || !cursor.Save(out int selector) || selector != frame ||
            !program.TryInstruction(cursor.Offset, out var tableStart) || tableStart.Opcode != 0x04 ||
            tableStart.Operand != frame - 4) return [];
        int table = tableStart.Operand;
        var targets = new List<int>();
        for (int group = 0; group <= 32; group++)
        {
            if (!cursor.Local(table)) return [];
            var call = cursor;
            if (targets.Count > 0 && call.Load(selector) && call.Number(2) && call.Op(0x29) &&
                call.Op(0x20) && call.Op(0x08, 2) && call.Op(0x16))
                return targets;

            var index = cursor;
            if (index.Number(targets.Count) && index.Number(2) && index.Op(0x29) && index.Op(0x20)) cursor = index;
            else if (targets.Count != 0) return [];
            int start = targets.Count;
            while (targets.Count < 32 && cursor.Jump(0, out int entry)) targets.Add(entry);
            if (targets.Count == start || !cursor.StoreMany(out int amount) || amount != targets.Count - start) return [];
        }
        return [];
    }

    internal static BurikoProgram.Instruction[] Function(BurikoProgram program, int entry)
    {
        var reached = new Dictionary<int, BurikoProgram.Instruction>();
        var pending = new Stack<int>();
        pending.Push(entry);
        while (pending.TryPop(out int offset))
        {
            while (program.TryInstruction(offset, out var item) && reached.TryAdd(offset, item))
            {
                if (item.Opcode is 0x14 or 0x17 || item is { Opcode: 0xff, Operand: 0xf8 }) break;
                if (item.Opcode == 0x06 && item.Modifier is 0x14 or 0x15) pending.Push(item.Operand);
                if (item is { Opcode: 0x06, Modifier: 0x14 }) break;
                offset = item.Next;
            }
        }
        return reached.Values.OrderBy(item => item.Offset).ToArray();
    }

    internal static bool Straight(BurikoProgram program, ReadOnlySpan<BurikoProgram.Instruction> instructions)
    {
        for (int i = 1; i < instructions.Length; i++)
        {
            if (instructions[i - 1].Next != instructions[i].Offset || program.IsEntry(instructions[i].Offset))
                return false;
        }
        return true;
    }
}
