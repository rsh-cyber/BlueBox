namespace BlueBox.Core;

internal static class BurikoSceneImages
{
    private static readonly StringComparer Names = StringComparer.OrdinalIgnoreCase;

    internal sealed record Role(int Opcode, string Category, string Operation, string SupportingScriptId, string DriverId,
        BurikoArchiveAliases.Alias Archive)
    {
        // The caller has already verified all pushes against the opcode's constant operand shape.
        internal bool Accepts(ReadOnlySpan<BurikoScenario.Argument> arguments) => Opcode switch
        {
            0x240 => arguments.Length == 3 && arguments[0].Value is 0 or 1 && arguments[1].Value >= 0,
            0x241 => arguments.Length == 5 && arguments[0].Value is 0 or 1 && arguments[1].Value >= 0 &&
                arguments[2].Value is >= 0 and <= 16,
            0x2c4 or 0x2c6 => arguments.Length == (Opcode == 0x2c4 ? 8 : 4) &&
                arguments[0].Value is 0 or 1 && arguments[1].Value >= 0 && arguments[^1].Value is >= 0 and < 32,
            _ => false,
        };
    }

    internal static Dictionary<int, Role> ReadRoles(ProjectSession project, CancellationToken token)
    {
        var result = new Dictionary<int, Role>();
        var aliases = BurikoArchiveAliases.Read(project, token);
        if (aliases.Count == 0 || BurikoScenarioProviders.Read(project, token) is not { } driver) return result;
        var registrations = BurikoProgramImages.ReadPrograms(project, token)
            .Where(item => Names.Equals(item.Script.Package, "sysprg.arc") && item.Script.OriginalName is string module &&
                driver.Modules.ContainsKey(module))
            .SelectMany(item => BurikoProgramDispatch.Read(item.Program)
                .Where(row => row.Table == driver.Table && row.Opcode is 0x240 or 0x241 or 0x2c4 or 0x2c6)
                .Select(row => (item.Script, item.Program, Row: row)))
            .GroupBy(item => item.Row.Opcode);
        foreach (var group in registrations)
        {
            token.ThrowIfCancellationRequested();
            var candidates = group.Take(2).ToArray();
            if (candidates.Length != 1) continue;
            var (script, program, registration) = candidates[0];
            var body = BurikoProgramDispatch.Function(program, registration.Handler);
            Role? role = registration.Opcode is 0x240 or 0x241
                ? Background(program, body, aliases, script, registration)
                : Portrait(program, body, aliases, script, registration);
            if (role is not null && role.Archive.HasCompleteDirectory(project))
                result.Add(registration.Opcode, role with { DriverId = driver.ScriptId });
        }
        return result;
    }

    private static Role? Background(BurikoProgram program, ReadOnlySpan<BurikoProgram.Instruction> body,
        IReadOnlyDictionary<string, BurikoArchiveAliases.Alias> aliases, AssetRecord script, BurikoProgramDispatch.Registration registration)
    {
        if (body.Length < 9 || body[0].Offset != registration.Handler || body[0].Opcode != 0x10 ||
            !body[1].IsInteger || body[2].Opcode != 0x20 || body[3].Opcode != 0x11 || !IndirectCall(body[4..]) ||
            body[7] is not { Opcode: 0x04 } nameParameter || body[8] is not { Opcode: 0x0a, Operand: 2 } ||
            !BurikoProgramDispatch.Straight(program, body[..9])) return null;
        int nameField = nameParameter.Operand;
        int checkedAt = -1;
        int exit = -1;
        BurikoArchiveAliases.Alias? archive = null;
        for (int i = 9; i + 6 < body.Length; i++)
        {
            var line = body.Slice(i, 6);
            if (!BurikoProgramDispatch.Straight(program, line)) continue;
            // The first resolved stack argument is the last string pushed by the scene.
            if (LocalLoad(line, out int field) && field == nameField && line[2].Opcode == 0x05 &&
                program.Literal(line[2].Operand, line[2].Next) == "背景のビットマップ名" &&
                IndirectCall(line[3..]) && body[i + 6] is { Opcode: 0x06, Modifier: 0x15 } guard &&
                program.Bytes(guard)[4] == 1)
            {
                checkedAt = i;
                exit = guard.Operand;
                archive = null;
            }
            // The same name field must be validated against the loaded archive alias.
            if (checkedAt >= 0 && line[0].Opcode == 0x05 &&
                LocalLoad(line[1..], out field) && field == nameField && IndirectCall(line[3..]) &&
                body[i + 6] is { Opcode: 0x06, Modifier: 0x15 } verify && verify.Operand == exit &&
                program.Bytes(verify)[4] == 1 &&
                program.Literal(line[0].Operand, line[0].Next) is string alias)
                aliases.TryGetValue(alias, out archive);
            if (archive == null || !LocalLoad(line, out field) || field != nameField) continue;

            int next = i + 2;
            for (int arguments = 0; arguments < 4 && next < body.Length; arguments++)
            {
                if (LocalLoad(body[next..], out _)) next += 2;
                else if (body[next].IsInteger) next++;
                else { next = body.Length; break; }
            }
            if (next >= body.Length || body[next] is not { Opcode: 0x06, Modifier: 0x16 } call || exit <= call.Offset ||
                !BurikoProgramDispatch.Straight(program, body[checkedAt..(next + 1)]) ||
                !ValidationPath(program, body[checkedAt..next], exit)) continue;
            if (BackgroundSet(program, call.Operand, archive) is int renderer)
                return new(registration.Opcode, "背景",
                    $"BGI 0x{registration.Opcode:X} 背景分发 @0x{registration.Offset:X} → 90:43 @0x{renderer:X}",
                    script.Id, "", archive);
        }
        return null;
    }

    private static bool ValidationPath(BurikoProgram program, ReadOnlySpan<BurikoProgram.Instruction> code, int exit)
    {
        foreach (var item in code)
        {
            if (item.Opcode is 0 or 1 or 2 or 4 or 5 or 8 or 0x16) continue;
            if (item is { Opcode: 0x06, Modifier: 0x15 } && item.Operand == exit && program.Bytes(item)[4] == 1) continue;
            return false;
        }
        return true;
    }

    private static int? BackgroundSet(BurikoProgram program, int entry, BurikoArchiveAliases.Alias archive)
    {
        var body = BurikoProgramDispatch.Function(program, entry);
        if (body.Length < 14 || body[0] is not { Opcode: 0x10, Offset: var start } || start != entry ||
            !body[1].IsInteger || body[2].Opcode != 0x20 || body[3].Opcode != 0x11 ||
            !BurikoProgramDispatch.Straight(program, body.AsSpan(0, 14))) return null;
        int frame = body[1].Operand;
        for (int i = 0; i < 5; i++)
            if (body[4 + i * 2] is not { Opcode: 0x04 } local || local.Operand != frame - (4 - i) * 4 ||
                body[5 + i * 2] is not { Opcode: 0x0a, Operand: 2 }) return null;
        for (int i = 14; i + 8 < body.Length; i++)
        {
            var load = body.AsSpan(i, 9);
            if (!load[0].IsInteger || load[1].Opcode != 0x05 ||
                !Names.Equals(program.Literal(load[1].Operand, load[1].Next), archive.Name) ||
                !LocalLoad(load[2..], out int field) || field != frame || !IndirectCall(load[4..]) ||
                !Integer(load[7], load[0].Operand) || !Integer(load[8], 1) ||
                i + 9 >= body.Length || body[i + 9] is not { Opcode: 0x90, Operand: 0x17 } conversion ||
                !BurikoProgramDispatch.Straight(program, body.AsSpan(i, 10))) continue;
            foreach (var later in BurikoProgramDispatch.Function(program, conversion.Next))
                if (later is { Opcode: 0x90, Operand: 0x43 }) return later.Offset;
        }
        return null;
    }

    private static Role? Portrait(BurikoProgram program, ReadOnlySpan<BurikoProgram.Instruction> body,
        IReadOnlyDictionary<string, BurikoArchiveAliases.Alias> aliases, AssetRecord script, BurikoProgramDispatch.Registration registration)
    {
        int slotField = -1;
        int fileCheck = -1;
        BurikoArchiveAliases.Alias? archive = null;
        // The registered handler first spills the caller's top two arguments into the slot and name locals.
        if (body.Length < 14 || body[0].Offset != registration.Handler || body[0].Opcode != 0x10 ||
            !body[1].IsInteger || body[2].Opcode != 0x20 || body[3].Opcode != 0x11 ||
            !BurikoProgramDispatch.Straight(program, body[..14])) return null;
        if (!IndirectCall(body[4..]) || body[7].Opcode != 0x04 || body[8] is not { Opcode: 0x0a, Operand: 2 } ||
            !IndirectCall(body[9..]) || body[12].Opcode != 0x04 || body[13] is not { Opcode: 0x0a, Operand: 2 }) return null;
        int nameField = body[12].Operand;
        if (nameField == body[7].Operand) return null;
        for (int i = 14; i < body.Length; i++)
        {
            var tail = body[i..];
            if (tail.Length >= 10 && LocalLoad(tail, out int field) && field == body[7].Operand &&
                Integer(tail[2], 0) && Integer(tail[3], 32) && Integer(tail[4], 1) && tail[5].Opcode == 0x21 &&
                tail[6].Opcode == 0x05 && program.Literal(tail[6].Operand, tail[6].Next) == "バストショット番号" &&
                IndirectCall(tail[7..]) && BurikoProgramDispatch.Straight(program, tail[..10]))
                slotField = field;
            if (slotField < 0) continue;
            if (tail.Length >= 4 && tail[0].Opcode == 0x05 && LocalLoad(tail[1..], out field) && field == nameField &&
                tail[3] is { Opcode: 0x06, Modifier: 0x16 } file && BurikoProgramDispatch.Straight(program, tail[..4]) &&
                program.Literal(tail[0].Operand, tail[0].Next) is string alias &&
                aliases.TryGetValue(alias, out var candidate) && ChecksPicture(program, file.Operand))
            {
                archive = candidate;
                fileCheck = file.Next;
            }
            // The checked slot is the index of the bust-shot records copied and supplied to the renderer.
            int copyOffset = body[i].Offset;
            if (archive != null && fileCheck >= 0 &&
                SlotCopy(program, tail, slotField, out var table) &&
                BurikoProgramDispatch.Function(program, fileCheck).Any(item => item.Offset == copyOffset) &&
                PortraitRenderer(program, body[(i + 14)..], slotField, nameField, table) is int renderer)
                return new(registration.Opcode, "立绘",
                    $"BGI 0x{registration.Opcode:X} 立绘分发 @0x{registration.Offset:X} → 槽位记录 @0x{tail[13].Offset:X} → @0x{renderer:X}",
                    script.Id, "", archive);
        }
        return null;
    }

    private static bool ChecksPicture(BurikoProgram program, int entry)
    {
        var instructions = BurikoProgramDispatch.Function(program, entry);
        if (!Spilled(instructions, program, entry, 2, out int archive)) return false;
        int name = archive - 4;
        for (int i = 8; i + 6 < instructions.Length; i++)
        {
            var tail = instructions.AsSpan(i, 7);
            if (LocalLoad(tail, out int archiveLocal) && archiveLocal == archive &&
                LocalLoad(tail[2..], out int nameLocal) && nameLocal == name && IndirectCall(tail[4..]) &&
                BurikoProgramDispatch.Straight(program, tail)) return true;
        }
        return false;
    }

    private static bool SlotCopy(BurikoProgram program, ReadOnlySpan<BurikoProgram.Instruction> code,
        int slot, out (int Base, int Table) table)
    {
        table = default;
        if (code.Length < 14 || !code[0].IsInteger || !code[1].IsInteger || code[0].Operand <= 0 || code[1].Operand <= 0 ||
            code[2].Opcode != 0x20 || !Integer(code[3], 32) || !Integer(code[4], 84) ||
            code[5].Opcode != 0x22 || code[6].Opcode != 0x20 || !LocalLoad(code[7..], out int field) || field != slot ||
            !Integer(code[9], 84) || code[10].Opcode != 0x22 || code[11].Opcode != 0x20 ||
            !Integer(code[12], 84) || code[13].Opcode != 0x60 || !BurikoProgramDispatch.Straight(program, code[..14]))
            return false;
        table = (code[0].Operand, code[1].Operand);
        return true;
    }

    private static int? PortraitRenderer(BurikoProgram program, ReadOnlySpan<BurikoProgram.Instruction> code,
        int slot, int name, (int Base, int Table) table)
    {
        for (int i = 0; i + 5 < code.Length; i++)
        {
            var call = code[i..];
            if (call[0].Opcode is 0x17 or 0x14 || call[0] is { Opcode: 0x06, Modifier: 0x14 }) break;
            if (!LocalLoad(call, out int channel) || channel != slot || !call[2].IsInteger || call[2].Operand is not (1 or 2) ||
                !LocalLoad(call[3..], out int picture) || picture != name) continue;
            int cursor = 5;
            for (int argument = 3; argument < 21 && cursor < call.Length; argument++)
            {
                if (call[cursor].IsInteger) cursor++;
                else if (LocalLoad(call[cursor..], out _)) cursor += 2;
                else if (call.Length - cursor >= 4 && call[cursor].Opcode == 0x04 && call[cursor + 1].IsInteger &&
                    call[cursor + 2].Opcode == 0x20 && call[cursor + 3] is { Opcode: 0x08, Operand: 2 }) cursor += 4;
                else { cursor = call.Length; break; }
            }
            if (cursor >= call.Length || call[cursor] is not { Opcode: 0x06, Modifier: 0x16 } render ||
                !BurikoProgramDispatch.Straight(program, call[..(cursor + 1)])) continue;
            var renderer = BurikoProgramDispatch.Function(program, render.Operand);
            if (!Spilled(renderer, program, render.Operand, 21, out int sinkSlot)) continue;
            for (int j = 46; j + 13 < renderer.Length; j++)
                if (SlotCopy(program, renderer.AsSpan(j), sinkSlot, out var sink) && sink == table) return renderer[j + 13].Offset;
        }
        return null;
    }

    private static bool Spilled(ReadOnlySpan<BurikoProgram.Instruction> body, BurikoProgram program,
        int entry, int count, out int frame)
    {
        frame = 0;
        int prefix = 4 + 2 * count;
        if (body.Length < prefix || body[0].Offset != entry || body[0].Opcode != 0x10 || !body[1].IsInteger ||
            body[2].Opcode != 0x20 || body[3].Opcode != 0x11 || !BurikoProgramDispatch.Straight(program, body[..prefix]))
            return false;
        frame = body[1].Operand;
        for (int i = 0; i < count; i++)
            if (body[4 + i * 2] is not { Opcode: 0x04 } local || local.Operand != frame - (count - 1 - i) * 4 ||
                body[5 + i * 2] is not { Opcode: 0x0a, Operand: 2 }) return false;
        return true;
    }

    private static bool LocalLoad(ReadOnlySpan<BurikoProgram.Instruction> code, out int offset)
    {
        offset = -1;
        if (code.Length < 2 || code[0].Opcode != 0x04 || code[1] is not { Opcode: 0x08, Operand: 2 }) return false;
        offset = code[0].Operand;
        return true;
    }

    private static bool IndirectCall(ReadOnlySpan<BurikoProgram.Instruction> code) => code.Length >= 3 &&
        code[0].IsInteger && code[0].Operand >= 0x100 && code[1] is { Opcode: 0x08, Operand: 2 } && code[2].Opcode == 0x16;

    private static bool Integer(BurikoProgram.Instruction instruction, int value) => instruction.IsInteger && instruction.Operand == value;
}
