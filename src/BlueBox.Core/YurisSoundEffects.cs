namespace BlueBox.Core;

internal static partial class YurisScenario
{
    [Flags]
    private enum SoundStateWrite { None = 0, Folders = 1, Groups = 2, Music = 4, Effect = 8, Voice = 16 }

    private sealed class SoundEffectBlock
    {
        internal SoundStateWrite Writes { get; set; }
        internal HashSet<string> Calls { get; } = new(StringComparer.OrdinalIgnoreCase);
        internal HashSet<SoundEffectBlock> Callers { get; } = [];
    }

    private static Dictionary<string, SoundStateWrite> ReadSoundCallEffects(CommandList schema, ScriptList scripts, LabelList labels,
        Func<int, (StaticScenarioSource Source, VerifiedScript Script)?> scriptByIndex, SoundVoiceProjection path,
        SoundAliasProjection[] aliases, SoundToken[] voiceTables, CancellationToken token)
    {
        var variables = new Dictionary<int, SoundStateWrite>();
        AddVariable(path.Folders, SoundStateWrite.Folders);
        AddVariable(path.Groups, SoundStateWrite.Groups);
        foreach (var alias in aliases)
        {
            var kind = alias.Channel == SoundChannel.Music ? SoundStateWrite.Music : SoundStateWrite.Effect;
            AddVariable(alias.Count, kind);
            AddVariable(alias.Values, kind);
            AddVariable(alias.Keys, kind);
        }
        foreach (var variable in voiceTables) AddVariable(variable, SoundStateWrite.Voice);

        var targets = new Dictionary<string, List<SoundEffectBlock>>(StringComparer.OrdinalIgnoreCase);
        var blocks = new List<SoundEffectBlock>();
        foreach (var group in labels.Scripts)
        {
            token.ThrowIfCancellationRequested();
            if (!scripts.Paths.TryGetValue(group.Key, out var definition) || scriptByIndex(group.Key) is not { } resolved ||
                resolved.Source.Overlay != null || resolved.Script.Layout.Version != schema.Version) continue;
            var entries = group.ToArray();
            if (entries.Length != definition.LabelCount || entries.Any(entry => entry.Instruction >= resolved.Script.Layout.Count)) continue;
            var starts = entries.Select(entry => entry.Instruction).Distinct().Order().ToArray();
            var body = starts.Select(_ => new SoundEffectBlock()).ToArray();
            blocks.AddRange(body);
            foreach (var entry in entries)
            {
                if (!targets.TryGetValue(entry.Name!, out var destinations)) targets.Add(entry.Name!, destinations = []);
                destinations.Add(body[Array.BinarySearch(starts, entry.Instruction)]);
            }
            ReadSoundEffects(resolved.Script, schema, starts, body, variables, path, token);
        }

        foreach (var block in blocks)
        {
            token.ThrowIfCancellationRequested();
            foreach (string call in block.Calls)
                if (targets.TryGetValue(call, out var destinations))
                    foreach (var destination in destinations) destination.Callers.Add(block);
        }

        // Propagate effects backwards through the verified graph, including mutually recursive routines.
        var affected = new Queue<SoundEffectBlock>(blocks.Where(block => block.Writes != SoundStateWrite.None));
        while (affected.TryDequeue(out var block))
        {
            token.ThrowIfCancellationRequested();
            foreach (var caller in block.Callers)
            {
                var updated = caller.Writes | block.Writes;
                if (updated == caller.Writes) continue;
                caller.Writes = updated;
                affected.Enqueue(caller);
            }
        }
        var result = new Dictionary<string, SoundStateWrite>(StringComparer.OrdinalIgnoreCase);
        foreach (var (label, destinations) in targets)
        {
            SoundStateWrite writes = SoundStateWrite.None;
            foreach (var destination in destinations) writes |= destination.Writes;
            if (writes != SoundStateWrite.None) result.Add(label, writes);
        }
        return result;

        void AddVariable(SoundToken variable, SoundStateWrite kind) => variables[variable.Number] = variables.GetValueOrDefault(variable.Number) | kind;
    }

    private static void ReadSoundEffects(VerifiedScript script, CommandList schema, int[] starts, SoundEffectBlock[] body,
        IReadOnlyDictionary<int, SoundStateWrite> variables, SoundVoiceProjection path, CancellationToken token)
    {
        int position = script.Layout.Arguments;
        int segment = -1;
        int enclosingEnd = -1;
        var loopStarts = new Dictionary<int, int>();
        bool reachable = false;
        for (int index = 0; index < script.Layout.Count; index++)
        {
            token.ThrowIfCancellationRequested();
            if (segment + 1 < starts.Length && starts[segment + 1] == index)
            {
                if (reachable) body[segment + 1].Callers.Add(body[segment]);
                segment++;
                reachable = true;
            }
            int point = HeaderSize + index * InstructionSize;
            byte opcode = script.Bytes[point];
            int count = script.Bytes[point + 1];
            string command = schema.Commands[opcode];
            var fields = schema.Operands[opcode];
            if (reachable)
            {
                var block = body[segment];
                foreach (var write in ReadSoundVariableWrites(script, command, fields, position, count))
                {
                    var kind = variables.GetValueOrDefault(write.Number);
                    // The folder array also stores image and system directories outside the proved audio cells.
                    if (IsOutsideSoundFolders(write, path.Folders.Number, path.FolderCells)) kind &= ~SoundStateWrite.Folders;
                    block.Writes |= kind;
                }
                if (SoundTransferTarget(script, command, fields, position, count) is { } target) block.Calls.Add(target);
                for (int slot = 1; slot < count; slot++)
                {
                    if (!IsControlTransferOperand(command, count, slot)) continue;
                    int destination = (int)ReadOperand(script.Bytes, position + slot * OperandSize).Size;
                    if (destination == 0) continue;
                    Link(block, destination);
                    Link(block, destination + 1);
                }
                if (command == "LOOPEND" && loopStarts.TryGetValue(index, out int loop)) Link(block, loop);
                if (index >= enclosingEnd && command is "RETURN" or "END" or "GO" or "JUMP") reachable = false;
            }
            if (command == "IF" && count == 3 || command == "LOOP" && count == 2)
            {
                int end = (int)ReadOperand(script.Bytes, position + (count - 1) * OperandSize).Size;
                enclosingEnd = Math.Max(enclosingEnd, end);
                if (command == "LOOP" && end > index) loopStarts.TryAdd(end, index + 1);
            }
            position += count * OperandSize;
        }

        void Link(SoundEffectBlock from, int instruction)
        {
            if (instruction >= script.Layout.Count) return;
            int target = Array.BinarySearch(starts, instruction);
            if (target < 0) target = ~target - 1;
            if (target >= 0 && body[target] != from) body[target].Callers.Add(from);
        }
    }

    private static string? SoundTransferTarget(VerifiedScript script, string command, Parameter[] fields, int start, int count) => command switch
    {
        "GOSUB" => GosubTarget(script, fields, start, count),
        "GO" when SoundCallField(script, fields, start, count, "#", 2, 3) is { } target => Literal(script, target),
        _ => null,
    };

    private static bool SoundStartupEffects(SoundRoutine startup, SoundRoutine channels, IReadOnlyDictionary<string, SoundStateWrite> effects)
    {
        foreach (var row in startup.Code)
        {
            if (row.Command is not ("GOSUB" or "GO") || row.Text("#") is not { } target) continue;
            if (SoundRegistrationCalls.Contains(target)) return false;
            var allowed = target.ToUpperInvariant() switch
            {
                "ES.FOLDER.DEFINE" => SoundStateWrite.Folders,
                "ES.BGM.DEFINE" => SoundStateWrite.Music,
                "ES.SE.DEFINE" => SoundStateWrite.Effect,
                "ES.VOICE.DEFINE" => SoundStateWrite.Voice,
                "ES.SOUND.INIT" => SoundStateWrite.Groups,
                _ => SoundStateWrite.None,
            };
            if ((effects.GetValueOrDefault(target) & ~allowed) != SoundStateWrite.None) return false;
        }
        return !channels.Code.Any(row => row.Command is "GOSUB" or "GO" && row.Text("#") is { } target &&
            (SoundRegistrationCalls.Contains(target) || effects.ContainsKey(target)));
    }
}
