namespace BlueBox.Core;

internal static partial class YurisScenario
{
    private const string LegacyNameSet = "es.NameSet";
    private const string LegacyDrawName = "es.BT.FONT.DRAW.SET";
    private const string LegacyGateSetter = "es.TX.ACL.SET";
    private const string LegacyTextInit = "es.TextTask.Init";

    internal sealed record LegacyMessageNames(int Gate, int Name, int Graphic, IReadOnlySet<string> UnresolvedRoles,
        IReadOnlySet<int> RegistryVariables, int GlobalStorage, int LocalStorage)
    {
        internal LegacyNameCallGraph? Calls { get; init; }
    }

    private readonly record struct LegacyMessageTables(int Graphics, int SecondOverride, int GlobalStorage, int LocalStorage);
    private readonly record struct LegacyNameWindow(int Gate, int Name, int Graphic);

    private static LegacyMessageTables? ReadLegacyMessageTables(MessageInstruction[] code, ReadOnlySpan<byte> selected)
    {
        var fallback = code[27].Value(0);
        var replacement = code[28].Value(1);
        var graphic = code[30].Value("RSTR4", 3);
        if (fallback.Length != 23 || replacement.Length != 26 ||
            !IsMessageVariable(fallback[..6], 0x56) || !fallback[6..12].SequenceEqual(selected) ||
            !fallback[12..16].SequenceEqual(EndIndex) || !fallback[16..20].SequenceEqual(Zero) ||
            !fallback[20..].SequenceEqual(new byte[] { 0x5a, 0, 0 }) ||
            !code[27].JumpsTo(code[29]) || !code[28].Value(0).SequenceEqual(code[23].Value(0)) ||
            !IsMessageVariable(replacement[..6], 0x56) || !replacement[6..22].SequenceEqual(fallback[..16]) ||
            !replacement[22..].SequenceEqual(EndIndex) || graphic.Length != 16 || !IsMessageVariable(graphic[..6], 0x56) ||
            !graphic[6..12].SequenceEqual(selected) || !graphic[12..].SequenceEqual(EndIndex) ||
            !code[30].Value("RINT5", 1).SequenceEqual(code[10].Value(0)) || code[30].Operands.Length != 5) return null;
        return new(MessageVariableId(graphic), MessageVariableId(fallback),
            MessageVariableId(code[25].Value(1)), MessageVariableId(replacement));
    }

    private static bool ProveLegacyMessageRegistration(MessageRoutine names, MessageRoutine marks, MessageTables tables,
        LegacyMessageTables old, CommandList schema, CancellationToken token, out long nameLimit, out int limitVariable)
    {
        nameLimit = -1;
        limitVariable = -1;
        var code = names.Code;
        string[] prefix = ["IF", "GOSUB", "END", "IFEND"];
        if (code.Length != 21 || !MessageShape(code[..4], prefix) || !code[0].JumpsTo(code[3]) || !code[1].Calls("es._mes") ||
            code[2].Operands.Length != 0 || code[^1] is not { Command: "RETURN", Operands.Length: 0 }) return false;
        var maximum = code[0].Value(0);
        if (maximum.Length != 23 || !IsMessageArgument(maximum[..14], tables.IntegerInput, 4) ||
            !IsMessageVariable(maximum[14..20], 0x48) || !maximum[20..].SequenceEqual(new byte[] { 0x5a, 0, 0 })) return false;
        limitVariable = MessageVariableId(maximum[14..20]);
        int[] registry = [tables.NameCount, tables.MarkCount, tables.Keys, tables.Displays, tables.Marks, old.Graphics,
            tables.DisplayOverrides, old.SecondOverride, limitVariable];
        if (registry.Distinct().Count() != registry.Length ||
            !MessageAppend(code, 4, tables.NameCount, tables.Keys, tables.StringInput, 1, 3) ||
            !MessageAppend(code, 7, null, tables.Displays, tables.StringInput, 2, 3) ||
            !MessageAppend(code, 10, null, old.Graphics, tables.StringInput, 3, 3) ||
            !MessageAppend(code, 13, null, tables.DisplayOverrides, tables.IntegerInput, 4, 1) ||
            !MessageAppend(code, 16, null, old.SecondOverride, tables.IntegerInput, 5, 1)) return false;

        // The v500 registry has its counters and maximum initialized before the first callable entry.
        var initializers = ReadMessageInstructions(code[0].Script, schema, 0, code[0].Index, token);
        if (Declaration(tables.NameCount) != 0 || Declaration(tables.MarkCount) != 0 ||
            Declaration(limitVariable) is not > 0) return false;
        nameLimit = Declaration(limitVariable)!.Value;
        code = marks.Code;
        return code.Length is 5 or 6 && MessageAppend(code, 0, tables.MarkCount, tables.Marks, tables.StringInput, 1, 3) &&
            code[4] is { Command: "RETURN", Operands.Length: 0 } &&
            (code.Length == 5 || code[5] is { Command: "END", Operands.Length: 0 });

        long? Declaration(int variable)
        {
            if (initializers.Any(row => row.Command is not ("S_INT" or "S_STR"))) return null;
            var found = initializers.Where(row => IsMessageVariable(row.Value(0), 0x48, variable)).Take(2).ToArray();
            return found is [{ Command: "S_INT", Operands.Length: 2 } row] ? MessageInteger(row.Value(1)) : null;
        }
    }

    private static bool ProveLegacyMessageDisplay(MessageRoutine loop, MessageRoutine receive, MessageRoutine read, MessageRoutine prepare,
        MessageRoutine ready, MessageRoutine display, MessageRoutine check, MessageRoutine render, MessageRoutine reset,
        MessageRoutine gateSetter, MessageRoutine clearWindow, MessageRoutine drawText, MessageTables tables, out LegacyNameWindow window)
    {
        window = default;
        var receiveCode = receive.Code;
        if (!MessageShape(receiveCode, ["IF", "LET", "GOSUB", "IFEND", "LET", "RETURN"]) || receiveCode[2].Operands.Length != 1 ||
            !receiveCode[2].Calls("es.NAMEW.CLEAR") || !receiveCode[0].JumpsTo(receiveCode[3]) ||
            !WritesMessageVariable(receiveCode[1], receiveCode[0].Value(0), Zero, 1) ||
            clearWindow.Code[^1] is not { Command: "RETURN", Operands.Length: 0 }) return false;
        var phase = receiveCode[4].Value(0);
        var visible = receiveCode[1].Value(0);
        if (!IsMessageVariable(phase, 0x48) || !IsMessageVariable(visible, 0x48) || phase.SequenceEqual(visible) ||
            !WritesMessageVariable(receiveCode[4], phase, MessageByte(9), 1) ||
            !LegacyMessageDispatch(loop, phase, -1, "es.TX.100", 0, out int dispatchedReceive) ||
            !LegacyMessageDispatch(loop, phase, dispatchedReceive, "es.TX.100.2", 9, out int dispatchedRead) ||
            !LegacyMessageDispatch(loop, phase, dispatchedRead, "es.TX.101", 1, out int dispatchedPrepare) ||
            !LegacyMessageDispatch(loop, phase, dispatchedPrepare, "es.TX.Ready", 2, out int dispatchedReady) ||
            !LegacyMessageDispatch(loop, phase, dispatchedReady, "es.TX.Main.103", 3, out _) ||
            !LegacyPhaseEnding(prepare, phase, 2) || !LegacyPhaseEnding(ready, phase, 3) || !LegacyPhaseEnding(display, phase, 4)) return false;

        var displayCode = display.Code;
        int checkCall = MessageCall(display, CheckName), renderCall = MessageCall(display, LegacyNameSet);
        if (checkCall < 1 || checkCall + 1 >= renderCall || displayCode[checkCall].Operands.Length != 1 ||
            displayCode[renderCall].Operands.Length != 1 || displayCode[checkCall - 1].Command != "IF" ||
            !displayCode[checkCall - 1].JumpsTo(displayCode[checkCall + 1]) || displayCode[checkCall + 1].Command != "IFEND" ||
            !HasUnconditionalMessageInstruction(displayCode, renderCall)) return false;
        var gate = displayCode[checkCall - 1].Value(0);
        if (!IsMessageVariable(gate, 0x48) || gate.SequenceEqual(phase) ||
            !MessageShape(gateSetter.Code, ["LET", "RETURN"]) || gateSetter.Code[1].Operands.Length != 0 ||
            !IsMessageArgument(gateSetter.Code[0].Value(1), tables.IntegerInput, 1) ||
            !WritesMessageVariable(gateSetter.Code[0], gate, gateSetter.Code[0].Value(1), 1)) return false;

        int lookupCall = MessageCall(check, SearchNames);
        if (lookupCall < 0 || lookupCall + 8 >= check.Code.Length || check.Code[lookupCall].Operands.Length != 2 ||
            !HasUnconditionalMessageInstruction(check.Code, lookupCall)) return false;
        var input = check.Code[lookupCall].Value("PSTR", 3);
        var rank = check.Code[lookupCall + 1];
        var length = check.Code[lookupCall + 2];
        var name = check.Code[lookupCall + 3];
        var graphic = check.Code[lookupCall + 4];
        var cutGuard = check.Code[lookupCall + 6];
        var cut = check.Code[lookupCall + 7];
        if (!ProveLegacyWordRead(read, phase, input) || !LegacyMessageResult(rank, null, 1, 1) ||
            !LegacyMessageResult(length, MessageVariableId(rank.Value(1)), 2, 1) || !LegacyMessageResult(name, null, 3, 3) ||
            !LegacyMessageResult(graphic, MessageVariableId(name.Value(1)), 4, 3) || name.Value(0).SequenceEqual(graphic.Value(0)) ||
            !LegacyMessageResult(check.Code[lookupCall + 5], MessageVariableId(rank.Value(1)), 5, 1) ||
            cutGuard.Command != "IF" || !MessagePositive(cutGuard.Value(0), rank.Value(0)) ||
            !check.Code.Any(row => row.Command is "IFEND" or "ELSE" && cutGuard.JumpsTo(row)) ||
            cut.Command != "VARACT" || cut.Operands.Length != 4 || !cut.Value("CUT", 1).SequenceEqual(One) ||
            !cut.Value("SET", 3).SequenceEqual(input) || !cut.Value("POS", 1).SequenceEqual(One) ||
            !cut.Value("LENGTH", 1).SequenceEqual(length.Value(0)) ||
            !ProveLegacyNameRenderer(render, drawText, tables, visible, name.Value(0), graphic.Value(0)) ||
            !LegacyMessageInitialization(reset, gate, One, 1) ||
            !LegacyMessageInitialization(reset, name.Value(0), EmptyMessageString, 3) ||
            !LegacyMessageInitialization(reset, graphic.Value(0), EmptyMessageString, 3)) return false;
        window = new(MessageVariableId(gate), MessageVariableId(name.Value(0)), MessageVariableId(graphic.Value(0)));
        var inputs = new LegacyMessageNames(window.Gate, window.Name, window.Graphic, new HashSet<string>(), new HashSet<int>(), -1, -1);
        return !display.Code[(checkCall + 1)..renderCall].Any(row => ReadLegacyNameWrite(row, inputs).Effect != NameEffect.None) &&
            !check.Code[(lookupCall + 5)..].Any(row => ReadLegacyNameWrite(row, inputs).Effect != NameEffect.None);
    }

    private static bool LegacyMessageDispatch(MessageRoutine loop, ReadOnlySpan<byte> phase, int after,
        string label, byte value, out int index)
    {
        index = MessageCall(loop, label);
        int start = 0;
        if (loop.Code[0].Command == "LOOP")
        {
            if (loop.Code.Length < 4 || loop.Code[^2].Command != "LOOPEND" || !loop.Code[0].JumpsTo(loop.Code[^2]) ||
                MessageInteger(loop.Code[0].Value(0)) is not > 0) return false;
            start = 1;
        }
        if (index <= Math.Max(after, start) || index + 1 >= loop.Code.Length || loop.Code[index].Operands.Length != 1) return false;
        var guard = loop.Code[index - 1];
        byte[] equals = [.. phase, .. MessageByte(value), .. Equal];
        return guard.Command == "IF" && guard.Value(0).SequenceEqual(equals) && guard.JumpsTo(loop.Code[index + 1]) &&
            loop.Code[index + 1] is { Command: "IFEND", Operands.Length: 0 } &&
            HasUnconditionalMessageInstruction(loop.Code, index - 1, start);
    }

    private static bool LegacyPhaseEnding(MessageRoutine routine, ReadOnlySpan<byte> phase, byte value) =>
        routine.Code.Length > 1 && routine.Code[^1] is { Command: "RETURN", Operands.Length: 0 } &&
        WritesMessageVariable(routine.Code[^2], phase, MessageByte(value), 1) &&
        HasUnconditionalMessageInstruction(routine.Code, routine.Code.Length - 2);

    private static bool ProveLegacyWordRead(MessageRoutine read, ReadOnlySpan<byte> phase, ReadOnlySpan<byte> input)
    {
        var code = read.Code;
        // $0046 and $0047 are the VM text payload and its display-control stream.
        return MessageShape(code, ["LET", "LET", "GOSUB", "LET", "IF", "LET", "IFEND", "RETURN"]) &&
            IsMessageVariable(input, 0x48) && WritesMessageVariable(code[0], input, [0x48, 3, 0, 0x24, 0x46, 0], 3) &&
            IsMessageVariable(code[1].Value(0), 0x48) && WritesMessageVariable(code[1], code[1].Value(0), [0x48, 3, 0, 0x24, 0x47, 0], 3) &&
            code[2].Calls(StringLength) && code[2].Value("PSTR", 3).SequenceEqual(code[1].Value(0)) &&
            LegacyMessageResult(code[3], null, 1, 1) && code[4].JumpsTo(code[6]) &&
            WritesMessageVariable(code[5], phase, One, 1) && code[7].Operands.Length == 0;
    }

    private static bool LegacyMessageResult(MessageInstruction instruction, int? array, byte position, int type) =>
        IsMessageVariable(instruction.Value(0), 0x48) && IsMessageArgument(instruction.Value(1), array, position) &&
        WritesMessageVariable(instruction, instruction.Value(0), instruction.Value(1), type);

    private static bool ProveLegacyNameRenderer(MessageRoutine render, MessageRoutine draw, MessageTables tables,
        ReadOnlySpan<byte> visible, ReadOnlySpan<byte> name, ReadOnlySpan<byte> graphic)
    {
        var code = render.Code;
        int write = MessageCall(render, LegacyDrawName);
        if (write < 5 || code[^1] is not { Command: "RETURN", Operands.Length: 0 } ||
            code[write].Operands.Length != 4 || !code[write].Value("PSTR3", 3).SequenceEqual(name) ||
            !code[write].Value("PINT2", 1).SequenceEqual(Zero)) return false;
        int choose = Array.FindIndex(code, row => row.Command == "IF");
        if (choose < 0 || choose + 3 >= write || code[choose].Operands is not [_, { Type: 0, Assignment: 0 } next,
            { Type: 0, Assignment: 0 } end]) return false;
        int elseIndex = (int)next.Size - code[0].Index, endIndex = (int)end.Size - code[0].Index;
        if (elseIndex <= choose + 2 || elseIndex >= write || endIndex <= write || endIndex != code.Length - 2 ||
            code[elseIndex - 1].Command != "IFBLEND" || code[endIndex] is not { Command: "IFEND", Operands.Length: 0 } ||
            !LegacyNameNonEmpty(code[choose], graphic, "IF") || !LegacyNameNonEmpty(code[elseIndex], name, "ELSE") ||
            !WritesMessageVariable(code[choose + 1], visible, One, 1) || !WritesMessageVariable(code[elseIndex + 1], visible, One, 1)) return false;
        bool graphicDraw = false;
        for (int i = choose + 2; i < elseIndex; i++)
        {
            if (code[i].Command != "CG") continue;
            var path = code[i].Value("FILE", 3);
            graphicDraw |= path.SequenceEqual(graphic) || path.EndsWith([.. graphic, .. Plus]);
        }
        if (!graphicDraw) return false;

        int drawCall = MessageCall(draw, "es.FONT.DRAW.SET");
        if (drawCall < 1 || draw.Code[^1] is not { Command: "RETURN", Operands.Length: 0 } ||
            !HasUnconditionalMessageInstruction(draw.Code, drawCall)) return false;
        var drawn = draw.Code[drawCall].Value("PSTR2", 3);
        if (!IsMessageVariable(drawn, 0x48)) return false;
        int origin = -1;
        for (int i = 0; i < drawCall; i++)
        {
            if (!draw.Code[i].Value(0).SequenceEqual(drawn)) continue;
            if (origin >= 0 || draw.Code[i].Command != "STR" || draw.Code[i].Operands.Length != 2 ||
                !IsMessageArgument(draw.Code[i].Value(1), tables.StringInput, 3) || !HasUnconditionalMessageInstruction(draw.Code, i)) return false;
            origin = i;
        }
        return origin >= 0;
    }

    private static bool LegacyMessageInitialization(MessageRoutine reset, ReadOnlySpan<byte> field, ReadOnlySpan<byte> value, int type)
    {
        int assignment = -1;
        for (int i = 0; i < reset.Code.Length; i++)
        {
            if (!reset.Code[i].Value(0).SequenceEqual(field)) continue;
            if (assignment >= 0 || !WritesMessageVariable(reset.Code[i], field, value, type) ||
                !HasUnconditionalMessageInstruction(reset.Code, i)) return false;
            assignment = i;
        }
        return assignment >= 0 && reset.Code[^1] is { Command: "RETURN", Operands.Length: 0 };
    }

    private static bool LegacyNameNonEmpty(MessageInstruction condition, ReadOnlySpan<byte> variable, string command)
    {
        byte[] nonempty = [.. variable, .. EmptyMessageString, 0x21, 0, 0];
        return condition.Command == command && condition.Value(0).SequenceEqual(nonempty);
    }

    private static ReadOnlySpan<byte> EmptyMessageString => [0x4d, 2, 0, 0x22, 0x22];
    private static byte[] MessageByte(byte value) => [0x42, 1, 0, value];

    private static bool WritesMessageVariable(MessageInstruction instruction, ReadOnlySpan<byte> destination, ReadOnlySpan<byte> value, int type) =>
        instruction.Command == "LET" && instruction.Operands is [{ Id: 0, Assignment: 0 } left, { Id: 0, Assignment: 0 } right] &&
        left.Type == type && right.Type == type && instruction.Value(0).SequenceEqual(destination) && instruction.Value(1).SequenceEqual(value);

    private enum NameEffect { None, Gate, Text, Graphic, Draw, Reset, Registry, Unknown, UnknownRegistry }
    private readonly record struct MessageNameWrite(NameEffect Effect, long? Integer = null, string? Literal = null);

    private readonly record struct LegacyNameFlow(bool? Automatic, string? Name, string? Graphic, bool Registry, bool DrawingUnknown,
        int? EvidenceOffset)
    {
        internal static LegacyNameFlow Initial => new(true, "", "", true, false, null);

        internal LegacyNameFlow Uncertain() => new(null, null, null, Registry, true, null);

        internal LegacyNameFlow Apply(MessageNameWrite write, int offset) => write.Effect switch
        {
            NameEffect.Reset => Initial with { Registry = Registry },
            NameEffect.Gate => this with { Automatic = write.Integer is { } gate ? gate != 0 : null, DrawingUnknown = false, EvidenceOffset = offset },
            NameEffect.Text => this with { Name = write.Literal, EvidenceOffset = offset },
            NameEffect.Graphic => this with { Graphic = write.Literal, EvidenceOffset = offset },
            NameEffect.Draw => this with { DrawingUnknown = Automatic != false || Name is null || Graphic != "", EvidenceOffset = offset },
            NameEffect.Registry => this with { Registry = false, EvidenceOffset = offset },
            NameEffect.Unknown => Uncertain(),
            NameEffect.UnknownRegistry => Uncertain() with { Registry = false },
            _ => this,
        };

        internal MessageNameState Read()
        {
            if (DrawingUnknown || Automatic is null) return new(true);
            if (Automatic == true) return Registry ? default : new(true);
            if (Graphic != "" || Name is null || Name.Length != 0 && !IsMessageName(Name)) return new(true);
            return new(false, true, Name, EvidenceOffset);
        }

        internal LegacyNameFlow AfterMessage() => Automatic == true && !DrawingUnknown
            ? this with { Name = "", Graphic = null }
            // A display command may finish a name window or continue its current text task.
            // The next caller word is attributed only after a fresh literal or an explicit reset.
            : this with { Name = null, Graphic = null, EvidenceOffset = null };
    }

    private sealed record MessageNameAnalysis(Dictionary<int, MessageNameState> States, IReadOnlyList<StaticScenarioSource> SupportingScripts);

    private static MessageNameAnalysis? AnalyzeMessageNames(StaticScenarioSource source, VerifiedScript script, CommandList schema,
        MessageTextRules? rules, ScriptLabel[] scenes, bool verifiedLabels, CancellationToken token)
    {
        if (rules?.Legacy is not { Calls: { } graph } contract ||
            !Enumerable.Range(0, script.Layout.Count).Any(index => Command(index) is "WORD" or "_")) return null;
        var writes = new Dictionary<int, MessageNameWrite>();
        var otherCalls = new HashSet<int>();
        var supporting = new Dictionary<string, StaticScenarioSource>(StaticScenarioFiles.Names);
        var visitedRoutines = new HashSet<LegacyNameRoutine>();
        var controlTargets = new HashSet<int>();
        var loops = new List<(int Body, int End)>();
        var transfers = new List<(int At, LegacyNameRoutine[]? Destinations)>();
        int firstBackwardsEntry = script.Layout.Count;
        int position = script.Layout.Arguments;
        for (int index = 0; index < script.Layout.Count; index++)
        {
            token.ThrowIfCancellationRequested();
            int offset = HeaderSize + index * InstructionSize;
            int opcode = script.Bytes[offset], count = script.Bytes[offset + 1];
            string command = Command(index);
            if (command is not ("WORD" or "_") && count != 0)
            {
                var operands = new Operand[count];
                for (int slot = 0; slot < count; slot++)
                {
                    var operand = operands[slot] = ReadOperand(script.Bytes, position + slot * OperandSize);
                    if (!IsControlTransferOperand(command, count, slot) || operand.Size == 0) continue;
                    int target = (int)operand.Size;
                    controlTargets.Add(target);
                    if (target < script.Layout.Count) controlTargets.Add(target + 1);
                    if (target <= index) firstBackwardsEntry = Math.Min(firstBackwardsEntry, target);
                }
                var row = new MessageInstruction(script, command, schema.Operands[opcode], index, operands);
                var write = ReadLegacyNameWrite(row, contract);
                if (write.Effect != NameEffect.None) writes.Add(index, write);
                else if (command == "GOSUB")
                {
                    var (literal, prefix) = LegacyCallTarget(row);
                    var routines = graph.Targets(literal, prefix);
                    var effects = routines != null && AddNameCallEvidence(routines, visitedRoutines, supporting, token)
                        ? routines.Aggregate(PossibleNameWrite.None, (current, routine) => current | routine.Writes)
                        : PossibleNameWrite.Window | PossibleNameWrite.Registry;
                    var effect = effects switch
                    {
                        PossibleNameWrite.Window => NameEffect.Unknown,
                        PossibleNameWrite.Registry => NameEffect.Registry,
                        PossibleNameWrite.Window | PossibleNameWrite.Registry => NameEffect.UnknownRegistry,
                        _ => NameEffect.None,
                    };
                    if (effect == NameEffect.None) otherCalls.Add(index);
                    else writes.Add(index, new(effect));
                }
                if (command == "LOOP" && operands is [_, { Type: 0, Assignment: 0 } end] &&
                    end.Size > index + 1 && end.Size < script.Layout.Count && Command((int)end.Size) == "LOOPEND" &&
                    MessageInteger(row.Value(0)) != 1) loops.Add((index + 1, (int)end.Size));
                if (command is "GO" or "JUMP")
                {
                    var (literal, prefix) = LegacyCallTarget(row);
                    transfers.Add((index, graph.Targets(literal, prefix)));
                }
            }
            else if (command == "GOSUB") writes.Add(index, new(NameEffect.UnknownRegistry));
            else if (command is "GO" or "JUMP") transfers.Add((index, null));
            position += count * OperandSize;
        }
        if (writes.Count == 0) return supporting.Count == 0 ? null : new([], supporting.Values.ToArray());

        int[] writeLocations = writes.Keys.Order().ToArray();
        bool unknownTransfer = false;
        var transferTargets = new HashSet<LegacyNameRoutine>();
        int lastTransfer = -1;
        foreach (var (at, targets) in transfers)
        {
            if (at <= writeLocations[0]) continue;
            lastTransfer = at;
            if (targets is null) unknownTransfer = true;
            else transferTargets.UnionWith(targets);
        }
        var reentry = new HashSet<int>();
        if (transferTargets.Count > 0)
            unknownTransfer |= !AddNameTransferEvidence(transferTargets, source.Asset.Id, visitedRoutines, supporting, reentry, token);
        foreach (int target in reentry)
        {
            if (target <= lastTransfer) firstBackwardsEntry = Math.Min(firstBackwardsEntry, target);
            controlTargets.Add(target);
        }

        var loopEntries = new HashSet<int>();
        foreach (var (body, end) in loops)
        {
            int at = Array.BinarySearch(writeLocations, body);
            if (at < 0) at = ~at;
            if (at < writeLocations.Length && writeLocations[at] < end) loopEntries.Add(body);
        }
        var result = new Dictionary<int, MessageNameState>();
        var state = LegacyNameFlow.Initial;
        var entries = scenes.Where(scene => scene.Instruction != 0).Select(scene => scene.Instruction).ToHashSet();
        bool changed = false;
        bool registryMayChange = writes.Values.Any(write => write.Effect is NameEffect.Registry or NameEffect.UnknownRegistry);
        for (int index = 0; index < script.Layout.Count; index++)
        {
            token.ThrowIfCancellationRequested();
            string command = Command(index);
            if (index == 0 && (!verifiedLabels || unknownTransfer && scenes.Any(scene => scene.Instruction == 0)) ||
                index == firstBackwardsEntry || loopEntries.Contains(index) ||
                entries.Contains(index) && (changed || unknownTransfer) || changed && controlTargets.Contains(index))
            {
                state = state.Uncertain() with { Registry = !registryMayChange };
                changed = true;
            }
            if (writes.TryGetValue(index, out var write))
            {
                state = state.Apply(write, HeaderSize + index * InstructionSize);
                changed = true;
            }
            else if (changed && (otherCalls.Contains(index) && state.Automatic != true || command is "GO" or "JUMP" or "RETURN" or "END" or
                "LOAD" or "RETURNBREAK" or "LOOPEND" or "LOOPBREAK" or "LOOPCONTINUE"))
                state = state.Uncertain() with { Registry = !registryMayChange };

            if (command is not ("WORD" or "_")) continue;
            var message = state.Read();
            if (message != default) result.Add(index, message);
            state = state.AfterMessage();
        }
        return new(result, supporting.Values.ToArray());

        string Command(int index) => schema.Commands[script.Bytes[HeaderSize + index * InstructionSize]];
    }

    private static bool AddNameCallEvidence(LegacyNameRoutine[] targets, HashSet<LegacyNameRoutine> visited,
        Dictionary<string, StaticScenarioSource> supporting, CancellationToken token)
    {
        const int evidenceLimit = 8192;
        if (visited.Count >= evidenceLimit) return false;
        if (targets.All(visited.Contains)) return true;
        var stack = new Stack<LegacyNameRoutine>(targets);
        while (stack.TryPop(out var routine))
        {
            token.ThrowIfCancellationRequested();
            if (!visited.Add(routine)) continue;
            if (visited.Count >= evidenceLimit) return false;
            if (routine.Source is { } source) supporting.TryAdd(source.Asset.Id, source);
            foreach (var call in routine.Calls)
                if (!visited.Contains(call)) stack.Push(call);
        }
        return true;
    }

    private static bool AddNameTransferEvidence(HashSet<LegacyNameRoutine> targets, string source,
        HashSet<LegacyNameRoutine> visited, Dictionary<string, StaticScenarioSource> supporting, HashSet<int> reentry, CancellationToken token)
    {
        if (!AddNameCallEvidence(targets.ToArray(), visited, supporting, token)) return false;
        var reached = new HashSet<LegacyNameRoutine>();
        var stack = new Stack<LegacyNameRoutine>(targets);
        while (stack.TryPop(out var routine))
        {
            token.ThrowIfCancellationRequested();
            if (!reached.Add(routine)) continue;
            if (routine.UnknownContinuation) return false;
            if (StaticScenarioFiles.Names.Equals(routine.Source?.Asset.Id, source)) reentry.Add(routine.Instruction);
            foreach (var call in routine.Calls)
                if (!reached.Contains(call)) stack.Push(call);
        }
        return true;
    }

    private static MessageNameWrite ReadLegacyNameWrite(MessageInstruction row, LegacyMessageNames names)
    {
        if (row.Command == "GOSUB")
        {
            if (row.Calls(LegacyGateSetter))
                return new(NameEffect.Gate, row.Operands.Length == 2 ? MessageInteger(row.Value("PINT", 1)) : null);
            if (row.Calls(LegacyNameSet)) return new(NameEffect.Draw);
            if (row.Calls(LegacyTextInit)) return new(row.Operands.Length == 1 ? NameEffect.Reset : NameEffect.Unknown);
            if (row.Calls(RegisterName) || row.Calls(RegisterMark) || row.Calls(DefineNames)) return new(NameEffect.Registry);
            if (row.Calls(CheckName)) return new(NameEffect.Unknown);
            return default;
        }

        if (row.Command is "LET" or "INT" or "STR" or "S_INT" or "S_STR" or "G_INT" or "G_STR" or "F_INT" or "F_STR" or
            "G_INT2" or "G_STR2" or "G_INT3" or "G_STR3" or "FLT" or "F_FLT" or "S_FLT" or "G_FLT" or "G_FLT2" or "G_FLT3")
            return NameWrite(row, row.Value(0), names, literal: true);

        bool copy = row.Command == "VARACT" && row.Value("COPY", 1).SequenceEqual(One) && row.Operands.All(operand =>
            row.Parameters[operand.Id].Name is "COPY" or "SET" or "LET" or "POS" or "LENGTH");
        MessageNameWrite mutation = default;
        for (int i = 0; i < row.Operands.Length; i++)
        {
            int id = row.Operands[i].Id;
            if ((uint)id >= (uint)row.Parameters.Length) continue;
            string field = row.Parameters[id].Name;
            if (field != "LET" && !(row.Command == "VARACT" && field == "SET" && !copy)) continue;
            var write = NameWrite(row, row.Value(i), names, literal: false);
            if (write.Effect == NameEffect.None) continue;
            if (mutation.Effect == NameEffect.None || mutation.Effect == write.Effect) mutation = write;
            else if (mutation.Effect is NameEffect.Registry or NameEffect.UnknownRegistry || write.Effect == NameEffect.Registry)
                mutation = new(NameEffect.UnknownRegistry);
            else mutation = new(NameEffect.Unknown);
        }
        return mutation;
    }

    private static MessageNameWrite NameWrite(MessageInstruction row, ReadOnlySpan<byte> target, LegacyMessageNames names, bool literal)
    {
        if (target.Length < 6 || target[0] is not (0x48 or 0x56 or 0x76) || target[1] != 3 || target[2] != 0) return default;
        int id = MessageVariableId(target);
        if (names.RegistryVariables.Contains(id)) return new(NameEffect.Registry);
        if (id == names.GlobalStorage || id == names.LocalStorage)
        {
            // Registered dynamic aliases are already pending. A write to the empty name sentinel can also
            // change narration. A nonzero literal index cannot reach it, and clearing a cell preserves it.
            if (literal && target[0] == 0x56 && WritesMessageVariable(row, target, EmptyMessageString, 3)) return default;
            if (target is not [0x56, ..] || !target.EndsWith(EndIndex) ||
                MessageInteger(target[6..^4]) is null or 0) return new(NameEffect.Registry);
            return default;
        }
        NameEffect effect = id == names.Gate ? NameEffect.Gate : id == names.Name ? NameEffect.Text :
            id == names.Graphic ? NameEffect.Graphic : NameEffect.None;
        if (effect == NameEffect.None) return default;
        if (!literal || !IsMessageVariable(target, 0x48) ||
            row.Operands is not [{ Assignment: 0 }, { Assignment: 0 } value]) return new(effect);
        return effect == NameEffect.Gate
            ? new(effect, value.Type == 1 ? MessageInteger(row.Value(1)) : null)
            : new(effect, Literal: Literal(row.Script, value));
    }
}
