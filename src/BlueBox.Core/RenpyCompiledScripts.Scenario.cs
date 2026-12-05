using System.Text;

namespace BlueBox.Core;

internal static partial class RenpyCompiledScripts
{
    internal sealed record Scenario(long Version, int Slot, int PayloadStart, bool Retried, IReadOnlyList<AstNode> Nodes)
    {
        internal string Evidence => PayloadStart == 0 ? $"传统 zlib · AST {Version}" : $"RPC2 槽 {Slot} · AST {Version}";
    }

    internal sealed record AstBranch(string? Caption, IReadOnlyList<AstNode>? Nodes);

    internal sealed class AstNode(string kind, int offset, object? state, IReadOnlyList<AstNode> nodes, IReadOnlyList<AstBranch> branches)
    {
        internal string Kind { get; } = kind;
        internal int Offset { get; } = offset;
        internal IReadOnlyList<AstNode> Nodes { get; } = nodes;
        internal IReadOnlyList<AstBranch> Branches { get; } = branches;
        internal string? Filename => ValidFilename(Field(state, "filename"));
        internal int Line => ReadLine(Field(state, "linenumber"));
        internal int NewStringLine => Field(state, "newloc") is object?[] location && location is [Text file, var line] &&
            file.Value == Filename && ReadLine(line) is > 0 and var result
            ? result : Line;
        internal string? String(string field) => (Field(state, field) as Text)?.Value;
        internal string? Expression(string field) => Field(state, field) switch
        {
            Text text => text.Value,
            Instance expression when IsPyExpr(expression.Identity) && IsExpressionArguments(expression.Arguments) =>
                ((Text)expression.Arguments[0]!).Value,
            _ => null,
        };
        internal bool? Flag(string field) => Field(state, field) as bool?;
        internal bool IsNull(string field) => FieldEntry(state, field) is (1, null);
        internal bool IsAbsent(string field) => FieldEntry(state, field).Count == 0;
        internal string[]? StringTuple(string field) => Field(state, field) is object?[] values && values.All(value => value is Text)
            ? values.Cast<Text>().Select(text => text.Value).ToArray() : null;
        internal RenpyScriptBlock? Source(bool expression = false) =>
            Field(state, "code") is Instance code ? ReadSource(code, expression) : null;
    }

    internal static Scenario ReadScenario(byte[] bytes, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (bytes.Length > MaxContainerBytes) throw Invalid();
        var (first, second) = Slots(bytes);
        // Ren'Py loads the transformed slot first. Its Translate nodes carry the
        // runtime IDs verbatim. Meta source proofs continue to read only slot 1.
        if (second is { } transformed)
        {
            try { return Parse(transformed, retried: false); }
            catch (Exception ex) when (ex is InvalidDataException or IOException or DecoderFallbackException) { }
        }
        return Parse(first, second != null);

        Scenario Parse(PackedSlot slot, bool retried)
        {
            if (ReadPickle(bytes, slot, token, scenario: true) is not object?[] envelope ||
                envelope is not [PickleMap metadata, List<object?> body] ||
                Field(metadata, "version") is not long version || version <= 0)
                throw Invalid();
            var seen = new HashSet<Instance>();
            var blocks = new HashSet<List<object?>>();
            int characters = 0, visits = 0;
            var nodes = ReadBlock(body, 0);
            token.ThrowIfCancellationRequested();
            return new(version, slot.Number, slot.Start, retried, nodes);

            IReadOnlyList<AstNode> ReadBlock(List<object?> block, int depth)
            {
                if (block.Count == 0) return [];
                if (depth > MaxDepth || !blocks.Add(block)) throw Invalid();
                var result = new List<AstNode>(block.Count);
                foreach (object? item in block)
                {
                    if ((++visits & 1023) == 0) token.ThrowIfCancellationRequested();
                    if (item is not Instance node || !seen.Add(node)) throw Invalid();
                    if (node.Identity.Module != "renpy.ast")
                    {
                        // Keep an adjacency boundary for an unsupported instruction.
                        result.Add(new("", node.Offset, null, [], []));
                        continue;
                    }
                    if (node.Arguments.Length != 0 || !node.Built) throw Invalid();
                    string kind = node.Identity.Name;
                    var children = kind is "Label" or "Init" or "While" or "Translate" or "TranslateBlock" or "TranslateEarlyBlock"
                        ? ReadBlock(Field(node.State, "block") as List<object?> ?? throw Invalid(), depth + 1) : [];
                    var branches = kind switch
                    {
                        "If" => ReadBranches(Field(node.State, "entries"), choice: false, depth + 1),
                        "Menu" => ReadBranches(Field(node.State, "items"), choice: true, depth + 1),
                        _ => [],
                    };
                    var entry = new AstNode(kind, node.Offset, node.State, children, branches);
                    Charge(kind switch
                    {
                        "Say" or "TranslateSay" => Size(entry.String("what")) + Size(entry.Expression("who")),
                        "TranslateString" => Size(entry.String("old")) + Size(entry.String("new")),
                        "Python" or "EarlyPython" or "TranslatePython" => Size(entry.Source()?.Source),
                        "Define" or "Default" => Size(entry.Source(expression: true)?.Source),
                        "UserStatement" => Size(entry.String("line")),
                        _ => 0
                    });
                    result.Add(entry);
                }
                return result;
            }

            IReadOnlyList<AstBranch> ReadBranches(object? value, bool choice, int depth)
            {
                if (value is not List<object?> items) throw Invalid();
                var result = new List<AstBranch>(items.Count);
                foreach (object? item in items)
                {
                    if (item is not object?[] branch || branch.Length != (choice ? 3 : 2)) throw Invalid();
                    var caption = choice ? branch[0] as Text ?? throw Invalid() : null;
                    var child = branch[^1];
                    if (child is not List<object?> && !(choice && child is null)) throw Invalid();
                    Charge(Size(caption?.Value));
                    result.Add(new(caption?.Value, child is List<object?> body ? ReadBlock(body, depth) : null));
                }
                return result;
            }

            void Charge(int count)
            {
                if (count > MaxSourceCharacters - characters) throw Invalid();
                characters += count;
            }
        }
    }

    private static int Size(string? value) => value?.Length ?? 0;
    private static int ReadLine(object? value) => value is long line and > 0 and <= int.MaxValue ? (int)line : 0;
    private static string? ValidFilename(object? value) => value is Text { Value.Length: > 0 and <= 1024 } file &&
        file.Value[0] != '<' && !file.Value.Any(char.IsControl) ? file.Value : null;
}
