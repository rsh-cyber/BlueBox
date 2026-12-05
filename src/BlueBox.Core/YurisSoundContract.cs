using System.Buffers.Binary;
using System.Globalization;

namespace BlueBox.Core;

internal static partial class YurisScenario
{
    private enum SoundChannel { Music, Effect, Voice }
    private readonly record struct SoundCall(int? Channel, string? Id, int? ExtensionMode, int? Loop, int? Wait);
    private readonly record struct SoundRoute(SoundChannel Channel, string Reference);
    private sealed record SoundBand(int Lower, int Upper, SoundChannel Channel, string Folder);
    private static readonly HashSet<string> SoundRegistrationCalls = new(StringComparer.OrdinalIgnoreCase)
    {
        "es.BGMDEF", "es.SEDEF", "es.VO.PATHDEF", "es.VO.PATH.FOLDER.SET", "es.VO.OTHER.PATH.FOLDER.SET",
        "es.VO.OTHER.PATHDEF.SET", "es.VO.PATH.STR.SET",
    };

    private sealed record SoundContract(SoundBand[] Bands, string? ExplicitVoiceExtension, bool HasLoopWaitGuard,
        IReadOnlyDictionary<string, string> MusicAliases, IReadOnlyDictionary<string, string> EffectAliases,
        SoundVoiceDirectories? VoiceDirectories, IReadOnlyList<StaticScenarioSource> SupportingScripts, IReadOnlySet<int> ProtectedVariables,
        int FolderTable, IReadOnlySet<(int Row, int Column)> FolderCells, IReadOnlySet<string> OverwritingCalls)
    {
        internal bool TryResolve(SoundCall call, out SoundRoute route)
        {
            route = default;
            if (call is not { Channel: int channel, Id: { Length: > 0 and <= 255 } id, ExtensionMode: int mode } || !SoundFileId(id) ||
                Bands.FirstOrDefault(band => channel > band.Lower && channel <= band.Upper) is not { } match ||
                HasLoopWaitGuard && (call.Wait is not (0 or 1) || call.Wait == 1 && call.Loop is not > 0)) return false;
            if (match.Channel == SoundChannel.Voice)
            {
                if (mode != 0 && (mode != 1 || ExplicitVoiceExtension is null || Path.HasExtension(id))) return false;
                if (mode == 1) id += ExplicitVoiceExtension;
                id = (VoiceDirectories?.Select(id) ?? "") + id;
            }
            else
            {
                // In this wrapper, the extension flag changes the alias lookup key before FILE uses the original ID.
                if (mode != 0) return false;
                var aliases = match.Channel == SoundChannel.Music ? MusicAliases : EffectAliases;
                id = aliases.GetValueOrDefault(id, id);
            }
            if (StaticScenarioFiles.Member(match.Folder + id) is not { } file) return false;
            route = new(match.Channel, file);
            return true;
        }
    }

    private static bool SoundFileId(string id) => id.Length is > 0 and <= 255 && id == id.Trim() &&
        !id.Contains('/') && !id.Contains('\\') && StaticScenarioFiles.Member(id) == id &&
        (!Path.HasExtension(id) || Path.GetExtension(id).Equals(".ogg", StringComparison.OrdinalIgnoreCase) ||
            Path.GetExtension(id).Equals(".wav", StringComparison.OrdinalIgnoreCase));

    private static string? GosubTarget(VerifiedScript script, Parameter[] parameters, int start, int count) =>
        SoundCallField(script, parameters, start, count, "#", 1, 3) is { } target ? Literal(script, target) : null;

    private static Operand? SoundCallField(VerifiedScript script, Parameter[] parameters, int start, int count,
        string name, byte fieldType, int operandType)
    {
        int id = Array.FindIndex(parameters, parameter => parameter.Name == name);
        if (id < 0 || parameters[id].Type != fieldType || id != Array.FindLastIndex(parameters, parameter => parameter.Name == name)) return null;
        Operand? match = null;
        for (int slot = 0; slot < count; slot++)
        {
            var operand = ReadOperand(script.Bytes, start + slot * OperandSize);
            if (operand.Id != id) continue;
            if (match != null || operand.Type != operandType || operand.Assignment != 0) return null;
            match = operand;
        }
        return match;
    }

    private static bool TryReadSoundCall(VerifiedScript script, Parameter[] parameters, int start, int count, out SoundCall call)
    {
        call = default;
        if (!string.Equals(GosubTarget(script, parameters, start, count), "es.SND", StringComparison.OrdinalIgnoreCase)) return false;
        Span<bool> fields = stackalloc bool[256];
        fields.Clear();
        Span<bool> parameterSlots = stackalloc bool[17];
        parameterSlots.Clear();
        int? channel = null, extension = 0, loop = null, wait = null;
        string? id = null;
        for (int slot = 0; slot < count; slot++)
        {
            var operand = ReadOperand(script.Bytes, start + slot * OperandSize);
            if (operand.Id >= parameters.Length || fields[operand.Id] || operand.Assignment != 0) return true;
            fields[operand.Id] = true;
            var parameter = parameters[operand.Id];
            if (parameter.Name != "#")
            {
                int? number = SoundParameterSlot(parameter.Name);
                int expected = parameter.Name.StartsWith("PINT", StringComparison.Ordinal) ? 1 :
                    parameter.Name.StartsWith("PFLT", StringComparison.Ordinal) ? 2 : 3;
                int expectedType = expected == 1 ? 0 : expected == 2 ? 2 : 1;
                if (number is not { } index || parameterSlots[index] || operand.Type != expected || parameter.Type != expectedType) return true;
                parameterSlots[index] = true;
            }
            if (parameter.Name == "PINT")
                channel = parameter.Type == 0 && operand.Type == 1 ? SoundInteger(script.Value(operand)) : null;
            else if (parameter.Name == "PINT5")
                loop = parameter.Type == 0 && operand.Type == 1 ? SoundIntegerParameter(script.Value(operand)) : null;
            else if (parameter.Name == "PINT6")
                wait = parameter.Type == 0 && operand.Type == 1 ? SoundInteger(script.Value(operand)) : null;
            else if (parameter.Name == "PINT9")
                extension = parameter.Type == 0 && operand.Type == 1 ? SoundInteger(script.Value(operand)) : null;
            else if (parameter.Name == "PSTR2" && parameter.Type == 1)
                id = Literal(script, operand);
        }
        if (!SoundParameterDefinition(parameters, "PINT", 0) || !SoundParameterDefinition(parameters, "PSTR2", 1) ||
            (parameters.Any(parameter => parameter.Name == "PINT9") && !SoundParameterDefinition(parameters, "PINT9", 0))) return true;
        call = new(channel, id, extension, loop, wait);
        return true;
    }

    private static bool SoundParameterDefinition(Parameter[] parameters, string name, int type) =>
        parameters.Count(parameter => parameter.Name == name) == 1 && parameters.Any(parameter => parameter.Name == name && parameter.Type == type);

    private static int? SoundParameterSlot(string name)
    {
        if (name.Length < 4 || name[..4] is not ("PINT" or "PFLT" or "PSTR")) return null;
        if (name.Length == 4) return 1;
        return name[4] != '0' && int.TryParse(name.AsSpan(4), NumberStyles.None, CultureInfo.InvariantCulture, out int number) && number is >= 2 and <= 16
            ? number : null;
    }

    private static int? SoundInteger(ReadOnlySpan<byte> value)
    {
        long number = value switch
        {
            [0x42, 1, 0, var small] => small,
            [0x57, 2, 0, _, _] => BinaryPrimitives.ReadUInt16LittleEndian(value[3..]),
            [0x49, 4, 0, _, _, _, _] => BinaryPrimitives.ReadInt32LittleEndian(value[3..]),
            [0x4c, 8, 0, _, _, _, _, _, _, _, _] => BinaryPrimitives.ReadInt64LittleEndian(value[3..]),
            _ => long.MinValue,
        };
        return number is >= int.MinValue and <= int.MaxValue ? (int)number : null;
    }

    private static int? SoundIntegerParameter(ReadOnlySpan<byte> value) =>
        value.EndsWith(new byte[] { 0x52, 0, 0 }) && SoundInteger(value[..^3]) is >= 0 and int magnitude
            ? -magnitude : SoundInteger(value);

    private readonly record struct SoundToken(char Op, int Number = 0, string? Text = null);
    private readonly record struct SoundOperand(Operand Descriptor, Parameter? Field, SoundToken[] Value);

    private sealed record SoundInstruction(int Index, string Command, SoundOperand[] Operands)
    {
        internal SoundToken[] Value(int slot) => slot < Operands.Length ? Operands[slot].Value : [];
        internal SoundToken[] Field(string name, int type, int assignment = 0)
        {
            var matches = Operands.Where(operand => operand.Field?.Name == name).Take(2).ToArray();
            int fieldType = Command switch { "GO" => 2, "VARACT" or "VARINFO" => 0, _ => type == 3 ? 1 : type == 1 ? 0 : type };
            return matches is [var match] && match.Field?.Type == fieldType &&
                match.Descriptor.Type == type && match.Descriptor.Assignment == assignment ? match.Value : [];
        }
        internal string? Text(string name) => Field(name, 3) is [{ Op: 'M', Text: var text }] ? text : null;
        internal bool Calls(string name) => Command == "GOSUB" && string.Equals(Text("#"), name, StringComparison.OrdinalIgnoreCase);
        internal bool IsAssignment => Command is "INT" or "STR" or "LET" or "S_INT" or "S_STR";
        internal bool Assigns(SoundToken target, int assignment = 0) => IsAssignment && Operands is [var left, var right] &&
            left.Value is [var variable] && variable == target && left.Descriptor.Assignment == assignment && right.Descriptor.Assignment == 0;
    }

    private sealed record SoundRoutine(StaticScenarioSource Source, SoundInstruction[] Code,
        SoundInstruction[] AllCode, IReadOnlyDictionary<string, int> Entries);
    private readonly record struct SoundRange(int Lower, int Upper);
    private readonly record struct SoundCase(SoundRange Range, SoundToken[] Value);

    private sealed record SoundCallingConvention(int IntegerParameters, int StringParameters, int StringReturns, int LoopVariable)
    {
        internal SoundToken[] PInt(int index) => SoundIndex(IntegerParameters, '@', index);
        internal SoundToken[] PStr(int index) => SoundIndex(StringParameters, '$', index);
        internal SoundToken[] RStr(int index) => SoundIndex(StringReturns, '$', index);
        internal SoundToken Loop => Var('H', '@', LoopVariable);
    }

    private static readonly SoundCallingConvention CurrentSoundConvention = new(53, 55, 62, 48);
    private static readonly SoundCallingConvention LegacySoundConvention = new(34, 36, 40, 32);

    private static SoundToken N(int value) => new('N', value);
    private static SoundToken S(string value) => new('M', Text: value);
    private static SoundToken Op(char value) => new(value);
    private static SoundToken Var(char kind, char type, int id) => new(kind, (type << 16) | id);
    private static SoundToken ArrayOf(SoundToken scalar) => scalar with { Op = 'V' };
    private static bool Scalar(SoundToken token, char type) => token.Op == 'H' && token.Number >> 16 == type;
    private static bool SoundArray(SoundToken token, char type) => token.Op == 'V' && token.Number >> 16 == type;
    private static SoundToken[] SoundIndex(int id, char type, int index) => [Var('V', type, id), N(index), Op(')')];

    private static SoundToken[] ReadSoundTokens(VerifiedScript script, Operand operand)
    {
        var value = script.Value(operand);
        var tokens = new List<SoundToken>();
        while (!value.IsEmpty)
        {
            int size = BinaryPrimitives.ReadUInt16LittleEndian(value[1..]);
            var token = value[..(3 + size)];
            char opcode = (char)token[0];
            tokens.Add(opcode switch
            {
                'B' or 'W' or 'I' or 'L' when SoundInteger(token) is int number => N(number),
                'H' or 'V' or 'v' => Var(opcode, (char)token[3], BinaryPrimitives.ReadUInt16LittleEndian(token[4..])),
                'M' => S(ReadQuoted(token[3..], script.TextEncoding)),
                ')' when token[3] == 0 => Op(')'),
                _ when size == 0 => Op(opcode),
                _ => Op('?'),
            });
            value = value[token.Length..];
        }
        return tokens.ToArray();
    }

    private static SoundContract? ProveSoundContract(CommandList schema, StaticScenarioSource schemaSource, ScriptList? scripts,
        LabelList? labels, Func<int, (StaticScenarioSource Source, VerifiedScript Script)?> scriptByIndex, CancellationToken token)
    {
        if (scripts?.Version != schema.Version || labels?.Version != schema.Version) return null;
        var byName = labels.Scripts.SelectMany(group => group.Select(label => (Script: group.Key, Label: label)))
            .Where(entry => entry.Label.Name != null).ToLookup(entry => entry.Label.Name!, StringComparer.OrdinalIgnoreCase);
        var proof = new List<StaticScenarioSource> { schemaSource, labels.Source, scripts.Source };
        var loaded = new Dictionary<int, (StaticScenarioSource Source, SoundInstruction[] Code, IReadOnlyDictionary<string, int> Entries)>();
        var main = Resolve("es.SND", "es.SND.LEnd");
        var voiceCheck = Resolve("es.VoiceFileCheck");
        var startup = Resolve("ES.FIRST.LOOP");
        var folders = Resolve("ES.FOLDER.DEFINE");
        var channels = Resolve("es.SOUND.INIT");
        var convention = schema.Version == 500 ? LegacySoundConvention : CurrentSoundConvention;
        if (main is null || voiceCheck is null || startup is null || folders is null || channels is null ||
            !SoundStartupCalls(startup, "ES.FOLDER.DEFINE", "es.SOUND.INIT") ||
            !ProveSoundProgram(main, folders, channels, convention, out var bands, out var extension, out var aliases,
                out var voice, out bool loopWait)) return null;

        var protectedVariables = voice.Protected.Concat(aliases.SelectMany(alias => new[] { alias.Count, alias.Keys, alias.Values })).ToArray();
        SoundVoiceDirectories? voiceDirectories = null;
        bool provedVoice = convention == LegacySoundConvention
            ? ProveLegacySoundVoice(voiceCheck, protectedVariables, startup, ResolveRoutine, convention, out voiceDirectories, out var voiceTables)
            : ProveSoundVoice(voiceCheck, voice, startup, ResolveRoutine, convention, out voiceTables);
        protectedVariables = [.. protectedVariables, .. voiceTables];
        var helperNames = voice.Helpers.Concat(voiceCheck.Code.Where(row => row.Calls("es._strleft")).Select(_ => "es._strleft"));
        foreach (string helperName in helperNames.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (Resolve(helperName) is not { } helper || !SoundAuxiliary(helperName, helper, protectedVariables, convention)) return null;
        }
        if (!provedVoice)
            bands = bands.Where(band => band.Channel != SoundChannel.Voice).ToArray();

        if (SoundChangesProtected(startup.Code, protectedVariables) || SoundChangesProtected(channels.Code, protectedVariables,
                allowed: voice.Groups)) return null;
        var music = ProveSoundAliases(SoundChannel.Music, aliases, startup, ResolveRoutine, convention, protectedVariables);
        var effect = ProveSoundAliases(SoundChannel.Effect, aliases, startup, ResolveRoutine, convention, protectedVariables);
        var callEffects = ReadSoundCallEffects(schema, scripts, labels, scriptByIndex, voice, aliases, voiceTables, token);
        if (!SoundStartupEffects(startup, channels, callEffects)) return null;
        bands = bands.Where(band => (band.Channel != SoundChannel.Music || music != null) &&
            (band.Channel != SoundChannel.Effect || effect != null)).ToArray();
        return bands.Length == 0 ? null : new(bands, extension, loopWait, music ?? new(StringComparer.Ordinal), effect ?? new(StringComparer.Ordinal),
            voiceDirectories,
            proof.DistinctBy(source => source.Asset.Id, StaticScenarioFiles.Names).ToArray(),
            protectedVariables.Select(variable => variable.Number).ToHashSet(), voice.Folders.Number, voice.FolderCells,
            callEffects.Keys.ToHashSet(StringComparer.OrdinalIgnoreCase));

        SoundRoutine? ResolveRoutine(string name) => Resolve(name);

        SoundRoutine? Resolve(string name, string? internalLabel = null)
        {
            token.ThrowIfCancellationRequested();
            if (byName[name].Take(2).ToArray() is not [var chosen] || !scripts.Paths.TryGetValue(chosen.Script, out var definition)) return null;
            if (!loaded.TryGetValue(chosen.Script, out var body))
            {
                if (scriptByIndex(chosen.Script) is not { } file || file.Script.Layout.Version != schema.Version ||
                    file.Source.Overlay != null || file.Script.Layout.Count > 25000) return null;
                var group = labels.Scripts[chosen.Script].ToArray();
                if (group.Length != definition.LabelCount || group.Any(label => label.Instruction >= file.Script.Layout.Count)) return null;
                var entries = group.ToDictionary(label => label.Name!, label => label.Instruction, StringComparer.Ordinal);
                body = (file.Source, DecodeSoundInstructions(file.Script, schema, token), entries);
                loaded.Add(chosen.Script, body);
            }
            int start = chosen.Label.Instruction;
            if (body.Entries.Count(entry => entry.Value == start) != 1) return null;
            int end = body.Entries.Where(entry => entry.Value > start && !string.Equals(entry.Key, internalLabel, StringComparison.OrdinalIgnoreCase))
                .Select(entry => entry.Value).DefaultIfEmpty(body.Code.Length).Min();
            proof.Add(body.Source);
            return new(body.Source, body.Code[start..end], body.Code, body.Entries);
        }
    }

    private static SoundInstruction[] DecodeSoundInstructions(VerifiedScript script, CommandList schema, CancellationToken token)
    {
        int position = script.Layout.Arguments;
        var code = new SoundInstruction[script.Layout.Count];
        for (int index = 0; index < code.Length; index++)
        {
            token.ThrowIfCancellationRequested();
            int point = HeaderSize + index * InstructionSize;
            byte opcode = script.Bytes[point];
            string command = schema.Commands[opcode];
            var fields = schema.Operands[opcode];
            var args = new SoundOperand[script.Bytes[point + 1]];
            for (int slot = 0; slot < args.Length; slot++, position += OperandSize)
            {
                var operand = ReadOperand(script.Bytes, position);
                SoundToken[] value = command is "WORD" or "RETURNCODE" || IsControlTransferOperand(command, args.Length, slot)
                    ? [] : ReadSoundTokens(script, operand);
                args[slot] = new(operand, operand.Id < fields.Length ? fields[operand.Id] : null, value);
            }
            code[index] = new(index, command, args);
        }
        return code;
    }

    private static bool SoundStartupCalls(SoundRoutine init, params string[] names)
    {
        int previous = -1;
        foreach (string name in names)
        {
            int index = Array.FindIndex(init.Code, row => row.Calls(name));
            if (index <= previous || index != Array.FindLastIndex(init.Code, row => row.Calls(name)) || init.Code[index].Operands.Length != 1 ||
                init.Code.Take(index).Any(row => row.Command is "GO" or "RETURN" or "END" ||
                    row.Operands.Where((_, slot) => IsControlTransferOperand(row.Command, row.Operands.Length, slot))
                        .Any(operand => operand.Descriptor.Size >= init.Code[index].Index))) return false;
            previous = index;
        }
        return true;
    }

    private sealed record SoundVoiceProjection(SoundToken[] Protected, SoundToken Folders, SoundToken Groups,
        IReadOnlySet<(int Row, int Column)> FolderCells, string[] Helpers);
    private sealed record SoundAliasProjection(SoundChannel Channel, SoundToken Count, SoundToken Keys, SoundToken Values);

    private static bool ProveSoundProgram(SoundRoutine routine, SoundRoutine folders, SoundRoutine channels, SoundCallingConvention convention, out SoundBand[] bands,
        out string? explicitVoiceExtension, out SoundAliasProjection[] aliases, out SoundVoiceProjection voice, out bool loopWaitGuard)
    {
        bands = [];
        explicitVoiceExtension = null;
        aliases = [];
        loopWaitGuard = false;
        voice = new([], default, default, new HashSet<(int, int)>(), []);
        int returnIndex = Array.FindIndex(routine.Code, row => row.Command == "RETURN");
        if (returnIndex < 0 || !SoundControlFlow(routine, returnIndex, "es.SND.LEnd")) return false;
        var code = routine.Code[..(returnIndex + 1)];
        var fileLoads = code.Where(row => row.Command == "SOUND" && row.Operands.Any(operand => operand.Field?.Name == "FILE")).ToArray();
        if (fileLoads is not [var load] || load.Field("FILE", 3) is not [var file] || !Scalar(file, '$') ||
            load.Field("ID", 3) is not [{ } line, ..] || !Scalar(line, '$')) return false;
        var plays = code.Where(row => row.Index >= load.Index && row.Command == "SOUND" && row.Field("PLAY", 1).SequenceEqual([N(1)]) &&
            row.Field("ID", 3).SequenceEqual(load.Field("ID", 3))).ToArray();
        if (plays is not [var play] || code.Any(row => row.Command == "GO") &&
            (!routine.Entries.TryGetValue("es.SND.LEnd", out int exit) || exit <= play.Index)) return false;

        int inputRow = Array.FindIndex(code, row => row.Command == "INT" && row.Value(1).SequenceEqual(convention.PInt(1)));
        int workingRow = Array.FindIndex(code, row => row.Command == "STR" && row.Value(1).SequenceEqual(convention.PStr(2)));
        if (inputRow < 0 || workingRow <= inputRow || workingRow >= code.Length - 1 || code[inputRow].Value(0) is not [var input] ||
            !Scalar(input, '@') || code[workingRow].Value(0) is not [var working] || !Scalar(working, '$') ||
            !IsSoundAssignment(code[inputRow], input, convention.PInt(1)) || !IsSoundAssignment(code[workingRow], working, convention.PStr(2)) ||
            code[workingRow + 1].Command != "STR" || code[workingRow + 1].Value(0) is not [var raw] || !Scalar(raw, '$') ||
            IsSoundAssignment(code[workingRow + 1], raw, [working]) == false || !SingleSoundWrite(code, input, inputRow)) return false;

        int groupRow = Array.FindIndex(code, row => row.Command == "INT" && row.Value(1) is [var first, { Op: 'N', Number: 1 }, { Op: '-' }, { Op: 'N' }, { Op: '/' }] && first == input);
        if (groupRow <= workingRow || groupRow >= code.Length - 1 || code[groupRow].Value(0) is not [var group] || !Scalar(group, '@') ||
            !code[groupRow].Assigns(group) || !code[groupRow + 1].Assigns(line) ||
            !SingleSoundWrite(code, group, groupRow) || !SingleSoundWrite(code, line, groupRow + 1) ||
            code[groupRow + 1].Value(1) is not [var groupNames, var groupSelector, { Op: ')' }] || groupSelector != group ||
            !SoundArray(groupNames, '$') || code[groupRow].Value(1)[3].Number is not (> 0 and <= 1000)) return false;
        int width = code[groupRow].Value(1)[3].Number;

        int fileInit = Array.FindIndex(code, row => row.Command == "STR" && IsSoundAssignment(row, file, [S("")]));
        int loadIndex = load.Index - code[0].Index;
        if (fileInit <= groupRow + 1 || loadIndex <= fileInit || !SoundDominates(code, inputRow, groupRow + 1, fileInit, loadIndex) ||
            !SoundLoadGuards(code, loadIndex, raw) || !SoundLoadGuards(code, play.Index - code[0].Index, raw) ||
            !ProveSoundLoopWaitGuard(code, loadIndex, convention, out loopWaitGuard, out var waitVariables)) return false;
        var ranges = new List<SoundCase>();
        int cursor = fileInit + 1;
        while (cursor + 2 < loadIndex && TrySoundRange(code[cursor].Value(0), input, out var range) &&
            SoundIfEnds(code, cursor, cursor + 2) && code[cursor + 1].Assigns(file))
        {
            if (range.Lower != ranges.Count * width || range.Upper != range.Lower + width) return false;
            ranges.Add(new(range, code[cursor + 1].Value(1)));
            cursor += 3;
        }
        if (ranges.Count == 0 || SoundWrites(code, file).Any(index => index != fileInit &&
                (index < fileInit + 2 || index >= cursor || (index - fileInit) % 3 != 2))) return false;

        var categories = new List<(SoundCase Case, SoundChannel Category)>();
        var groupDefinitions = SoundLiterals(channels, groupNames, 1, allowInitializationTail: true);
        if (groupDefinitions is null) return false;
        foreach (var entry in ranges)
        {
            if (!groupDefinitions.TryGetValue((entry.Range.Lower / width, 0), out string? groupName) ||
                SoundGroupCategory(groupName) is not { } channel) return false;
            categories.Add((entry, channel));
        }
        var voiceValues = categories.Where(entry => entry.Category == SoundChannel.Voice).Select(entry => entry.Case.Value).ToArray();
        if (voiceValues is not [{ Length: 1 }, ..] || voiceValues[0][0] is not { Op: 'H' } voiceFolder ||
            voiceValues.Any(value => !value.SequenceEqual([voiceFolder]))) return false;

        int helper = Array.FindIndex(code, row => row.Calls("es.VoiceFileCheck"));
        if (helper <= groupRow || helper >= fileInit - 1 || helper != Array.FindLastIndex(code, row => row.Calls("es.VoiceFileCheck")) ||
            !code[helper].Field("PSTR2", 3).SequenceEqual([working])) return false;
        bool concat = IsSoundAssignment(code[helper + 1], voiceFolder, [voiceFolder, .. convention.RStr(1), Op('+'), working, Op('+')]);
        bool append = code[helper + 1].Assigns(voiceFolder, 1) && code[helper + 1].Value(1).SequenceEqual([.. convention.RStr(1), working, Op('+')]);
        if (!concat && !append) return false;

        int modeRow = Array.FindIndex(code, row => row.Command == "INT" && row.Value(1).SequenceEqual(convention.PInt(9)));
        var writesWorking = SoundWrites(code, working).ToArray();
        if (writesWorking is [var baseWrite, var extensionWrite] && baseWrite == workingRow && modeRow > workingRow &&
            code[modeRow].Value(0) is [var mode] && SingleSoundWrite(code, mode, modeRow) && extensionWrite > modeRow && extensionWrite < helper &&
            code[extensionWrite].Assigns(working, 1) && code[extensionWrite].Value(1) is [{ Op: 'M', Text: ".ogg" }] &&
            Enumerable.Range(modeRow + 1, extensionWrite - modeRow - 1).Any(index => SoundIfEnds(code, index, extensionWrite + 1) &&
                code[index].Value(0).SequenceEqual([mode, N(1), Op('=')]))) explicitVoiceExtension = ".ogg";
        else if (writesWorking is not [var only] || only != workingRow) return false;

        var flags = new Dictionary<SoundToken, SoundRange>();
        for (int index = workingRow + 2; index < groupRow; index++)
        {
            var row = code[index];
            if (row.Command != "INT" || !TrySoundRange(row.Value(1), input, out var flagRange)) continue;
            if (row.Value(0) is not [var flag] || !SingleSoundWrite(code, flag, index) || !flags.TryAdd(flag, flagRange)) return false;
        }
        var voiceRanges = categories.Where(entry => entry.Category == SoundChannel.Voice).Select(entry => entry.Case.Range).ToHashSet();
        if (!SoundVoiceFolder(code, groupRow + 2, helper, working, voiceFolder, flags, voiceRanges, convention, out var folderTable,
                out var folderCell, out var fastFolder)) return false;
        var pathDefinitions = SoundLiterals(folders, folderTable, 2, allowInitializationTail: false);
        if (pathDefinitions is null || !pathDefinitions.TryGetValue(folderCell, out var normal) || !SoundFolder(normal) ||
            fastFolder != null && (!SoundFolder(fastFolder) || StaticScenarioFiles.Names.Equals(fastFolder, normal))) return false;
        var result = new List<SoundBand>();
        var folderCells = new HashSet<(int, int)> { folderCell };
        foreach (var entry in categories)
        {
            string folder = normal;
            if (entry.Category != SoundChannel.Voice)
            {
                if (entry.Case.Value is not [var table, { Op: 'N', Number: var row }, { Op: ',' }, { Op: 'N', Number: var column }, { Op: ')' }, var id, { Op: '+' }] ||
                    table != folderTable || id != raw || !pathDefinitions.TryGetValue((row, column), out var directory) || !SoundFolder(directory)) return false;
                folderCells.Add((row, column));
                folder = directory;
            }
            result.Add(new(entry.Case.Range.Lower, entry.Case.Range.Upper, entry.Category, folder));
        }
        if (result.Any(band => band.Channel != SoundChannel.Voice && StaticScenarioFiles.Names.Equals(normal, band.Folder))) return false;

        var rawWrites = SoundWrites(code, raw).ToArray();
        if (rawWrites.Length == 0 || rawWrites[0] != workingRow + 1 || rawWrites.Skip(1).Any(index => index <= helper || index >= fileInit)) return false;
        var projections = new List<SoundAliasProjection>();
        bool duplicateMusicGuard = false;
        foreach (int index in rawWrites.Skip(1))
        {
            if (!duplicateMusicGuard && IsSoundAssignment(code[index], raw, [S("")]) &&
                SoundMusicDuplicate(code, index, input, raw, flags, categories))
            {
                duplicateMusicGuard = true;
                continue;
            }
            if (!SoundAliasLookup(code, index, working, raw, flags, categories, convention, out var projection) ||
                projections.Any(previous => previous.Channel == projection.Channel)) return false;
            projections.Add(projection);
        }

        var variables = new[] { input, working, raw, group, line, voiceFolder, file, folderTable, groupNames }
            .Concat(flags.Keys).Concat(waitVariables).ToArray();
        if (code[helper].Operands.Any(operand => operand.Field?.Name == "PINT") &&
            (code[helper].Field("PINT", 1) is not [var slotValue] || !Scalar(slotValue, '@'))) return false;
        var helperNames = code.Take(play.Index - code[0].Index).Where(row => row.Command == "GOSUB" && row.Index != code[helper].Index)
            .Select(row => row.Text("#")).ToArray();
        if (SoundWrites(code, folderTable).Any() || SoundWrites(code, groupNames).Any() || helperNames.Any(name => !SoundKnownAuxiliary(name))) return false;
        bands = result.ToArray();
        aliases = projections.ToArray();
        voice = new(variables, folderTable, groupNames, folderCells, helperNames.Select(name => name!).ToArray());
        return true;
    }

    private static bool SoundKnownAuxiliary(string? name) => name is
        "es._strlen" or "es._strleft" or "es._strright" or "es.SND.STOP" or
        "es._sound.exist" or "es._mes" or "es.BGMMODE.FLAG.SET" or "es.MakeLog2" ||
        name?.StartsWith("es.VOL.", StringComparison.Ordinal) == true && name.EndsWith(".GET", StringComparison.Ordinal);

    private static SoundChannel? SoundGroupCategory(string title) => title switch
    {
        "BGM/" or "EBGM/" or "E2BGM/" or "SBGM/" or "S2BGM/" => SoundChannel.Music,
        "SE/" or "ESE/" or "E2SE/" or "SSE/" or "S2SE/" => SoundChannel.Effect,
        "VO/" or "EVO/" or "E2VO/" or "SVO/" or "S2VO/" => SoundChannel.Voice,
        _ => null,
    };

    private static bool SoundFolder(string folder) => folder.EndsWith('/') && folder.Length <= 1000 &&
        StaticScenarioFiles.Member(folder + "file") == folder + "file";

    private static bool SoundVoiceFolder(SoundInstruction[] code, int start, int helper, SoundToken working, SoundToken path,
        Dictionary<SoundToken, SoundRange> flags, HashSet<SoundRange> voiceRanges, SoundCallingConvention convention, out SoundToken folderTable,
        out (int Row, int Column) cell, out string? fast)
    {
        folderTable = default;
        cell = default;
        fast = null;
        var writes = SoundWrites(code, path).ToArray();
        int declaration;
        if (writes.SequenceEqual([helper - 1, helper + 1])) declaration = helper - 1;
        else if (writes is [var empty, var baseFolder, var appendFolder] && empty >= start && baseFolder == helper - 1 &&
            appendFolder == helper + 1 && IsSoundAssignment(code[empty], path, [S("")]) && !SoundEnclosingIfs(code, empty).Any())
            declaration = baseFolder;
        else if (writes is [var initial, var normal, var alternate, var append] && initial >= start && normal == helper - 4 &&
            alternate == helper - 2 && append == helper + 1 && IsSoundAssignment(code[initial], path, [S("")]) &&
            SoundIfEnds(code, helper - 3, helper - 1) && SoundFastCondition(code, helper - 3, convention) &&
            code[alternate].Assigns(path) && code[alternate].Value(1) is [{ Op: 'M', Text: { } faster }])
        {
            declaration = normal;
            fast = faster;
        }
        else return false;

        if (declaration < start || !code[declaration].Assigns(path) || code[declaration].Value(1) is not
            [var table, { Op: 'N', Number: var row }, { Op: ',' }, { Op: 'N', Number: var column }, { Op: ')' }] ||
            !SoundArray(table, '$')) return false;

        var enclosing = SoundEnclosingIfs(code, declaration).ToArray();
        foreach (int index in enclosing)
        {
            var guard = code[index];
            if (guard.Operands[2].Descriptor.Size <= code[helper + 1].Index || guard.Operands[1].Descriptor.Size != 0 ||
                !guard.Value(0).SequenceEqual([working, S(""), Op('!')]) && !SoundFlagRanges(guard.Value(0), flags, voiceRanges)) return false;
        }
        if (SoundEnclosingIfs(code, helper + 1).Except(enclosing).Any() ||
            SoundEnclosingIfs(code, helper).Except(enclosing).Any()) return false;
        folderTable = table;
        cell = (row, column);
        return true;
    }

    private static bool SoundFastCondition(SoundInstruction[] code, int index, SoundCallingConvention convention)
    {
        if (code[index].Value(0) is not [var config, { Op: 'N' }, { Op: ',' }, { Op: 'N' }, { Op: ')' },
                { Op: 'N', Number: 1 }, { Op: '=' }, var mode, { Op: 'N', Number: 0 }, { Op: '=' }, { Op: '&' },
                var playback, { Op: 'N', Number: 1 }, { Op: '=' }, { Op: '&' }] || !SoundArray(config, '@') ||
            !Scalar(mode, '@') || !Scalar(playback, '@') || mode == playback) return false;
        int parameter = Array.FindIndex(code, row => row.Command == "INT" && IsSoundAssignment(row, mode, convention.PInt(7)));
        return parameter >= 0 && parameter < index && SingleSoundWrite(code, mode, parameter);
    }

    private static IEnumerable<int> SoundEnclosingIfs(SoundInstruction[] code, int position) =>
        Enumerable.Range(0, position).Where(index => code[index] is { Command: "IF", Operands: [_, _, var finish] } &&
            finish.Descriptor.Size > code[position].Index);

    private static bool SoundFlagRanges(SoundToken[] expression, IReadOnlyDictionary<SoundToken, SoundRange> flags, HashSet<SoundRange> expected)
    {
        var found = new HashSet<SoundRange>();
        if (expression.Length == 0 || !flags.TryGetValue(expression[0], out var first)) return false;
        found.Add(first);
        for (int index = 1; index < expression.Length; index += 2)
        {
            if (index + 1 >= expression.Length || expression[index + 1] != Op('|') ||
                !flags.TryGetValue(expression[index], out var range) || !found.Add(range)) return false;
        }
        return expected.SetEquals(found);
    }

    private static bool SoundAuxiliary(string name, SoundRoutine helper, SoundToken[] protectedVariables, SoundCallingConvention convention)
    {
        int end = Array.FindIndex(helper.Code, row => row.Command == "RETURN");
        if (end < 0 || helper.Code.Skip(end + 1).Any(row => row is not { Command: "END", Operands.Length: 0 }) ||
            helper.Code.Take(end).Any(row => row.Operands.Where((_, slot) => IsControlTransferOperand(row.Command, row.Operands.Length, slot))
                .Any(operand => operand.Descriptor.Size >= helper.Code[end].Index))) return false;
        var code = helper.Code[..(end + 1)];
        string effect = name switch
        {
            "es._mes" => "DIALOG",
            "es._sound.exist" => "FILEINFO",
            "es.SND.STOP" => "SOUND",
            _ => "",
        };
        // These helpers can inspect strings, report debug information or mark the BGM collection.
        // An interposed call must have no further dispatch or write to the variables that determine FILE.
        if (code.Any(row => row.Command is not ("INT" or "STR" or "LET" or "IF" or "IFBLEND" or "ELSE" or "IFEND" or "LOOP" or
                "LOOPEND" or "RETURN" or "VARINFO" or "VARACT") && row.Command != effect) ||
            SoundChangesProtected(code, protectedVariables)) return false;
        return code.All(row => (row.Command != "VARACT" || row.Operands.Length == 5 && row.Field("COPY", 1).SequenceEqual([N(1)]) &&
                row.Field("SET", 3).SequenceEqual(convention.PStr(1)) && row.Field("LET", 3) is [var target] && Scalar(target, '$') &&
                !protectedVariables.Any(variable => variable.Number == target.Number)) &&
            (row.Command != "SOUND" || row.Operands.Length == 3 && row.Field("PLAY", 1).SequenceEqual([N(0)]) &&
                row.Field("FADE", 1).Length > 0 && row.Field("ID", 3).Length > 0));
    }

    private static bool SoundMusicDuplicate(SoundInstruction[] code, int index, SoundToken input, SoundToken raw,
        Dictionary<SoundToken, SoundRange> flags, List<(SoundCase Case, SoundChannel Category)> categories)
    {
        if (index < 3 || index + 2 >= code.Length || !SoundIfEnds(code, index - 1, index + 2) ||
            code[index - 1].Value(0) is not [var source, var history, var channel, { Op: ')' }, { Op: '=' }] ||
            source != raw || channel != input || !SoundArray(history, '$')) return false;
        var music = categories.Where(item => item.Category == SoundChannel.Music).Select(item => item.Case.Range).ToHashSet();
        var enclosing = SoundEnclosingIfs(code, index).ToArray();
        return enclosing.Any(guard => code[guard].Value(0).SequenceEqual([raw, S(""), Op('!')])) &&
            enclosing.Any(guard => SoundFlagRanges(code[guard].Value(0), flags, music));
    }

    private static bool SoundAliasLookup(SoundInstruction[] code, int assignment, SoundToken working, SoundToken raw,
        Dictionary<SoundToken, SoundRange> flags, List<(SoundCase Case, SoundChannel Category)> categories, SoundCallingConvention convention,
        out SoundAliasProjection result)
    {
        result = default!;
        if (assignment < 3 || !code[assignment].Assigns(raw) || code[assignment - 2] is not { Command: "LOOP", Operands: [_, var finish] } ||
            code[assignment - 2].Value(0) is not [var count] || !Scalar(count, '@') ||
            code[assignment - 1].Value(0) is not [var input, var keys, var keyIndex, { Op: ')' }, { Op: '=' }] || input != working ||
            code[assignment].Value(1) is not [var values, var valueIndex, { Op: ')' }] || !SoundArray(keys, '$') ||
            !SoundArray(values, '$') || keyIndex != convention.Loop || valueIndex != keyIndex || keys == values) return false;
        int loopEnd = (int)finish.Descriptor.Size - code[0].Index;
        if (loopEnd < assignment + 3 || loopEnd + 1 >= code.Length || code[loopEnd - 2].Command != "LOOPBREAK" ||
            !SoundIfEnds(code, assignment - 1, loopEnd - 1) || !SoundIfEnds(code, assignment - 3, loopEnd + 1) ||
            !SoundEnclosingIfs(code, assignment).SequenceEqual([assignment - 3, assignment - 1])) return false;
        foreach (SoundChannel category in new[] { SoundChannel.Music, SoundChannel.Effect })
        {
            var ranges = categories.Where(entry => entry.Category == category).Select(entry => entry.Case.Range).ToHashSet();
            if (!SoundFlagRanges(code[assignment - 3].Value(0), flags, ranges)) continue;
            result = new(category, count, keys, values);
            return true;
        }
        return false;
    }

    private static Dictionary<string, string>? ProveSoundAliases(SoundChannel channel, SoundAliasProjection[] aliases, SoundRoutine startup,
        Func<string, SoundRoutine?> resolve, SoundCallingConvention convention, SoundToken[] protectedVariables)
    {
        var projection = aliases.SingleOrDefault(alias => alias.Channel == channel);
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        if (projection is null) return result;
        (string define, string add) = channel == SoundChannel.Music ? ("ES.BGM.DEFINE", "es.BGMDEF") : ("ES.SE.DEFINE", "es.SEDEF");
        if (!SoundStartupCalls(startup, "ES.FOLDER.DEFINE", define, "es.SOUND.INIT") || resolve(define) is not { } definitions ||
            resolve(add) is not { } setter || !HasSoundDefault(setter, "S_INT", projection.Count, N(0)) ||
            !HasSoundArrayDefault(setter, projection.Keys) || !HasSoundArrayDefault(setter, projection.Values)) return null;
        var code = setter.Code;
        int end = Array.FindIndex(code, row => row.Command == "RETURN");
        if (end < 1 || !SoundControlFlow(setter, end) || code.Take(end).Any(row => row.Command is not ("LET" or "VARACT" or "VARINFO")) ||
            !code[0].Assigns(projection.Count, 1) || !code[0].Value(1).SequenceEqual([N(1)]) ||
            !SingleSoundWrite(code, projection.Count, 0) || !SoundAppendsTableValue(code, projection.Keys, convention.PStr(1)) ||
            !SoundAppendsTableValue(code, projection.Values, convention.PStr(2)) ||
            SoundChangesProtected(code, protectedVariables.Except([projection.Count, projection.Keys, projection.Values])) ||
            SoundChangesProtected(definitions.Code, protectedVariables)) return null;

        var known = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var row in definitions.Code)
        {
            if (row is { Command: "RETURN", Operands.Length: 0 }) return result;
            if (row.Calls(add) && row.Text("PSTR") is { } key && row.Text("PSTR2") is { } path && SoundFileId(key) && SoundFileId(path) &&
                (convention != LegacySoundConvention || SoundLiteralRegistration(row)))
            {
                if (!known.Add(key) || !result.TryAdd(key, path)) return null;
            }
            else if (row.Command != "LET" || row.Value(0) is not [var global, ..] || !SoundArray(global, '@') ||
                global.Number == projection.Count.Number || row.Value(1) is not [{ Op: 'N' }]) return null;
        }
        return null;
    }

    private static bool SoundLiteralRegistration(SoundInstruction row)
    {
        var slots = new HashSet<int>();
        foreach (var operand in row.Operands)
        {
            if (operand.Field?.Name == "#") continue;
            if (operand.Field is not { } field || SoundParameterSlot(field.Name) is not int number ||
                !slots.Add(number) || operand.Descriptor.Assignment != 0) return false;
            if (field.Name.StartsWith("PSTR", StringComparison.Ordinal))
            {
                if (number > 2 || field.Type != 1 || operand.Descriptor.Type != 3 || operand.Value is not [{ Op: 'M' }]) return false;
            }
            else if (!field.Name.StartsWith("PINT", StringComparison.Ordinal) || number <= 2 || field.Type != 0 || operand.Descriptor.Type != 1 ||
                operand.Value is not ([{ Op: 'N' }] or [{ Op: 'N' }, { Op: 'R' }])) return false;
        }
        return true;
    }

    private static bool SoundAppendsTableValue(SoundInstruction[] code, SoundToken table, SoundToken[] expectedValue)
    {
        var writes = SoundWrites(code, table).ToArray();
        if (writes is not [var resized, var index] || index < 2 || resized != index - 2) return false;
        var resize = code[index - 2];
        var dimensions = code[index - 1];
        var set = code[index];
        var whole = table with { Op = 'v' };
        int operandType = SoundArray(table, '$') ? 3 : 1;
        return resize.Command == "VARACT" && resize.Operands.Length == 2 && resize.Field("SET", operandType).SequenceEqual([whole]) &&
            resize.Field("DIMSIZE", 1, 1).SequenceEqual([N(1)]) && dimensions.Command == "VARINFO" && dimensions.Operands.Length == 3 &&
            dimensions.Field("SET", operandType).SequenceEqual([whole]) && dimensions.Field("DIMSIZE", 1).SequenceEqual([N(1)]) &&
            dimensions.Field("LET", 1) is [var result, { Op: 'N', Number: 0 }, { Op: ')' }] && SoundArray(result, '@') &&
            set.Command == "LET" && set.Operands is [{ Descriptor.Assignment: 0 }, { Descriptor.Assignment: 0 }] &&
            set.Value(0).SequenceEqual([table, result, N(0), Op(')'), N(1), Op('-'), Op(')')]) && set.Value(1).SequenceEqual(expectedValue);
    }

    private static bool HasSoundDefault(SoundRoutine routine, string declaration, SoundToken target, SoundToken value) =>
        routine.AllCode.Take(routine.Code[0].Index).Count(row => row.Command == declaration && IsSoundAssignment(row, target, [value])) == 1;

    private static bool HasSoundArrayDefault(SoundRoutine routine, SoundToken target) =>
        routine.AllCode.Take(routine.Code[0].Index).Count(row => row.Command == "S_STR" &&
            row.Value(0).SequenceEqual([target, N(1), Op(')')]) && row.Value(1).SequenceEqual([S("")]) &&
            row.Operands is [{ Descriptor.Assignment: 0 }, { Descriptor.Assignment: 0 }]) == 1;

    private static bool ProveSoundVoice(SoundRoutine helper, SoundVoiceProjection path, SoundRoutine startup, Func<string, SoundRoutine?> resolve,
        SoundCallingConvention convention,
        out SoundToken[] routeTables)
    {
        routeTables = [];
        int end = Array.FindIndex(helper.Code, row => row.Command == "RETURN");
        if (end < 0 || !SoundControlFlow(helper, end)) return false;
        var code = helper.Code[..(end + 1)];
        if (code[end].Operands.Length == 1 && code[end].Field("RSTR", 3).SequenceEqual([S("")]) && end == 0) return true;
        if (code[end].Field("RSTR", 3) is not [var result] || !Scalar(result, '$') || code[^1].Operands.Length != 2 ||
            SoundWrites(code, result).ToArray() is not [var initial, var match, var other] || initial >= match || match >= other ||
            code[initial].Command != "STR" || !IsSoundAssignment(code[initial], result, [S("")]) ||
            code[match].Value(1) is not [var table, var loop, { Op: ')' }] || loop != convention.Loop || !SoundArray(table, '$') ||
            code[other].Value(1) is not [var fallback] || !Scalar(fallback, '$') || !code[match].Assigns(result) || !code[other].Assigns(result) ||
            !HasSoundDefault(helper, "S_STR", fallback, S("")) || !HasSoundArrayDefault(helper, table) ||
            path.Protected.Any(variable => SoundWrites(code, variable).Any()) || SoundWrites(code, table).Any() || SoundWrites(code, fallback).Any() ||
            code.Any(row => row.Command == "GOSUB" && !row.Calls("es._strleft"))) return false;

        const string definitionsLabel = "ES.VOICE.DEFINE";
        const string keywordsLabel = "es.VO.PATH.STR.SET";
        const string currentFolderLabel = "es.VO.PATH.FOLDER.SET";
        const string defaultFolderLabel = "es.VO.OTHER.PATH.FOLDER.SET";
        const string registerLabel = "es.VO.PATHDEF";
        const string fallbackIdLabel = "es.VO.OTHER.PATHDEF.SET";
        if (!SoundStartupCalls(startup, "ES.FOLDER.DEFINE", definitionsLabel, "es.SOUND.INIT") ||
            resolve(definitionsLabel) is not { } definitions || resolve(currentFolderLabel) is not { } currentSetter ||
            resolve(defaultFolderLabel) is not { } fallbackSetter || resolve(keywordsLabel) is not { } keywords ||
            resolve(fallbackIdLabel) is not { } fallbackId || resolve(registerLabel) is not { } registration ||
            !SoundSetter(fallbackSetter, convention.PStr(1), out var fallbackTarget) || fallbackTarget != fallback ||
            !SoundSetter(currentSetter, convention.PStr(1), out var folder) || !Scalar(folder, '$') ||
            !SoundSetter(fallbackId, convention.PInt(1), out var character) || !Scalar(character, '@') ||
            !HasSoundDefault(currentSetter, "S_STR", folder, S("")) ||
            !SoundAppendsTableValue(registration.Code, table, [folder]) ||
            SoundWrites(registration.Code, folder).Any(index => !IsSoundAssignment(registration.Code[index], folder, [S("")])) ||
            SoundWrites(registration.Code, fallback).Any() || registration.Code.Any(row => row.Command == "GOSUB" && !row.Calls("es._strlen"))) return false;

        // All registered per-prefix middle directories and the fallback are empty. Which character ID the helper
        // returns may still vary. The caller uses that numeric value for volume, separately from its FILE string.
        var protectedVariables = path.Protected.Concat([folder, fallback, table, character]).ToArray();
        if (protectedVariables.Any(variable => SoundWrites(keywords.Code, variable).Any()) ||
            keywords.Code.Any(row => row.Command is not ("LET" or "RETURN"))) return false;
        int registrations = 0;
        foreach (var row in definitions.Code)
        {
            if (row is { Command: "RETURN", Operands.Length: 0 })
            {
                routeTables = [folder, fallback, table, character];
                return registrations > 0;
            }
            if ((row.Calls(currentFolderLabel) || row.Calls(defaultFolderLabel)) && row.Operands.Length == 2 && row.Text("PSTR") == "") continue;
            if ((row.Calls(registerLabel) || row.Calls(fallbackIdLabel)) && row.Operands.Length == 2 && row.Field("PINT", 1) is [{ Op: 'N' }])
            {
                if (row.Calls(registerLabel)) registrations++;
                continue;
            }
            if (!row.Calls(keywordsLabel) || row.Operands.Length != 5 ||
                !new[] { "PSTR", "PSTR2", "PSTR3", "PSTR4" }.All(argument => row.Text(argument) != null)) return false;
        }
        return false;
    }

    private static bool SoundSetter(SoundRoutine setter, SoundToken[] parameter, out SoundToken target)
    {
        target = default;
        if (setter.Code is not [{ Command: "LET" } assign, { Command: "RETURN", Operands.Length: 0 }, ..] ||
            assign.Value(0) is not [var value] || !IsSoundAssignment(assign, value, parameter)) return false;
        target = value;
        return true;
    }

    private static bool TrySoundRange(SoundToken[] condition, SoundToken input, out SoundRange range)
    {
        range = default;
        if (condition is not [var left, { Op: 'N', Number: var lower }, { Op: '>' }, var right,
                { Op: 'N', Number: var upper }, { Op: 'S' }, { Op: '&' }] || left != input || right != input ||
            lower < 0 || upper <= lower) return false;
        range = new(lower, upper);
        return true;
    }

    private static bool IsSoundAssignment(SoundInstruction row, SoundToken target, SoundToken[] value) =>
        row.Assigns(target) && row.Value(1).SequenceEqual(value);

    private static IEnumerable<int> SoundWrites(SoundInstruction[] code, SoundToken variable)
    {
        for (int index = 0; index < code.Length; index++)
        {
            var row = code[index];
            for (int slot = 0; slot < row.Operands.Length; slot++)
            {
                var operand = row.Operands[slot];
                if (!SoundWritesOperand(row.Command, slot, operand.Field?.Name) || !ReferencesSoundVariable(operand.Value, variable)) continue;
                yield return index;
                break;
            }
        }
    }

    private static bool ReferencesSoundVariable(SoundToken[] expression, SoundToken variable) =>
        expression is [{ Op: 'H' or 'V' or 'v', Number: var id }, ..] && id == variable.Number;

    private static bool SingleSoundWrite(SoundInstruction[] code, SoundToken variable, int position) =>
        SoundWrites(code, variable).SequenceEqual([position]);

    private static bool SoundChangesProtected(SoundInstruction[] code, IEnumerable<SoundToken> variables, SoundToken? allowed = null) =>
        variables.Any(variable => variable != allowed && SoundWrites(code, variable).Any());

    private static Dictionary<(int Row, int Column), string>? SoundLiterals(SoundRoutine routine, SoundToken variable,
        int rank, bool allowInitializationTail)
    {
        var result = new Dictionary<(int Row, int Column), string>();
        bool pastDefinitions = false;
        foreach (var row in routine.Code)
        {
            if (row.Command == "RETURN" && row.Operands.Length == 0) return result.Count > 0 ? result : null;
            if (row.Command == "LET" && row.Operands is [var target, var value] && ReferencesSoundVariable(target.Value, variable))
            {
                if (pastDefinitions || target.Descriptor.Assignment != 0 || value.Descriptor.Assignment != 0 ||
                    value.Value is not [{ Op: 'M', Text: { } literal }]) return null;
                (int Row, int Column)? key = target.Value switch
                {
                    [var table, { Op: 'N', Number: var index }, { Op: ')' }] when rank == 1 && table == variable => (index, 0),
                    [var table, { Op: 'N', Number: var first }, { Op: ',' }, { Op: 'N', Number: var second }, { Op: ')' }]
                        when rank == 2 && table == variable => (first, second),
                    _ => null,
                };
                if (key is not { } cell || !result.TryAdd(cell, literal)) return null;
            }
            else if (!allowInitializationTail || row.Command is "GO" or "END" || row.Command == "RETURN") return null;
            else pastDefinitions = true;
        }
        return null;
    }

    private static bool SoundIfEnds(SoundInstruction[] code, int start, int end) => start < end && end < code.Length &&
        code[start] is { Command: "IF", Operands: [var test, var next, var finish] } && test.Descriptor.Type == 1 &&
        next.Descriptor is { Type: 0, Assignment: 0, Size: 0 } && finish.Descriptor is { Type: 0, Assignment: 0 } &&
        finish.Descriptor.Size == code[end].Index && code[end] is { Command: "IFEND", Operands.Length: 0 };

    private static bool SoundDominates(SoundInstruction[] code, int input, int group, int file, int load)
    {
        return !code.Take(file).Any(row => row.Operands.Where((_, slot) => IsControlTransferOperand(row.Command, row.Operands.Length, slot))
            .Any(operand => new[] { input, group, file }.Any(checkpoint => row.Index < code[checkpoint].Index &&
                operand.Descriptor.Size >= code[checkpoint].Index && operand.Descriptor.Size < code[load].Index)));
    }

    private static bool SoundLoadGuards(SoundInstruction[] code, int position, SoundToken raw) =>
        SoundEnclosingIfs(code, position).All(index => code[index].Operands[1].Descriptor.Size == 0 &&
            code[index].Value(0).SequenceEqual([raw, S(""), Op('!')])) &&
        !code.Take(position).Any(row => row is { Command: "LOOP", Operands: [_, var finish] } && finish.Descriptor.Size > code[position].Index);

    private static bool ProveSoundLoopWaitGuard(SoundInstruction[] code, int load, SoundCallingConvention convention,
        out bool guarded, out SoundToken[] variables)
    {
        guarded = false;
        variables = [];
        var ends = Enumerable.Range(0, load).Where(index => code[index].Command == "END").ToArray();
        if (ends.Length == 0) return true;
        if (ends is not [var end] || end < 2 || !SoundIfEnds(code, end - 2, end + 1) || !code[end - 1].Calls("es._mes") ||
            code[end - 2].Value(0) is not [var loop, { Op: 'N', Number: 0 }, { Op: '=' }, var wait,
                { Op: 'N', Number: 1 }, { Op: '=' }, { Op: '&' }] || !Scalar(loop, '@') || !Scalar(wait, '@') || loop == wait ||
            !TryOverrideSoundParameter(code, loop, 5, end - 2, convention, out int loopSet, out var loopInput) ||
            !TryOverrideSoundParameter(code, wait, 6, end - 2, convention, out int waitSet, out var waitInput)) return false;
        if (SoundWrites(code, wait).Any(index => index > waitSet && index < end) ||
            SoundWrites(code, loop).Where(index => index > loopSet && index < end).Any(index =>
                !SoundEnclosingIfs(code, index).Any(candidate => candidate > loopSet && code[candidate].Operands[1].Descriptor.Size == 0 &&
                    code[candidate].Value(0).SequenceEqual([loop, N(0), Op('<')])))) return false;
        guarded = true;
        variables = [loop, wait, loopInput, waitInput];
        return true;
    }

    private static bool TryOverrideSoundParameter(SoundInstruction[] code, SoundToken destination, int number, int guard,
        SoundCallingConvention convention, out int assignment, out SoundToken input)
    {
        assignment = -1;
        input = default;
        int found = Array.FindIndex(code, row => row.Command == "INT" && row.Value(1).SequenceEqual(convention.PInt(number)));
        if (found < 0 || found >= guard || code[found].Value(0) is not [var parameter] || !Scalar(parameter, '@') ||
            !SingleSoundWrite(code, parameter, found)) return false;
        int set = Array.FindIndex(code, found + 1, row => IsSoundAssignment(row, destination, [parameter]));
        if (set <= found || set >= guard || !SoundIfEnds(code, set - 1, set + 1) ||
            !code[set - 1].Value(0).SequenceEqual([parameter, N(1), Op('R'), Op('!')]) ||
            SoundEnclosingIfs(code, found).Any() || SoundEnclosingIfs(code, set).Any(index => index != set - 1)) return false;
        assignment = set;
        input = parameter;
        return true;
    }

    private static bool SoundWritesProtectedVariable(VerifiedScript script, string command, Parameter[] fields, int start, int count,
        SoundContract contract)
    {
        if (SoundTransferTarget(script, command, fields, start, count) is { } target &&
            (SoundRegistrationCalls.Contains(target) || contract.OverwritingCalls.Contains(target))) return true;
        foreach (var write in ReadSoundVariableWrites(script, command, fields, start, count))
            if (contract.ProtectedVariables.Contains(write.Number) && !IsOutsideSoundFolders(write, contract.FolderTable, contract.FolderCells)) return true;
        return false;
    }

    private static bool SoundWritesOperand(string command, int slot, string? field) =>
        field == "LET" || field == "SET" && command is "VARACT" or "LOAD" ||
        slot == 0 && command is "INT" or "FLT" or "STR" or "LET" or "S_INT" or "S_FLT" or "S_STR" or
            "F_INT" or "F_FLT" or "F_STR" or "G_INT" or "G_FLT" or "G_STR" or "G_INT2" or "G_FLT2" or "G_STR2" or
            "G_INT3" or "G_FLT3" or "G_STR3";

    private readonly record struct SoundVariableWrite(int Number, (int Row, int? Column)? Cell);

    private static IEnumerable<SoundVariableWrite> ReadSoundVariableWrites(VerifiedScript script, string command, Parameter[] fields, int start, int count)
    {
        if (command is "WORD" or "RETURNCODE") yield break;
        for (int slot = 0; slot < count; slot++)
        {
            if (IsControlTransferOperand(command, count, slot)) continue;
            var operand = ReadOperand(script.Bytes, start + slot * OperandSize);
            string? field = operand.Id < fields.Length ? fields[operand.Id].Name : null;
            if (!SoundWritesOperand(command, slot, field)) continue;
            var value = script.Value(operand);
            if (value.Length >= 6 && value[0] is 0x48 or 0x56 or 0x76 && value[1] == 3 && value[2] == 0)
                yield return new((value[3] << 16) | BinaryPrimitives.ReadUInt16LittleEndian(value[4..]),
                    value[0] == 'V' ? LiteralSoundCell(value[6..]) : null);
        }
    }

    private static (int Row, int? Column)? LiteralSoundCell(ReadOnlySpan<byte> expression)
    {
        if (TakeSoundInteger(ref expression) is not int row || expression is not [(byte)',', 0, 0, ..]) return null;
        expression = expression[3..];
        return (row, TakeSoundInteger(ref expression) is int column && expression is [(byte)')', 1, 0, 0] ? column : null);
    }

    private static int? TakeSoundInteger(ref ReadOnlySpan<byte> expression)
    {
        if (expression.Length < 3) return null;
        int length = 3 + BinaryPrimitives.ReadUInt16LittleEndian(expression[1..]);
        if (length > expression.Length || SoundInteger(expression[..length]) is not int value) return null;
        expression = expression[length..];
        return value;
    }

    private static bool IsOutsideSoundFolders(SoundVariableWrite write, int table, IReadOnlySet<(int Row, int Column)> folders)
    {
        if (write.Number != table || write.Cell is not { } cell) return false;
        if (cell.Column is int column) return !folders.Contains((cell.Row, column));
        foreach (var folder in folders)
            if (folder.Row == cell.Row) return false;
        return true;
    }

    private static bool SoundControlFlow(SoundRoutine routine, int end, string? exitLabel = null)
    {
        var code = routine.Code;
        var frames = new Stack<(string Kind, int End, int Else)>();
        for (int index = 0; index <= end; index++)
        {
            var row = code[index];
            switch (row.Command)
            {
                case "IF" when row.Operands is [var condition, var alternate, var finish] &&
                    condition.Descriptor.Type == 1 && finish.Descriptor.Type == 0 && alternate.Descriptor.Type == 0 &&
                    finish.Descriptor.Assignment == 0 && alternate.Descriptor.Assignment == 0:
                    if (finish.Descriptor.Size <= row.Index || finish.Descriptor.Size > code[end].Index ||
                        alternate.Descriptor.Size != 0 && (alternate.Descriptor.Size <= row.Index || alternate.Descriptor.Size >= finish.Descriptor.Size)) return false;
                    frames.Push(("IFEND", (int)finish.Descriptor.Size, (int)alternate.Descriptor.Size));
                    break;
                case "LOOP" when row.Operands is [_, var finish] && finish.Descriptor is { Type: 0, Assignment: 0 }:
                    if (finish.Descriptor.Size <= row.Index || finish.Descriptor.Size > code[end].Index) return false;
                    frames.Push(("LOOPEND", (int)finish.Descriptor.Size, 0));
                    break;
                case "IFEND" or "LOOPEND":
                    if (!frames.TryPop(out var frame) || frame.Kind != row.Command || frame.End != row.Index || row.Operands.Length != 0) return false;
                    break;
                case "IFBLEND":
                    if (index >= end || row.Operands.Length != 0 || !frames.TryPeek(out var blend) || blend.Else != code[index + 1].Index) return false;
                    break;
                case "ELSE":
                    if (!frames.TryPeek(out var branch) || branch.Else != row.Index || row.Operands.Length != 0) return false;
                    break;
                case "LOOPBREAK":
                    if (!frames.Any(frame => frame.Kind == "LOOPEND") || row.Operands.Length != 0) return false;
                    break;
                case "GO":
                    if (exitLabel is null || !frames.Any(frame => frame.Kind == "IFEND") || row.Operands.Length != 1 ||
                        !string.Equals(row.Text("#"), exitLabel, StringComparison.OrdinalIgnoreCase) ||
                        !routine.Entries.TryGetValue(exitLabel, out int target) || target <= row.Index || target > code[end].Index) return false;
                    break;
                case "END" when frames.Any(frame => frame.Kind == "IFEND") && row.Operands.Length == 0:
                case "RETURN" when index == end:
                case "INT" or "STR" or "LET" or "SOUND" or "SOUNDEND" or "SOUNDINFO" or "GOSUB" or "WAIT" or "VARINFO" or "VARACT":
                    break;
                default:
                    return false;
            }
        }
        return frames.Count == 0;
    }
}
