namespace BlueBox.Core;

internal static partial class YurisScenario
{
    private sealed class SoundVoiceDirectories
    {
        private readonly Dictionary<string, (int Registration, string Directory)> prefixes;
        private readonly int[] lengths;
        private readonly string fallback;

        internal SoundVoiceDirectories(IReadOnlyList<(string Prefix, string Directory)> registered, string fallback)
        {
            prefixes = new(registered.Count, StringComparer.Ordinal);
            for (int index = 0; index < registered.Count; index++)
                prefixes.Add(registered[index].Prefix, (index, registered[index].Directory));
            lengths = registered.Select(entry => entry.Prefix.Length).Distinct().Order().ToArray();
            this.fallback = fallback;
        }

        internal string Select(string id)
        {
            var lookup = prefixes.GetAlternateLookup<ReadOnlySpan<char>>();
            int earliest = int.MaxValue;
            string directory = fallback;
            foreach (int length in lengths)
            {
                if (length > id.Length) break;
                if (lookup.TryGetValue(id.AsSpan(0, length), out var match) && match.Registration < earliest)
                {
                    if (match.Registration == 0) return match.Directory;
                    earliest = match.Registration;
                    directory = match.Directory;
                }
            }
            return directory;
        }
    }

    private sealed record LegacyVoiceTables(SoundToken Count, SoundToken Characters, SoundToken Prefixes, SoundToken Lengths,
        SoundToken Directories, SoundToken FallbackId, SoundToken FallbackDirectory)
    {
        internal SoundToken[] Variables => [Count, Characters, Prefixes, Lengths, Directories, FallbackId, FallbackDirectory];
    }

    private static bool ProveLegacySoundVoice(SoundRoutine check, SoundToken[] protectedVariables, SoundRoutine startup,
        Func<string, SoundRoutine?> resolve, SoundCallingConvention convention, out SoundVoiceDirectories? directories,
        out SoundToken[] routeTables)
    {
        const string definitionsName = "ES.VOICE.DEFINE";
        const string keywordsName = "es.VO.PATH.STR.SET";
        const string currentFolderName = "es.VO.PATH.FOLDER.SET";
        const string fallbackFolderName = "es.VO.OTHER.PATH.FOLDER.SET";
        const string registerName = "es.VO.PATHDEF";
        const string fallbackIdName = "es.VO.OTHER.PATHDEF.SET";
        directories = null;
        routeTables = [];
        if (check.Code is [{ Command: "RETURN", Operands.Length: 1 } empty, ..] &&
            empty.Field("RSTR", 3).SequenceEqual([S("")])) return true;
        if (!LegacyVoiceLookup(check, convention, out var tables) || SoundChangesProtected(check.Code, protectedVariables) ||
            !SoundStartupCalls(startup, "ES.FOLDER.DEFINE", definitionsName, "es.SOUND.INIT") ||
            resolve(definitionsName) is not { } definitions || resolve(keywordsName) is not { } keywords ||
            resolve(currentFolderName) is not { } currentFolder || resolve(fallbackFolderName) is not { } fallbackFolder ||
            resolve(registerName) is not { } register || resolve(fallbackIdName) is not { } fallbackId ||
            resolve("es._strlen") is not { } length || resolve("es._strleft") is not { } left ||
            !SoundSetter(currentFolder, convention.PStr(1), out var folder) || !Scalar(folder, '$') ||
            !SoundSetter(fallbackFolder, convention.PStr(1), out var fallback) || fallback != tables.FallbackDirectory ||
            !SoundSetter(fallbackId, convention.PInt(1), out var character) || character != tables.FallbackId ||
            !HasSoundDefault(register, "S_INT", tables.Count, N(0)) || !HasSoundDefault(currentFolder, "S_STR", folder, S("")) ||
            !HasSoundDefault(fallbackFolder, "S_STR", fallback, S("")) ||
            !HasLegacySoundArrayDefault(register, tables.Characters, 1, N(0)) || !HasLegacySoundArrayDefault(register, tables.Lengths, 1, N(0)) ||
            !HasSoundArrayDefault(register, tables.Prefixes) || !HasSoundArrayDefault(register, tables.Directories) ||
            !LegacyVoiceRegistration(register, convention, tables, folder, out var keywordArray) ||
            !LegacyVoiceKeywords(keywords, convention, keywordArray) ||
            !LegacySoundStringLength(length, convention) || !LegacySoundStringLeft(left, convention)) return false;

        var variables = tables.Variables.Concat([folder, keywordArray]).ToArray();
        if (variables.Select(value => value.Number).Distinct().Count() != variables.Length ||
            variables.Any(value => protectedVariables.Any(other => value.Number == other.Number)) ||
            SoundChangesProtected(register.Code, protectedVariables.Concat([fallback, character])) ||
            SoundChangesProtected(definitions.Code, protectedVariables.Concat(variables)) ||
            SoundChangesProtected(length.Code, protectedVariables.Concat(variables)) ||
            SoundChangesProtected(left.Code, protectedVariables.Concat(variables))) return false;

        var registered = new List<(string Prefix, string Directory)>();
        var registeredPrefixes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        string[] pending = ["", "", "", ""];
        string middle = "", otherwise = "";
        foreach (var row in definitions.Code)
        {
            if (row is { Command: "RETURN", Operands.Length: 0 })
            {
                directories = new(registered, otherwise);
                routeTables = variables;
                return true;
            }
            if (row.Calls(keywordsName) && row.Operands.Length == 5 && row.Text("PSTR") is { } first &&
                row.Text("PSTR2") is { } second && row.Text("PSTR3") is { } third && row.Text("PSTR4") is { } fourth)
            {
                pending = [first, second, third, fourth];
                continue;
            }
            if ((row.Calls(currentFolderName) || row.Calls(fallbackFolderName)) && row.Operands.Length == 2 &&
                row.Text("PSTR") is { } directory && (directory.Length == 0 || SoundFolder(directory)))
            {
                if (row.Calls(currentFolderName)) middle = directory;
                else otherwise = directory;
                continue;
            }
            if (row.Calls(fallbackIdName) && row.Operands.Length == 2 && row.Field("PINT", 1) is [{ Op: 'N', Number: >= 0 }]) continue;
            if (!row.Calls(registerName) || row.Operands.Length != 2 || row.Field("PINT", 1) is not [{ Op: 'N', Number: > 0 }]) return false;
            foreach (string prefix in pending)
            {
                if (prefix.Length == 0) continue;
                if (!SoundFileId(prefix) || !registeredPrefixes.Add(prefix)) return false;
                registered.Add((prefix, middle));
            }
            Array.Fill(pending, "");
            middle = "";
        }
        return false;
    }

    // The lookup compares the left part of the literal to each registered prefix, takes the first match,
    // then uses the fallback only when the sentinel character value remains unchanged.
    private static bool LegacyVoiceLookup(SoundRoutine routine, SoundCallingConvention convention, out LegacyVoiceTables tables)
    {
        tables = default!;
        var code = routine.Code;
        if (code.Length < 23 || !SoundControlFlow(routine, 22) ||
            !LegacySoundScalar(code[0], "INT", '@', [N(1), Op('R')], out var character) ||
            !LegacySoundScalar(code[1], "INT", '@', [N(0)], out var matched) ||
            !LegacySoundScalar(code[2], "STR", '$', [S("")], out var prefix) ||
            !LegacySoundScalar(code[3], "STR", '$', [S("")], out var directory) ||
            !LegacySoundScalar(code[4], "INT", '@', [N(0)], out var candidate) ||
            code[5].Value(0) is not [var count] || !Scalar(count, '@') || !SoundLoopEnds(code, 5, 17) ||
            !LegacyLoopTable(code[6].Value(1), convention, '@', out var characters) || !code[6].Assigns(candidate) ||
            !code[7].Calls("es._strleft") || code[7].Operands.Length != 3 || !code[7].Field("PSTR", 3).SequenceEqual(convention.PStr(2)) ||
            !LegacyLoopTable(code[7].Field("PINT2", 1), convention, '@', out var lengths) ||
            !IsSoundAssignment(code[8], prefix, convention.RStr(1)) || !SoundIfEnds(code, 9, 11) ||
            code[9].Value(0) is not [var left, var prefixes, var prefixIndex, { Op: ')' }, { Op: '=' }] ||
            left != prefix || prefixIndex != convention.Loop || !SoundArray(prefixes, '$') ||
            !IsSoundAssignment(code[10], matched, [candidate]) || !SoundIfEnds(code, 12, 16) ||
            !code[12].Value(0).SequenceEqual([matched]) || !IsSoundAssignment(code[13], character, [matched]) ||
            !LegacyLoopTable(code[14].Value(1), convention, '$', out var directories) || !code[14].Assigns(directory) ||
            code[15] is not { Command: "LOOPBREAK", Operands.Length: 0 } || !SoundIfEnds(code, 18, 21) ||
            !code[18].Value(0).SequenceEqual([character, N(1), Op('R'), Op('=')]) ||
            code[19].Value(1) is not [var fallbackId] || !Scalar(fallbackId, '@') || !code[19].Assigns(character) ||
            code[20].Value(1) is not [var fallbackDir] || !Scalar(fallbackDir, '$') || !code[20].Assigns(directory) ||
            code[22] is not { Command: "RETURN", Operands.Length: 2 } ||
            !code[22].Field("RSTR", 3).SequenceEqual([directory]) || !code[22].Field("RINT2", 1).SequenceEqual([character])) return false;
        tables = new(count, characters, prefixes, lengths, directories, fallbackId, fallbackDir);
        var locals = new[] { character, matched, prefix, directory, candidate };
        return locals.Select(value => value.Number).Distinct().Count() == locals.Length && !SoundChangesProtected(code, tables.Variables);
    }

    private static bool LegacyVoiceRegistration(SoundRoutine routine, SoundCallingConvention convention, LegacyVoiceTables tables,
        SoundToken folder, out SoundToken keywords)
    {
        keywords = default;
        var code = routine.Code;
        if (code.Length < 24 || !SoundControlFlow(routine, 23) || !SoundLoopEnds(code, 0, 17) || !code[0].Value(0).SequenceEqual([N(4)]) ||
            !SoundIfEnds(code, 1, 16) || code[1].Value(0) is not [var array, var counter, { Op: 'N', Number: 1 },
                { Op: '-' }, { Op: ')' }, { Op: 'M', Text: "" }, { Op: '!' }] || !SoundArray(array, '$') || counter != convention.Loop ||
            !HasLegacySoundArrayDefault(routine, array, 4, S("")) || !code[2].Assigns(tables.Count, 1) ||
            !code[2].Value(1).SequenceEqual([N(1)]) || !SingleSoundWrite(code, tables.Count, 2)) return false;

        SoundToken[] prefix = [array, convention.Loop, N(1), Op('-'), Op(')')];
        SoundToken[] lengthReturn = SoundIndex(38, '@', 1);
        if (!SoundAppendsTableValue(code, tables.Characters, convention.PInt(1)) || !code[5].Value(1).SequenceEqual(convention.PInt(1)) ||
            !SoundAppendsTableValue(code, tables.Directories, [folder]) || !code[8].Value(1).SequenceEqual([folder]) ||
            !SoundAppendsTableValue(code, tables.Prefixes, prefix) || !code[11].Value(1).SequenceEqual(prefix) ||
            !code[12].Calls("es._strlen") || code[12].Operands.Length != 2 || !code[12].Field("PSTR", 3).SequenceEqual(prefix) ||
            !SoundAppendsTableValue(code, tables.Lengths, lengthReturn) || !code[15].Value(1).SequenceEqual(lengthReturn) ||
            !IsSoundAssignment(code[18], folder, [S("")]) || !SingleSoundWrite(code, folder, 18) ||
            !SoundWrites(code, array).SequenceEqual([19, 20, 21, 22]) ||
            !Enumerable.Range(0, 4).All(index => LegacySoundCell(code[19 + index], array, index, [S("")])) ||
            code[23] is not { Command: "RETURN", Operands.Length: 0 }) return false;
        keywords = array;
        return true;
    }

    private static bool LegacyVoiceKeywords(SoundRoutine routine, SoundCallingConvention convention, SoundToken keywords) =>
        routine.Code.Length >= 5 && Enumerable.Range(0, 4).All(index => LegacySoundCell(routine.Code[index], keywords, index, convention.PStr(index + 1))) &&
        routine.Code[4] is { Command: "RETURN", Operands.Length: 0 };

    private static bool LegacySoundCell(SoundInstruction row, SoundToken table, int index, SoundToken[] value) =>
        row.Command == "LET" && row.Operands is [{ Descriptor.Assignment: 0 }, { Descriptor.Assignment: 0 }] &&
        row.Value(0).SequenceEqual([table, N(index), Op(')')]) && row.Value(1).SequenceEqual(value);

    private static bool HasLegacySoundArrayDefault(SoundRoutine routine, SoundToken variable, int size, SoundToken value) =>
        routine.AllCode.Take(routine.Code[0].Index).Count(row => row.Command == (value.Op == 'M' ? "S_STR" : "S_INT") &&
            row.Operands is [{ Descriptor.Assignment: 0 }, { Descriptor.Assignment: 0 }] &&
            row.Value(0).SequenceEqual([variable, N(size), Op(')')]) && row.Value(1).SequenceEqual([value])) == 1;

    private static bool LegacySoundStringLength(SoundRoutine routine, SoundCallingConvention convention)
    {
        var code = routine.Code;
        return code.Length >= 3 && LegacySoundScalar(code[0], "INT", '@', [N(0)], out var length) &&
            LegacySoundLengthRead(code[1], convention, length) && code[2] is { Command: "RETURN", Operands.Length: 1 } &&
            code[2].Field("RINT", 1).SequenceEqual([length]);
    }

    private static bool LegacySoundStringLeft(SoundRoutine routine, SoundCallingConvention convention)
    {
        var code = routine.Code;
        return code.Length >= 13 && SoundControlFlow(routine, 12) && LegacySoundScalar(code[0], "STR", '$', [S("")], out var result) &&
            LegacySoundScalar(code[1], "INT", '@', convention.PInt(2), out var count) && SoundIfEnds(code, 2, 11) &&
            code[2].Value(0).SequenceEqual([count, N(0), Op('>')]) && LegacySoundScalar(code[3], "INT", '@', [N(0)], out var length) &&
            count != length && LegacySoundLengthRead(code[4], convention, length) && SoundIfEnds(code, 5, 10) &&
            code[5].Value(0).SequenceEqual([length, N(0), Op('>')]) && SoundIfEnds(code, 6, 8) &&
            code[6].Value(0).SequenceEqual([count, length, Op('>')]) && IsSoundAssignment(code[7], count, [length]) &&
            code[9] is { Command: "VARACT", Operands.Length: 5 } && code[9].Field("COPY", 1).SequenceEqual([N(1)]) &&
            code[9].Field("SET", 3).SequenceEqual(convention.PStr(1)) && code[9].Field("LET", 3).SequenceEqual([result]) &&
            code[9].Field("POS", 1).SequenceEqual([N(1)]) && code[9].Field("LENGTH", 1).SequenceEqual([count]) &&
            code[12] is { Command: "RETURN", Operands.Length: 1 } && code[12].Field("RSTR", 3).SequenceEqual([result]);
    }

    private static bool LegacySoundLengthRead(SoundInstruction row, SoundCallingConvention convention, SoundToken length) =>
        row is { Command: "VARINFO", Operands.Length: 3 } && row.Field("LENGTH", 1).SequenceEqual([N(1)]) &&
        row.Field("SET", 3).SequenceEqual(convention.PStr(1)) && row.Field("LET", 1).SequenceEqual([length]);

    private static bool LegacySoundScalar(SoundInstruction row, string command, char type, SoundToken[] value, out SoundToken result)
    {
        result = default;
        if (row.Command != command || row.Value(0) is not [var target] || !Scalar(target, type) ||
            !IsSoundAssignment(row, target, value)) return false;
        result = target;
        return true;
    }

    private static bool LegacyLoopTable(SoundToken[] value, SoundCallingConvention convention, char type, out SoundToken result)
    {
        result = default;
        if (value is not [var table, var index, { Op: ')' }] || !SoundArray(table, type) || index != convention.Loop) return false;
        result = table;
        return true;
    }

    private static bool SoundLoopEnds(SoundInstruction[] code, int start, int end) =>
        code[start] is { Command: "LOOP", Operands: [var repetitions, var finish] } && repetitions.Descriptor.Type == 1 &&
        finish.Descriptor is { Type: 0, Assignment: 0 } && finish.Descriptor.Size == code[end].Index &&
        code[end] is { Command: "LOOPEND", Operands.Length: 0 };
}
