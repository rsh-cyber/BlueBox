using System.Buffers.Binary;

namespace BlueBox.Core;

internal static partial class YurisScenario
{
    [Flags]
    internal enum PossibleNameWrite { None = 0, Window = 1, Registry = 2 }

    internal sealed class LegacyNameRoutine(int instruction, StaticScenarioSource? source)
    {
        internal int Instruction { get; } = instruction;
        internal StaticScenarioSource? Source { get; } = source;
        internal PossibleNameWrite Writes { get; set; }
        internal bool UnknownContinuation { get; set; }
        internal HashSet<LegacyNameRoutine> Calls { get; } = [];
    }

    internal sealed class LegacyNameCallGraph(Dictionary<string, LegacyNameRoutine?> labels)
    {
        private const int MaxPrefixTargets = 256;
        private readonly string[] orderedNames = labels.Keys.Order(StringComparer.Ordinal).ToArray();
        private readonly Dictionary<string, LegacyNameRoutine[]?> prefixes = new(StringComparer.Ordinal);

        internal LegacyNameRoutine[]? Targets(string? label, string? prefix)
        {
            if (label != null)
                return labels.TryGetValue(label, out var routine) ? routine == null ? null : [routine] : [];
            if (prefix == null) return null;
            if (prefixes.TryGetValue(prefix, out var cached)) return cached;
            int first = Array.BinarySearch(orderedNames, prefix, StringComparer.Ordinal);
            if (first < 0) first = ~first;
            var candidates = new List<LegacyNameRoutine>();
            for (int i = first; i < orderedNames.Length && orderedNames[i].StartsWith(prefix, StringComparison.Ordinal); i++)
            {
                if (candidates.Count == MaxPrefixTargets || labels[orderedNames[i]] is not { } routine)
                    return prefixes[prefix] = null;
                candidates.Add(routine);
            }
            return prefixes[prefix] = candidates.Distinct().ToArray();
        }
    }

    private static LegacyNameCallGraph ReadLegacyNameCallGraph(LegacyMessageNames names, CommandList schema, ScriptList scripts,
        LabelList labels, Func<int, (StaticScenarioSource Source, VerifiedScript Script)?> scriptByIndex, CancellationToken token)
    {
        // YSLB hashes the original label bytes. Separate entries can differ only by case.
        var targets = new Dictionary<string, LegacyNameRoutine?>(StringComparer.Ordinal);
        var routines = new List<LegacyNameRoutine>();
        var calls = new List<(LegacyNameRoutine Owner, string? Name, string? Prefix)>();
        foreach (var group in labels.Scripts)
        {
            token.ThrowIfCancellationRequested();
            var rows = group.OrderBy(row => row.Instruction).ToArray();
            var item = scripts.Paths.TryGetValue(group.Key, out var entry) && rows.Length == entry.LabelCount
                ? scriptByIndex(group.Key) : null;
            if (item is not { } verified || verified.Script.Layout.Version != schema.Version ||
                rows.Any(row => row.Instruction >= verified.Script.Layout.Count))
            {
                foreach (var row in rows)
                    if (row.Name is { } missing) targets[missing] = null;
                continue;
            }
            var scopes = rows.Select(row => row.Instruction).Prepend(0).Distinct().Order()
                .Select(at => new LegacyNameRoutine(at, verified.Source)).ToArray();
            var indices = scopes.Select(scope => scope.Instruction).ToArray();
            foreach (var row in rows)
            {
                if (row.Name is not { } name) continue;
                if (!targets.TryAdd(name, scopes[Array.BinarySearch(indices, row.Instruction)])) targets[name] = null;
            }
            routines.AddRange(scopes);

            var code = ReadMessageInstructions(verified.Script, schema, 0, verified.Script.Layout.Count, token);
            for (int i = 0; i < scopes.Length; i++)
            {
                var scope = scopes[i];
                var next = i + 1 < scopes.Length ? scopes[i + 1] : null;
                int end = next?.Instruction ?? code.Length;
                for (int index = scope.Instruction; index < end; index++)
                {
                    token.ThrowIfCancellationRequested();
                    var instruction = code[index];
                    if (instruction.Command is "WORD" or "_") continue;
                    var write = ReadLegacyNameWrite(instruction, names);
                    scope.Writes |= LegacyCallMutation(write);
                    if (write.Effect == NameEffect.None && instruction.Command is "GOSUB" or "GO" or "JUMP")
                    {
                        var (literal, prefix) = LegacyCallTarget(instruction);
                        calls.Add((scope, literal, prefix));
                    }
                    for (int slot = 0; slot < instruction.Operands.Length; slot++)
                    {
                        var operand = instruction.Operands[slot];
                        if (!IsControlTransferOperand(instruction.Command, instruction.Operands.Length, slot) || operand.Size == 0) continue;
                        int destination = (int)operand.Size;
                        AddControlTarget(destination);
                        if (destination < code.Length) AddControlTarget(destination + 1);
                    }
                }
                if (next != null && code[end - 1].Command is not ("END" or "RETURN" or "GO" or "JUMP")) scope.Calls.Add(next);

                void AddControlTarget(int destination)
                {
                    if (destination >= code.Length) return;
                    int target = Array.BinarySearch(indices, destination);
                    if (target < 0) target = ~target - 1;
                    if (target != i) scope.Calls.Add(scopes[target]);
                }
            }
        }

        var graph = new LegacyNameCallGraph(targets);
        foreach (var (owner, literal, prefix) in calls)
        {
            token.ThrowIfCancellationRequested();
            if (graph.Targets(literal, prefix) is { } found) owner.Calls.UnionWith(found);
            else
            {
                owner.Writes |= PossibleNameWrite.Window | PossibleNameWrite.Registry;
                owner.UnknownContinuation = true;
            }
        }
        var dependents = new Dictionary<LegacyNameRoutine, List<LegacyNameRoutine>>();
        foreach (var routine in routines)
        foreach (var target in routine.Calls)
        {
            if (!dependents.TryGetValue(target, out var callers)) dependents[target] = callers = [];
            callers.Add(routine);
        }
        var work = new Queue<LegacyNameRoutine>(routines.Where(routine => routine.Writes != PossibleNameWrite.None));
        while (work.TryDequeue(out var target))
        {
            token.ThrowIfCancellationRequested();
            if (!dependents.TryGetValue(target, out var callers)) continue;
            foreach (var caller in callers)
            {
                var effects = caller.Writes | target.Writes;
                if (effects == caller.Writes) continue;
                caller.Writes = effects;
                work.Enqueue(caller);
            }
        }
        return graph;
    }

    private static PossibleNameWrite LegacyCallMutation(MessageNameWrite write) => write.Effect switch
    {
        NameEffect.None or NameEffect.Reset => PossibleNameWrite.None,
        NameEffect.Gate when write.Integer is not (null or 0) => PossibleNameWrite.None,
        NameEffect.Text or NameEffect.Graphic when write.Literal == "" => PossibleNameWrite.None,
        NameEffect.Registry => PossibleNameWrite.Registry,
        NameEffect.UnknownRegistry => PossibleNameWrite.Window | PossibleNameWrite.Registry,
        _ => PossibleNameWrite.Window,
    };

    private static (string? Literal, string? Prefix) LegacyCallTarget(MessageInstruction row)
    {
        if (row.Text("#") is { } literal) return (literal, null);

        // The VM concatenates a fixed string with one scalar or indexed variable. The variable can
        // select only labels starting with the literal. RPN with other operations is left unresolved.
        var value = row.Value("#", 3);
        if (value.Length < 14 || value[0] != 0x4d || !value.EndsWith(Plus)) return default;
        int literalLength = BinaryPrimitives.ReadUInt16LittleEndian(value[1..]);
        if (literalLength < 3 || literalLength > value.Length - 12) return default;
        string prefix = ReadQuoted(value.Slice(3, literalLength), row.Script.TextEncoding);
        if (prefix.Length == 0 || prefix.Any(c => !(char.IsAsciiLetterOrDigit(c) || c is '_' or '.'))) return default;
        var reference = value.Slice(3 + literalLength, value.Length - 6 - literalLength);
        return LegacyCallReference(ref reference, 0) && reference.IsEmpty ? (null, prefix) : default;
    }

    private static bool LegacyCallReference(ref ReadOnlySpan<byte> expression, int depth)
    {
        if (depth > 8 || expression.Length < 6 || expression[1] != 3 || expression[2] != 0 || expression[0] is not (0x48 or 0x56))
            return false;
        bool indexed = expression[0] == 0x56;
        expression = expression[6..];
        if (!indexed) return true;
        do
        {
            int width = expression.IsEmpty ? 0 : expression[0] switch { 0x42 => 4, 0x57 => 5, 0x49 => 7, 0x4c => 11, _ => 0 };
            if (width != 0)
            {
                if (expression.Length < width || MessageInteger(expression[..width]) is null) return false;
                expression = expression[width..];
            }
            else if (!LegacyCallReference(ref expression, depth + 1)) return false;
            if (expression.StartsWith(EndIndex))
            {
                expression = expression[4..];
                return true;
            }
            if (!expression.StartsWith(new byte[] { 0x2c, 0, 0 })) return false;
            expression = expression[3..];
        } while (!expression.IsEmpty);
        return false;
    }
}
