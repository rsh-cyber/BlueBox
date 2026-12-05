using System.Buffers.Binary;
using System.Globalization;

namespace BlueBox.Core;

internal static partial class YurisScenario
{
    internal sealed record MessageTextRules(IReadOnlyDictionary<string, string> Roles,
        IReadOnlyDictionary<char, char> QuotePairs, IReadOnlyList<StaticScenarioSource> SupportingScripts, string Evidence)
    {
        internal int LongestRole { get; } = Roles.Keys.Max(name => name.Length);
        internal LegacyMessageNames? Legacy { get; init; }
    }

    internal readonly record struct MessageTextReading(string Text, string Speaker, string Kind);
    internal readonly record struct MessageNameState(bool Unknown, bool Manual = false, string? Speaker = null, int? EvidenceOffset = null);

    private const string DefineNames = "ES.CHARNAME.DEFINE";
    private const string RegisterName = "es.CHAR.NAME";
    private const string RegisterMark = "es.CHAR.NAME.MARK.SET";
    private const string SearchNames = "es.CHAR.NAME.SEARCH";
    private const string CheckName = "es.TX.CHARNAME.CHK";
    private const string ShowName = "es.TX.NAME.SHOW";
    private const string StringLength = "es._strlen";
    private const string StringMid = "es._strmid";

    internal static MessageTextReading ClassifyMessageText(string text, MessageTextRules? rules, MessageNameState name = default)
    {
        var unresolved = new MessageTextReading(text, "", "script-text");
        if (rules is null || name.Unknown) return unresolved;
        if (name.Manual)
            return name.Speaker is { Length: > 0 } speaker ? new(text, speaker, "dialogue") : new(text, "", "narration");

        int open = 0;
        while (open < text.Length && !rules.QuotePairs.ContainsKey(text[open]))
        {
            char character = text[open];
            if (rules.QuotePairs.Values.Contains(character) ||
                (char.GetUnicodeCategory(character) is UnicodeCategory.OpenPunctuation or UnicodeCategory.InitialQuotePunctuation &&
                    rules.Roles.ContainsKey(text[..open]))) return unresolved;
            open++;
        }
        if (open == text.Length) return new(text, "", "narration");

        int close = FindMessageQuoteEnd(text, open, rules.QuotePairs);
        string prefix = text[..open];
        ReadOnlySpan<char> end = close >= 0 ? text.AsSpan(close + 1).Trim() : default;
        if (rules.Roles.TryGetValue(prefix, out string? role))
        {
            if (close <= open + 1 || !end.IsEmpty || text.AsSpan(open + 1, close - open - 1).Trim().IsEmpty) return unresolved;
            if (rules.Legacy?.UnresolvedRoles.Contains(prefix) == true) return unresolved;
            return new(text[open..], role, "dialogue");
        }

        // A short unknown label immediately before a whole quoted message could be a dynamic name.
        // A quotation with surrounding narrative text has no statically identified name window.
        if (close < 0 || end.IsEmpty && LooksLikeMessageName(prefix.AsSpan().Trim(), rules.LongestRole)) return unresolved;
        return new(text, "", "narration");
    }

    private static bool LooksLikeMessageName(ReadOnlySpan<char> prefix, int longestRole)
    {
        if (prefix.IsEmpty || prefix.Length > longestRole) return false;
        foreach (char character in prefix)
            if (!char.IsLetterOrDigit(character) && character is not ('・' or '々' or '？' or '?' or '／' or '/' or '-' or '_')) return false;
        return true;
    }

    private static int FindMessageQuoteEnd(string text, int open, IReadOnlyDictionary<char, char> pairs)
    {
        var closing = new Stack<char>();
        int firstClose = -1;
        for (int index = open; index < text.Length; index++)
        {
            char character = text[index];
            if (pairs.TryGetValue(character, out char match)) closing.Push(match);
            else if (pairs.Values.Contains(character))
            {
                if (!closing.TryPop(out char expected) || expected != character) return -1;
                if (closing.Count == 0 && firstClose < 0) firstClose = index;
            }
        }
        return closing.Count == 0 ? firstClose : -1;
    }

    private static MessageTextRules? ProveMessageText(StaticScenarioContext context, StaticScenarioSource schemaSource,
        CommandList schema, ScriptList? scripts, LabelList? labels,
        Func<int, (StaticScenarioSource Source, VerifiedScript Script)?> scriptByIndex)
    {
        if (scripts?.Version != schema.Version || labels?.Version != schema.Version) return null;
        var lookup = Resolve(SearchNames);
        var registration = Resolve(RegisterName);
        var marks = Resolve(RegisterMark);
        var definitions = Resolve(DefineNames);
        var init = Resolve("ES.FIRST.LOOP");
        var wordLoop = Resolve("es.TEXTTASK.LOOP");
        var receiveWord = Resolve("es.TX.100");
        var display = Resolve("es.TX.Main.103");
        var check = Resolve(CheckName);
        var length = Resolve(StringLength);
        var substring = Resolve(StringMid);
        if (lookup is null || registration is null || marks is null || definitions is null || init is null ||
            wordLoop is null || receiveWord is null || display is null || check is null ||
            length is null || substring is null) return null;

        if (!HasUnconditionalMessageCall(init, DefineNames) || !ProveMessageLookup(lookup, length, substring, out var tables)) return null;
        MessageRoutine[] supportingRoutines = [init, lookup, registration, marks, definitions, wordLoop, receiveWord, display, check, length, substring];
        LegacyMessageNames? legacy = null;
        Dictionary<string, string> roles;
        Dictionary<char, char> pairs;
        if (tables.Legacy is { } old)
        {
            var render = Resolve(LegacyNameSet);
            var readBody = Resolve("es.TX.100.2");
            var readReady = Resolve("es.TX.101");
            var ready = Resolve("es.TX.Ready");
            var reset = Resolve(LegacyTextInit);
            var gateSetter = Resolve(LegacyGateSetter);
            var clearWindow = Resolve("es.NAMEW.CLEAR");
            var drawText = Resolve(LegacyDrawName);
            if (render is null || readBody is null || readReady is null || ready is null || reset is null ||
                gateSetter is null || clearWindow is null || drawText is null ||
                !ProveLegacyMessageRegistration(registration, marks, tables, old, schema, context.Token, out long nameLimit, out int limitVariable) ||
                !ProveLegacyMessageDisplay(wordLoop, receiveWord, readBody, readReady, ready, display, check, render, reset,
                    gateSetter, clearWindow, drawText, tables, out var window) ||
                !ReadMessageRoles(definitions, tables, out roles, out pairs, out var unresolved, nameLimit)) return null;
            legacy = new(window.Gate, window.Name, window.Graphic, unresolved,
                new HashSet<int> { tables.Keys, tables.Displays, tables.Marks, tables.NameCount, tables.MarkCount,
                    tables.DisplayOverrides, old.SecondOverride, old.Graphics, limitVariable }, old.GlobalStorage, old.LocalStorage);
            legacy = legacy with { Calls = ReadLegacyNameCallGraph(legacy, schema, scripts, labels, scriptByIndex, context.Token) };
            supportingRoutines = [.. supportingRoutines, render, readBody, readReady, ready, reset, gateSetter, clearWindow, drawText];
        }
        else
        {
            var show = Resolve(ShowName);
            if (show is null || !ProveMessageRegistration(registration, marks, tables) ||
                !ProveMessageDisplay(wordLoop, receiveWord, display, check, show) ||
                !ReadMessageRoles(definitions, tables, out roles, out pairs, out _)) return null;
            supportingRoutines = [.. supportingRoutines, show];
        }

        var supporting = new[] { schemaSource, scripts.Source, labels.Source }.Concat(supportingRoutines.Select(routine => routine.Source))
            .DistinctBy(source => source.Asset.Id, StaticScenarioFiles.Names).ToArray();
        string evidence = $"YSTB 姓名窗 · YSLB {labels.Source.Asset.Id} · " +
            $"{lookup.Source.Asset.Id} 0x{lookup.Code[0].Offset:X} 行首登记名和开符 · " +
            $"{check.Source.Asset.Id} 0x{check.Code[0].Offset:X} · " +
            $"{definitions.Source.Asset.Id} 0x{definitions.Code[0].Offset:X} 角色定义";
        return new(roles, pairs, supporting, evidence) { Legacy = legacy };

        MessageRoutine? Resolve(string labelName)
        {
            context.Token.ThrowIfCancellationRequested();
            var matches = labels.Scripts.SelectMany(group => group.Select(label => (Index: group.Key, Label: label)))
                .Where(entry => string.Equals(entry.Label.Name, labelName, StringComparison.OrdinalIgnoreCase)).Take(2).ToArray();
            if (matches is not [var match] || !scripts.Paths.TryGetValue(match.Index, out var row) ||
                scriptByIndex(match.Index) is not { } script || script.Script.Layout.Version != schema.Version) return null;

            var all = labels.Scripts[match.Index].ToArray();
            if (all.Length != row.LabelCount || all.Any(label => label.Instruction >= script.Script.Layout.Count) ||
                all.Count(label => label.Instruction == match.Label.Instruction) != 1) return null;
            int start = match.Label.Instruction;
            int end = all.Where(label => label.Instruction > start).Select(label => label.Instruction)
                .DefaultIfEmpty(script.Script.Layout.Count).Min();
            return new(script.Source, ReadMessageInstructions(script.Script, schema, start, end, context.Token));
        }
    }

    private static MessageInstruction[] ReadMessageInstructions(VerifiedScript script, CommandList schema, int start, int end, CancellationToken token)
    {
        var code = new MessageInstruction[end - start];
        int position = script.Layout.Arguments;
        for (int index = 0; index < end; index++)
        {
            token.ThrowIfCancellationRequested();
            int offset = HeaderSize + index * InstructionSize;
            int opcode = script.Bytes[offset], count = script.Bytes[offset + 1];
            if (index >= start)
            {
                var operands = new Operand[count];
                for (int slot = 0; slot < count; slot++) operands[slot] = ReadOperand(script.Bytes, position + slot * OperandSize);
                code[index - start] = new(script, schema.Commands[opcode], schema.Operands[opcode], index, operands);
            }
            position += count * OperandSize;
        }
        return code;
    }

    private sealed record MessageRoutine(StaticScenarioSource Source, MessageInstruction[] Code);

    private readonly record struct MessageInstruction(VerifiedScript Script, string Command, Parameter[] Parameters, int Index, Operand[] Operands)
    {
        internal int Offset => HeaderSize + Index * InstructionSize;

        internal ReadOnlySpan<byte> Value(int slot) => (uint)slot < Operands.Length ? Script.Value(Operands[slot]) : [];

        internal ReadOnlySpan<byte> Value(string name, int type, int assignment = 0) =>
            Field(name, type, assignment) is { } operand ? Script.Value(operand) : [];

        internal string? Text(string name) => Field(name, 3) is { } operand ? Literal(Script, operand) : null;

        internal string? Called => Command == "GOSUB" ? Text("#") : null;

        internal bool Calls(string label) => string.Equals(Called, label, StringComparison.OrdinalIgnoreCase);

        internal bool JumpsTo(MessageInstruction target) =>
            Operands is [.., { Type: 0, Assignment: 0 } jump] && jump.Size == target.Index;

        private Operand? Field(string name, int type, int assignment = 0)
        {
            int id = Array.FindIndex(Parameters, parameter => parameter.Name == name);
            if (id < 0 || Array.FindLastIndex(Parameters, parameter => parameter.Name == name) != id) return null;
            // YSCM describes GOSUB/RETURN string fields as kind 1, whereas YSTB uses operand type 3.
            // VARACT and VARINFO use kind 0 even for string variables.
            if ((Command, Parameters[id].Type, type) is not (
                ("GOSUB" or "RETURN", 1 or 3, 3) or ("GOSUB" or "RETURN", 0, 1) or
                ("GO", 2 or 3, 3) or
                ("CG", 1 or 3, 3) or
                ("VARACT" or "VARINFO", 0, 1 or 3))) return null;
            Operand? found = null;
            foreach (var operand in Operands)
            {
                if (operand.Id != id) continue;
                if (found is not null || operand.Assignment != assignment || operand.Type != type) return null;
                found = operand;
            }
            return found;
        }
    }

    private static ReadOnlySpan<byte> One => [0x42, 1, 0, 1];
    private static ReadOnlySpan<byte> Zero => [0x42, 1, 0, 0];
    private static ReadOnlySpan<byte> LongZero => [0x4c, 8, 0, 0, 0, 0, 0, 0, 0, 0, 0];
    private static ReadOnlySpan<byte> Plus => [0x2b, 0, 0];
    private static ReadOnlySpan<byte> Minus => [0x2d, 0, 0];
    private static ReadOnlySpan<byte> Equal => [0x3d, 0, 0];
    private static ReadOnlySpan<byte> GreaterThan => [0x3e, 0, 0];
    private static ReadOnlySpan<byte> EndIndex => [0x29, 1, 0, 0];

    private readonly record struct MessageTables(int Keys, int Displays, int Marks, int NameCount, int MarkCount, int StringInput,
        int DisplayOverrides, int IntegerInput, LegacyMessageTables? Legacy);

    private static bool ProveMessageLookup(MessageRoutine lookup, MessageRoutine length, MessageRoutine substring, out MessageTables tables)
    {
        tables = default;
        var code = lookup.Code;
        string[] prefix = ["STR", "INT", "INT", "STR", "INT", "INT", "LOOP", "GOSUB", "LET", "GOSUB", "LET", "IF",
            "GOSUB", "LET", "LET", "LOOP", "IF", "LET", "LOOPBREAK", "IFEND", "LOOPEND", "IFEND", "LOOPEND", "STR",
            "IF", "LET", "IFEND"];
        bool legacy = code.Length == 31;
        string[] shape = legacy ? [.. prefix, "IF", "LET", "IFEND", "RETURN"] : [.. prefix, "RETURN"];
        if (!MessageShape(code, shape) || code[6].Operands.Length != 2 || code[11].Operands.Length != 3 ||
            code[15].Operands.Length != 2 || code[16].Operands.Length != 3 || code[18].Operands is not [{ Type: 1 }] ||
            !code[18].Value(0).SequenceEqual(new byte[] { 0x42, 1, 0, 2 }) ||
            !code[6].JumpsTo(code[22]) || !code[11].JumpsTo(code[21]) || !code[15].JumpsTo(code[20]) || !code[16].JumpsTo(code[19])) return false;

        var key = code[7].Value("PSTR", 3);
        var input = code[9].Value("PSTR", 3);
        var predicate = code[16].Value(0);
        var shown = code[23].Value(1);
        var selected = code[17].Value(0);
        var overrides = code[24].Value(0);
        if (!code[7].Calls(StringLength) || !code[9].Calls(StringLength) || !code[12].Calls(StringMid) ||
            key.Length != 16 || input.Length != 14 || predicate.Length != 44 || shown.Length != 16 || !IsMessageVariable(key[..6], 0x56) ||
            !IsMessageVariable(key[6..12], 0x48) || !key[12..].SequenceEqual(EndIndex) ||
            !IsMessageVariable(input[..6], 0x56) || !input[6..10].SequenceEqual(One) || !input[10..].SequenceEqual(EndIndex) ||
            !code[12].Value("PSTR", 3).SequenceEqual(input) || !code[12].Value("PINT2", 1).SequenceEqual(One) ||
            !MessagePlusOne(code[12].Value("PINT3", 1), code[8].Value(0))) return false;

        // Compare the copied prefix against the selected registration key plus the current opening mark.
        var result = code[^1];
        if (!IsMessageVariable(selected, 0x48) || !selected.SequenceEqual(code[4].Value(0)) || !code[4].Value(1).SequenceEqual(LongZero) ||
            !predicate[..6].SequenceEqual(code[13].Value(0)) || !predicate[6..12].SequenceEqual(key[..6]) ||
            !predicate[12..18].SequenceEqual(code[14].Value(0)) || !predicate[18..22].SequenceEqual(EndIndex) ||
            !IsMessageVariable(predicate[22..28], 0x56) || !predicate[28..38].SequenceEqual(key[6..]) ||
            !predicate[38..41].SequenceEqual(Plus) || !predicate[41..].SequenceEqual(Equal) ||
            !code[14].Value(1).SequenceEqual(key[6..12]) || !code[17].Value(1).SequenceEqual(code[14].Value(0)) ||
            !result.Value("RINT", 1).SequenceEqual(selected) || !result.Value("RINT2", 1).SequenceEqual(code[8].Value(0)) ||
            !result.Value("RSTR3", 3).SequenceEqual(code[23].Value(0)) || !shown[6..12].SequenceEqual(selected) ||
            !shown[12..].SequenceEqual(EndIndex) || !IsMessageVariable(shown[..6], 0x56) ||
            !IsMessageVariable(code[6].Value(0), 0x48) || !IsMessageVariable(code[15].Value(0), 0x48) ||
            !ProveMessageStringFunctions(length, substring, input) ||
            !ProveMessageLookupResults(code, selected, overrides, substring.Code[1].Value(1), legacy)) return false;

        LegacyMessageTables? old = legacy ? ReadLegacyMessageTables(code, selected) : null;
        if (legacy && old is null) return false;
        tables = new(MessageVariableId(key), MessageVariableId(shown), MessageVariableId(predicate[22..]),
            MessageVariableId(code[6].Value(0)), MessageVariableId(code[15].Value(0)), MessageVariableId(input),
            MessageVariableId(overrides), MessageVariableId(substring.Code[1].Value(1)), old);
        return true;
    }

    private static bool ProveMessageLookupResults(MessageInstruction[] code, ReadOnlySpan<byte> selected,
        ReadOnlySpan<byte> overrides, ReadOnlySpan<byte> integerInput, bool legacy)
    {
        var minimumSize = code[11].Value(0);
        var nameLength = code[8].Value(0);
        var textLength = code[10].Value(0);
        var overrideSource = code[25].Value(1);
        return IsMessageArgument(code[8].Value(1), null, 1) && code[8].Value(1).SequenceEqual(code[10].Value(1)) &&
            IsMessageVariable(textLength, 0x48) && minimumSize.Length == 22 && minimumSize[..6].SequenceEqual(textLength) &&
            minimumSize[6..12].SequenceEqual(nameLength) && minimumSize[12..16].SequenceEqual(One) && minimumSize[16..19].SequenceEqual(Plus) &&
            minimumSize[19..].SequenceEqual(new byte[] { 0x5a, 0, 0 }) && IsMessageArgument(code[13].Value(1), null, 1) &&
            overrides.Length == 23 && IsMessageVariable(overrides[..6], 0x56) && overrides[6..12].SequenceEqual(selected) &&
            overrides[12..16].SequenceEqual(EndIndex) && overrides[16..20].SequenceEqual(Zero) &&
            overrides[20..].SequenceEqual(legacy ? [0x5a, 0, 0] : GreaterThan) &&
            code[24].Operands.Length == 3 && code[24].JumpsTo(code[26]) && code[25].Value(0).SequenceEqual(code[23].Value(0)) &&
            overrideSource.Length == 26 && IsMessageVariable(overrideSource[..6], 0x56) &&
            overrideSource[6..22].SequenceEqual(overrides[..16]) && overrideSource[22..].SequenceEqual(EndIndex) &&
            IsMessageArgument(integerInput, null, 2);
    }

    private static bool ProveMessageStringFunctions(MessageRoutine length, MessageRoutine substring, ReadOnlySpan<byte> input)
    {
        var size = length.Code;
        var copy = substring.Code;
        if (!MessageShape(size, ["INT", "VARINFO", "RETURN"]) ||
            !MessageShape(copy, ["STR", "INT", "INT", "INT", "VARINFO", "IF", "IF", "IF", "LET", "IFEND", "VARACT", "IFEND", "IFEND", "RETURN"]))
            return false;
        return size[1].Value("LENGTH", 1).SequenceEqual(One) && size[1].Value("SET", 3).SequenceEqual(input) &&
            size[1].Value("LET", 1).SequenceEqual(size[2].Value("RINT", 1)) && IsMessageVariable(size[2].Value("RINT", 1), 0x48) &&
            IsMessageArgument(copy[1].Value(1), null, 2) && IsMessageArgument(copy[2].Value(1), MessageVariableId(copy[1].Value(1)), 3) &&
            ProveMessageSliceBounds(copy, input) &&
            copy[10].Value("COPY", 1).SequenceEqual(One) && copy[10].Value("SET", 3).SequenceEqual(input) &&
            copy[10].Value("POS", 1).SequenceEqual(copy[1].Value(0)) && copy[10].Value("LENGTH", 1).SequenceEqual(copy[2].Value(0)) &&
            copy[10].Value("LET", 3).SequenceEqual(copy[13].Value("RSTR", 3)) && IsMessageVariable(copy[13].Value("RSTR", 3), 0x48);
    }

    private static bool ProveMessageSliceBounds(MessageInstruction[] code, ReadOnlySpan<byte> input)
    {
        var position = code[1].Value(0);
        var requested = code[2].Value(0);
        var available = code[3].Value(0);
        if (!IsMessageVariable(position, 0x48) || !IsMessageVariable(requested, 0x48) || !IsMessageVariable(available, 0x48) ||
            position.SequenceEqual(requested) || position.SequenceEqual(available) || requested.SequenceEqual(available) ||
            !code[4].Value("LENGTH", 1).SequenceEqual(One) || !code[4].Value("SET", 3).SequenceEqual(input) ||
            !code[4].Value("LET", 1).SequenceEqual(available) || !MessagePositive(code[5].Value(0), available) ||
            !code[5].JumpsTo(code[12]) || !code[6].JumpsTo(code[11]) || !code[7].JumpsTo(code[9])) return false;
        byte[] requiresBounds = [.. position, .. Zero, .. GreaterThan, .. position, .. available, 0x53, 0, 0, 0x26, 0, 0,
            .. requested, .. Zero, .. GreaterThan, 0x26, 0, 0];
        byte[] remaining = [.. available, .. position, .. Minus, .. One, .. Plus];
        byte[] clampsLength = [.. requested, .. remaining, .. GreaterThan];
        return code[6].Value(0).SequenceEqual(requiresBounds) && code[7].Value(0).SequenceEqual(clampsLength) &&
            code[8].Value(0).SequenceEqual(requested) && code[8].Value(1).SequenceEqual(remaining);
    }

    private static bool ProveMessageRegistration(MessageRoutine names, MessageRoutine marks, MessageTables tables)
    {
        var code = marks.Code;
        return names.Code.Length == 34 && MessageAppend(names.Code, 0, tables.NameCount, tables.Keys, tables.StringInput, 1, 3) &&
            MessageAppend(names.Code, 3, null, tables.Displays, tables.StringInput, 2, 3) &&
            MessageAppend(names.Code, 9, null, tables.DisplayOverrides, tables.IntegerInput, 4, 1) &&
            ProveMessageRegistrationTail(names.Code, tables) && code.Length is 5 or 6 &&
            MessageAppend(code, 0, tables.MarkCount, tables.Marks, tables.StringInput, 1, 3) &&
            code[4] is { Command: "RETURN", Operands.Length: 0 } && (code.Length == 5 || code[5] is { Command: "END", Operands.Length: 0 });
    }

    private static ReadOnlySpan<byte> NegativeOne => [0x42, 1, 0, 1, 0x52, 0, 0];
    private static ReadOnlySpan<byte> Negative999 => [0x57, 2, 0, 0xe7, 3, 0x52, 0, 0];

    private static bool ProveMessageRegistrationTail(MessageInstruction[] code, MessageTables tables)
    {
        var variables = new HashSet<int> { tables.NameCount, tables.MarkCount, tables.Keys, tables.Displays,
            tables.DisplayOverrides, tables.Marks, tables.StringInput, tables.IntegerInput };
        foreach (int at in new[] { 6, 12, 15, 18, 21 })
        {
            var target = code[at + 1].Value("SET", at == 6 ? 3 : 1);
            if (!IsMessageVariable(target, 0x76)) return false;
            int id = MessageVariableId(target);
            if (!variables.Add(id) || !MessageAppend(code, at, null, id, at == 6 ? tables.StringInput : tables.IntegerInput,
                at == 6 ? (byte)3 : (byte)(5 + (at - 12) / 3), at == 6 ? 3 : 1)) return false;
        }
        if (!MessageShape(code[25..], ["IF", "GOSUB", "END", "IFEND", "IF", "GOSUB", "END", "IFEND", "RETURN"]) ||
            !code[25].JumpsTo(code[28]) || !code[29].JumpsTo(code[32]) ||
            !code[26].Calls("es._mes") || !code[30].Calls("es._mes") ||
            code[27].Operands.Length != 0 || code[31].Operands.Length != 0 || code[33].Operands.Length != 0) return false;
        byte[] custom = Test(9, Negative999, 0x21);
        byte[] styles = [.. Test(5, NegativeOne, 0x3d), .. Test(6, NegativeOne, 0x21), 0x26, 0, 0,
            .. Test(7, NegativeOne, 0x3d), 0x26, 0, 0, .. Test(8, NegativeOne, 0x21), 0x26, 0, 0];
        return code[25].Value(0).SequenceEqual(custom) && code[29].Value(0).SequenceEqual(styles);

        byte[] Test(byte field, ReadOnlySpan<byte> value, byte comparison) =>
            [0x56, 3, 0, (byte)(tables.IntegerInput >> 16), (byte)(tables.IntegerInput >> 8), (byte)tables.IntegerInput,
             0x42, 1, 0, field, .. EndIndex, .. value, comparison, 0, 0];
    }

    private static bool MessageAppend(MessageInstruction[] code, int start, int? count, int array, int input, byte field, int type)
    {
        var grow = code[start + 1];
        var size = code[start + 2];
        var store = code[start + 3];
        var destination = store.Value(0);
        var argument = store.Value(1);
        var sizeVariable = size.Value("LET", 1);
        return (count is null || code[start].Command == "LET" && code[start].Operands is [{ Assignment: 1 }, { Assignment: 0 }] &&
                IsMessageVariable(code[start].Value(0), 0x48, count.Value) && code[start].Value(1).SequenceEqual(One)) &&
            grow.Command == "VARACT" && grow.Value("DIMSIZE", 1, 1).SequenceEqual(One) &&
            size.Command == "VARINFO" && size.Value("DIMSIZE", 1).SequenceEqual(One) &&
            store.Command == "LET" && store.Operands is [{ Assignment: 0 }, { Assignment: 0 }] &&
            IsMessageVariable(grow.Value("SET", type), 0x76, array) && IsMessageVariable(size.Value("SET", type), 0x76, array) &&
            destination.Length == 31 && IsMessageVariable(destination[..6], 0x56, array) && sizeVariable.Length == 14 &&
            destination[6..20].SequenceEqual(sizeVariable) && destination[20..24].SequenceEqual(One) && destination[24..27].SequenceEqual(Minus) &&
            destination[27..].SequenceEqual(EndIndex) && IsMessageArgument(argument, input, field);
    }

    private static bool ProveMessageDisplay(MessageRoutine wordLoop, MessageRoutine read, MessageRoutine display, MessageRoutine check, MessageRoutine show)
    {
        int readCall = MessageCall(wordLoop, "es.TX.100"), displayCall = MessageCall(wordLoop, "es.TX.Main.103");
        int checkCall = MessageCall(display, CheckName), showCall = MessageCall(display, ShowName), lookupCall = MessageCall(check, SearchNames);
        if (readCall < 0 || displayCall <= readCall || checkCall < 1 || showCall <= checkCall || lookupCall < 0 ||
            lookupCall > check.Code.Length - 5 || read.Code.Length < 4 || !read.Code[3].Calls(StringLength)) return false;
        var input = check.Code[lookupCall].Value("PSTR", 3);
        var rank = check.Code[lookupCall + 1];
        var length = check.Code[lookupCall + 2];
        var alias = check.Code[lookupCall + 3];
        if (!IsMessageVariable(input, 0x48) || read.Code[1].Command != "LET" || !read.Code[1].Value(0).SequenceEqual(input) ||
            !IsMessageVariable(read.Code[1].Value(1), 0x48) || rank.Command != "LET" || length.Command != "LET" || alias.Command != "LET" ||
            !IsMessageArgument(rank.Value(1), null, 1) || !IsMessageArgument(length.Value(1), MessageVariableId(rank.Value(1)), 2) ||
            !IsMessageArgument(alias.Value(1), null, 3) || !IsMessageVariable(alias.Value(0), 0x48) ||
            !MessageEmptyCondition(display.Code[checkCall - 1], alias.Value(0), true)) return false;

        int logCall = -1;
        bool cut = false;
        for (int index = lookupCall + 4; index < check.Code.Length; index++)
        {
            var instruction = check.Code[index];
            if (instruction.Command == "VARACT" && instruction.Value("CUT", 1).SequenceEqual(One) &&
                instruction.Value("SET", 3).SequenceEqual(input) && instruction.Value("POS", 1).SequenceEqual(One) &&
                instruction.Value("LENGTH", 1).SequenceEqual(length.Value(0)) && check.Code[index - 1].Command == "IF" &&
                MessagePositive(check.Code[index - 1].Value(0), rank.Value(0))) cut = true;
            if (cut && instruction.Calls("es.LOG.W.NM") && instruction.Value("PSTR", 3).SequenceEqual(alias.Value(0))) logCall = instruction.Index;
        }

        int renderAlias = MessageCall(show, "es.TX.NAME.SHOW.TX");
        return logCall >= 0 && renderAlias >= 2 && MessageEmptyCondition(show.Code[renderAlias - 2], alias.Value(0), false);
    }

    private static bool MessageEmptyCondition(MessageInstruction instruction, ReadOnlySpan<byte> variable, bool equals)
    {
        var value = instruction.Value(0);
        return instruction.Command == (equals ? "IF" : "ELSE") && value.Length == variable.Length + 8 &&
            value[..variable.Length].SequenceEqual(variable) && value.Slice(variable.Length, 5).SequenceEqual(new byte[] { 0x4d, 2, 0, 0x22, 0x22 }) &&
            value[^3] == (equals ? 0x3d : 0x21) && value[^2] == 0 && value[^1] == 0;
    }

    private static bool MessagePositive(ReadOnlySpan<byte> expression, ReadOnlySpan<byte> variable) => IsMessageVariable(variable, 0x48) &&
        expression.Length == 13 && expression[..6].SequenceEqual(variable) && expression[6..10].SequenceEqual(Zero) &&
        expression[10..].SequenceEqual(GreaterThan);

    private static bool HasUnconditionalMessageCall(MessageRoutine routine, string label)
    {
        int index = MessageCall(routine, label);
        return index >= 0 && routine.Code[index].Operands.Length == 1 && HasUnconditionalMessageInstruction(routine.Code, index);
    }

    private static bool HasUnconditionalMessageInstruction(MessageInstruction[] code, int index, int start = 0)
    {
        int instruction = code[index].Index;
        for (int i = start; i < index; i++)
        {
            var preceding = code[i];
            if (preceding.Command is "GO" or "JUMP" or "END" or "RETURN" or "LOOPBREAK" or "LOOPNEXT") return false;
            if (preceding.Command is "IF" or "ELSE" or "LOOP" && preceding.Operands.Any(operand => operand.Type == 0 && operand.Size >= instruction)) return false;
        }
        return true;
    }

    private static bool ReadMessageRoles(MessageRoutine definitions, MessageTables tables, out Dictionary<string, string> roles,
        out Dictionary<char, char> pairs, out HashSet<string> unresolved, long nameLimit = -1)
    {
        roles = new(StringComparer.Ordinal);
        pairs = new();
        unresolved = new(StringComparer.Ordinal);
        for (int index = 0; index < definitions.Code.Length; index++)
        {
            var row = definitions.Code[index];
            if (row.Calls(RegisterMark))
            {
                if (row.Operands.Length != 2 || row.Text("PSTR") is not { Length: 1 } mark || MessageClosingMark(mark[0]) is not { } close ||
                    !pairs.TryAdd(mark[0], close)) return false;
            }
            else if (row.Calls(RegisterName))
            {
                string? key = row.Text("PSTR"), display = row.Text("PSTR2");
                if (!IsMessageName(key) || !IsMessageName(display) || row.Text("PSTR3") is not { } graphic) return false;
                if (tables.Legacy is not null)
                {
                    long? global = MessageInteger(row.Value("PINT4", 1)), local = MessageInteger(row.Value("PINT5", 1));
                    if (row.Operands.Length != 6 || global is not { } globalIndex || local is not { } localIndex ||
                        globalIndex < -1 || globalIndex >= nameLimit || localIndex < -1) return false;
                    bool dynamic = graphic.Length != 0 || globalIndex >= 0 || localIndex >= 0;
                    if (!roles.TryAdd(key!, display!) && (roles[key!] != display || unresolved.Contains(key!) != dynamic)) return false;
                    if (dynamic) unresolved.Add(key!);
                }
                else
                {
                    if (graphic.Length != 0 || !row.Value("PINT4", 1).SequenceEqual(Zero) || !row.Value("PINT5", 1).SequenceEqual(NegativeOne) ||
                        !row.Value("PINT6", 1).SequenceEqual(NegativeOne) || !row.Value("PINT7", 1).SequenceEqual(NegativeOne) ||
                        !row.Value("PINT8", 1).SequenceEqual(NegativeOne) || !row.Value("PINT9", 1).SequenceEqual(Negative999)) return false;
                    if (!roles.TryAdd(key!, display!) && roles[key!] != display) return false;
                }
            }
            else if (row.Command == "RETURN" && row.Operands.Length == 0)
                return roles.Count > 0 && pairs.Count > 0 &&
                    definitions.Code.Skip(index + 1).All(tail => tail.Command == "END" && tail.Operands.Length == 0);
            else if (row.Command != "INT" || row.Operands.Length != 2 || !IsMessageVariable(row.Value(0), 0x48) ||
                MessageVariableId(row.Value(0)) == tables.NameCount || MessageVariableId(row.Value(0)) == tables.MarkCount ||
                !IsMessageNumericLiteral(row.Value(1))) return false;
        }
        return false;
    }

    private static char? MessageClosingMark(char mark) => mark switch { '「' => '」', '『' => '』', '（' => '）', _ => null };

    private static bool MessageShape(MessageInstruction[] code, string[] commands) => code.Length == commands.Length &&
        code.Select(row => row.Command).SequenceEqual(commands);

    private static int MessageCall(MessageRoutine routine, string label)
    {
        int start = Array.FindIndex(routine.Code, row => row.Calls(label));
        return start >= 0 && start == Array.FindLastIndex(routine.Code, row => row.Calls(label)) ? start : -1;
    }

    private static bool IsMessageNumericLiteral(ReadOnlySpan<byte> value) => value is [0x42, 1, 0, _] or [0x57, 2, 0, _, _] or [0x49, 4, 0, _, _, _, _];

    private static long? MessageInteger(ReadOnlySpan<byte> value)
    {
        bool negative = value.Length > 3 && value[^3..].SequenceEqual(new byte[] { 0x52, 0, 0 });
        if (negative) value = value[..^3];
        long? number = value switch
        {
            [0x42, 1, 0, var small] => small,
            [0x57, 2, 0, _, _] => BinaryPrimitives.ReadUInt16LittleEndian(value[3..]),
            [0x49, 4, 0, _, _, _, _] => BinaryPrimitives.ReadUInt32LittleEndian(value[3..]),
            [0x4c, 8, 0, _, _, _, _, _, _, _, _] when !negative => BinaryPrimitives.ReadInt64LittleEndian(value[3..]),
            _ => null,
        };
        return negative ? -number : number;
    }

    private static bool IsMessageName([System.Diagnostics.CodeAnalysis.NotNullWhen(true)] string? value) =>
        !string.IsNullOrWhiteSpace(value) && value == value.Trim() && !value.Any(char.IsControl);

    private static bool MessagePlusOne(ReadOnlySpan<byte> expression, ReadOnlySpan<byte> length) =>
        IsMessageVariable(length, 0x48) && expression.Length == 13 && expression[..6].SequenceEqual(length) &&
        expression[6..10].SequenceEqual(One) && expression[10..].SequenceEqual(Plus);

    private static bool IsMessageArgument(ReadOnlySpan<byte> expression, int? array, byte field) => expression.Length == 14 &&
        IsMessageVariable(expression[..6], 0x56, array) && expression[6..10].SequenceEqual(new byte[] { 0x42, 1, 0, field }) &&
        expression[10..].SequenceEqual(EndIndex);

    private static bool IsMessageVariable(ReadOnlySpan<byte> expression, byte opcode, int? variable = null) =>
        expression is [var operation, 3, 0, _, _, _] && operation == opcode &&
            (variable is null || MessageVariableId(expression) == variable);

    private static int MessageVariableId(ReadOnlySpan<byte> expression) => expression[3] << 16 | expression[4] << 8 | expression[5];
}
