using AstNode = BlueBox.Core.RenpyCompiledScripts.AstNode;

namespace BlueBox.Core;

internal static partial class RenpyScenario
{
    private sealed record CompiledDefinition(StaticValue? Value, string Location);
    private sealed record SpeakerResolution(string Name, string Status, string Evidence, string? Declared = null);
    private readonly record struct PythonTarget(string Name, string Root, bool ExplicitStore);

    private sealed partial class Reader
    {
        private readonly Dictionary<string, CompiledDefinition?> compiledDefinitions = new(StringComparer.Ordinal);
        private readonly Dictionary<string, string> compiledWrites = new(StringComparer.Ordinal);

        private void GatherCompiledDeclarations(Script script)
        {
            if (script.Language is not (null or "None")) return;
            Walk(script.Compiled!.Nodes, declarative: true, initializing: false);

            void Walk(IReadOnlyList<AstNode> block, bool declarative, bool initializing)
            {
                foreach (var node in block)
                {
                    context.Token.ThrowIfCancellationRequested();
                    switch (node.Kind)
                    {
                        case "Define" or "Default":
                            if (node.String("varname") is not { } name || !IsName(name) || !TryStore(node, out string store)) break;
                            string token = store + name;
                            if (token == "config.voice_filename_format") customVoiceFilenames = true;
                            if (!declarative || !(node.IsAbsent("operator") || node.String("operator") == "=") ||
                                !(node.IsAbsent("index") || node.IsNull("index")))
                            {
                                compiledWrites.TryAdd(token, DefinitionLocation(script, node.Line));
                                break;
                            }
                            var value = node.Source(expression: true) is { } expression ? ReadStaticValue(expression.Source, context.Token) : null;
                            AddCompiledDefinition(token, QualifyValue(value, store), script, node.Line);
                            break;
                        case "Python" or "EarlyPython":
                            if (TryStore(node, out string pythonStore))
                                GatherPythonNames(script, node, pythonStore, declarative && (initializing || node.Kind == "EarlyPython"));
                            break;
                        case "Init":
                            Walk(node.Nodes, declarative: declarative, initializing: true);
                            break;
                        case "Label" or "While":
                            Walk(node.Nodes, declarative: false, initializing: false);
                            break;
                        case "Translate":
                            if (node.IsNull("language")) Walk(node.Nodes, declarative: false, initializing: false);
                            break;
                        case "If" or "Menu":
                            foreach (var branch in node.Branches)
                                if (branch.Nodes is { } children) Walk(children, declarative: false, initializing: false);
                            break;
                    }
                }
            }
        }

        private void GatherPythonNames(Script script, AstNode node, string store, bool initializing)
        {
            if (node.Source() is not { } source || node.Flag("hide") == true) return;
            if (LexStoredSource(source.Source, context.Token) is not { Count: > 0 } statements) return;
            int indentation = statements.Min(row => row.Indent);
            var scopes = new Stack<(int End, HashSet<string> Globals)>();
            for (int index = 0; index < statements.Count; index++)
            {
                context.Token.ThrowIfCancellationRequested();
                var statement = statements[index];
                while (scopes.TryPeek(out var scope) && index >= scope.End) scopes.Pop();
                if (IsPythonScope(statement))
                {
                    scopes.Push((statement.End, PythonGlobals(index + 1, statement.End)));
                    continue;
                }
                var words = statement.Tokens;
                for (int start = 0; start < words.Length;)
                {
                    int end = Array.FindIndex(words, start, word => word.Is(";"));
                    var clause = words.AsSpan(start, (end < 0 ? words.Length : end) - start);
                    if (TryAssignment(clause, out string target, out int right, out bool simple) &&
                        VisibleInStore(Target(clause[0], target)))
                    {
                        string name = clause[0].Is("store") ? target : store + target;
                        int line = source.Line is int at ? at + statement.Number - 1 : node.Line;
                        if (name == "config.voice_filename_format") customVoiceFilenames = true;
                        if (initializing && start == 0 && end < 0 && statement.Indent == indentation && !statement.HasBlock && simple)
                            AddCompiledDefinition(name, QualifyValue(ReadStaticValue(clause[right..]), store), script, line);
                        else compiledWrites.TryAdd(name, DefinitionLocation(script, line));
                    }
                    else
                    {
                        foreach (var destructured in DestructuredTargets(clause))
                        {
                            if (!VisibleInStore(destructured)) continue;
                            string name = destructured.ExplicitStore ? destructured.Name : store + destructured.Name;
                            int line = source.Line is int at ? at + statement.Number - 1 : node.Line;
                            if (name == "config.voice_filename_format") customVoiceFilenames = true;
                            compiledWrites.TryAdd(name, DefinitionLocation(script, line));
                        }
                    }
                    if (end < 0) break;
                    start = end + 1;
                }
            }

            bool VisibleInStore(PythonTarget target) => target.ExplicitStore ||
                target.Name.Contains('.') && target.Root is ("persistent" or "config") ||
                !scopes.TryPeek(out var nested) || nested.Globals.Contains(target.Root);

            HashSet<string> PythonGlobals(int start, int end)
            {
                var globals = new HashSet<string>(StringComparer.Ordinal);
                for (int index = start; index < end;)
                {
                    var row = statements[index];
                    if (row.Tokens[0].Is("global"))
                        foreach (var word in row.Tokens.Skip(1).Where(IsName)) globals.Add(word.Value);
                    index = IsPythonScope(row) ? row.End : index + 1;
                }
                return globals;
            }
        }

        private static PythonTarget Target(Lexeme first, string name) => new(name, first.Value, first.Is("store"));

        private static IReadOnlyList<PythonTarget> DestructuredTargets(ReadOnlySpan<Lexeme> tokens)
        {
            int grouping = 0;
            for (int i = 0; i < tokens.Length - 1; i++)
            {
                var current = tokens[i];
                if (current.Is("(") || current.Is("[")) grouping++;
                else if (current.Is(")") || current.Is("]")) grouping--;
                else if (current.Is("=") && grouping == 0)
                {
                    if (i == 0 || i > 256 || tokens[i + 1].Is("=") || TryVariable(tokens[..i], out _)) return [];
                    var result = new List<PythonTarget>();
                    return ReadTargets(tokens[..i], result, 0) ? result : [];
                }
            }
            return [];

            static bool ReadTargets(ReadOnlySpan<Lexeme> part, List<PythonTarget> result, int depth)
            {
                if (part.Length == 0 || depth > 16) return false;
                int comma = ArgumentEnd(part);
                if (comma < part.Length)
                {
                    for (int start = 0; start < part.Length;)
                    {
                        int end = start + ArgumentEnd(part[start..]);
                        if (!ReadTargets(part[start..end], result, depth + 1)) return false;
                        start = end + 1;
                    }
                    return true;
                }
                if (part[0].Is("*")) part = part[1..];
                if (TryVariable(part, out string name))
                {
                    result.Add(Target(part[0], name));
                    return true;
                }
                if (part.Length < 2 || !(part[0].Is("(") && part[^1].Is(")") || part[0].Is("[") && part[^1].Is("]"))) return false;
                return ReadTargets(part[1..^1], result, depth + 1);
            }
        }

        private static bool IsPythonScope(Statement row) => row.HasBlock && row.EndsWithColon &&
            (row.Tokens[0].Value is "def" or "class" || row.Tokens[0].Is("async") && row.Tokens[1].Is("def"));

        private void GatherImmediateName(Script script, AstNode node, Dictionary<string, CompiledDefinition> names)
        {
            // Keep only the effect of a single literal store assignment in a straight-line block.
            if (node.Source() is not { } source || node.Flag("hide") == true || !TryStore(node, out string store))
            {
                names.Clear();
                return;
            }
            var statements = LexStoredSource(source.Source, context.Token);
            if (statements is not [{ HasBlock: false } statement] ||
                !TryAssignment(statement.Tokens, out string target, out var right, out bool simple) || !simple ||
                ReadStaticValue(statement.Tokens.AsSpan(right)) is not { Kind: StaticValueKind.Literal, Localized: false } value)
            {
                names.Clear();
                return;
            }
            string name = statement.Tokens[0].Is("store") ? target : store + target;
            int line = source.Line is int at ? at + statement.Number - 1 : node.Line;
            names[name] = new(value, DefinitionLocation(script, line));
        }

        private static bool TryAssignment(ReadOnlySpan<Lexeme> tokens, out string name, out int right, out bool simple)
        {
            name = "";
            simple = false;
            int cursor = 1;
            while (cursor + 1 < tokens.Length && tokens[cursor].Is(".") && IsName(tokens[cursor + 1])) cursor += 2;
            right = cursor + 1;
            if (cursor >= tokens.Length || !TryVariable(tokens[..cursor], out name)) return false;
            simple = tokens[cursor].Is("=");
            if (!simple)
            {
                while (cursor < tokens.Length && tokens[cursor].Value is "+" or "-" or "*" or "/" or "&" or "|" or "^" or ">" or "<" or "%" or "@")
                    cursor++;
                if (cursor == right - 1 || cursor >= tokens.Length || !tokens[cursor].Is("=")) return false;
                right = cursor + 1;
            }
            return right < tokens.Length && !tokens[right].Is("=");
        }

        private static bool TryStore(AstNode node, out string store)
        {
            store = "";
            if (node.IsAbsent("store") || node.String("store") == "store") return true;
            if (node.String("store") is not { } name || !name.StartsWith("store.", StringComparison.Ordinal) ||
                !IsStoreVariable(name[6..])) return false;
            store = name[6..] + ".";
            return true;
        }

        private static StaticValue? QualifyValue(StaticValue? value, string store) =>
            store.Length == 0 || value is not { Kind: StaticValueKind.Reference or StaticValueKind.DynamicCharacter } ||
            value.Value.Contains('.') ? value : value with { Value = store + value.Value };

        private void AddCompiledDefinition(string name, StaticValue? value, Script script, int line)
        {
            if (!compiledDefinitions.TryAdd(name, new(value, DefinitionLocation(script, line)))) compiledDefinitions[name] = null;
        }

        private static string DefinitionLocation(Script script, int line) => $"{script.Source.Asset.Id} 第 {line} 行";

        private SpeakerResolution ResolveCompiledSpeaker(string who, IReadOnlyDictionary<string, CompiledDefinition>? immediate = null)
        {
            if (!IsStoreVariable(who))
            {
                var literal = who.Length <= 512 ? ReadStaticValue(who, context.Token) : null;
                return literal is { Kind: StaticValueKind.Literal, Localized: false }
                    ? Named(literal.Value, "AST who 字面名称")
                    : new("", "unresolved", "AST who 为运行时表达式");
            }
            string token = StoreVariable(who);
            if (incompleteSources) return new("", "unresolved", "脚本来源不完整，角色变量待核");
            var seen = new HashSet<string>(StringComparer.Ordinal);
            var proof = new List<string>();
            var writes = new List<string>();
            bool wantsName = false;
            while (seen.Count < 16 && seen.Add(token))
            {
                if (wantsName && writes.Count == 0 && immediate?.GetValueOrDefault(token) is { Value: { Kind: StaticValueKind.Literal } name } local)
                    return Named(name.Value, string.Join(" → ", proof) + $" → {token} 同块字面赋值 · {local.Location}");
                if (compiledWrites.TryGetValue(token, out string? writer))
                    writes.Add($"{token} 可在运行时赋值 · {writer}");
                else if (assignments.ContainsKey(token)) writes.Add($"{token} 在 Python 中赋值");
                if (!compiledDefinitions.TryGetValue(token, out var entry))
                    return Unresolved($"缺少 {token} 的唯一静态定义");
                if (entry is null) return new("", "conflict", $"{token} 有多个定义");
                proof.Add($"{token} · {entry.Location}");
                if (entry.Value is not { } value || value.Localized && IsRedefined("_"))
                    return Unresolved("名称表达式待核");
                switch (value.Kind)
                {
                    case StaticValueKind.Literal when wantsName:
                        return ResolvedDefinition(value.Value);
                    case StaticValueKind.Character when !wantsName && !IsRedefined("Character"):
                        return ResolvedDefinition(value.Value);
                    case StaticValueKind.DynamicCharacter when !wantsName && !IsRedefined("Character") && !IsRedefined("DynamicCharacter"):
                        wantsName = true;
                        token = value.Value;
                        break;
                    case StaticValueKind.Reference:
                        token = value.Value;
                        break;
                    default:
                        return Unresolved("角色构造或名称待核");
                }
            }
            return Unresolved("角色变量循环引用或超出静态解析深度");

            SpeakerResolution Unresolved(string reason, string? declared = null)
            {
                string evidence = string.Join(" · ", proof.Concat(writes).Append(reason));
                return new("", "unresolved", evidence, declared);
            }

            SpeakerResolution ResolvedDefinition(string display)
            {
                if (writes.Count == 0) return Named(display, string.Join(" → ", proof));
                return string.IsNullOrWhiteSpace(display) ? Unresolved("当前名称待核") :
                    Unresolved($"声明初始名称 {display}，当前名称待核", display);
            }
        }

        private bool IsRedefined(string token) =>
            compiledDefinitions.ContainsKey(token) || compiledWrites.ContainsKey(token) || assignments.ContainsKey(token);

        private static SpeakerResolution Named(string name, string proof) =>
            string.IsNullOrWhiteSpace(name) ? new("", "narrator", proof) : new(name, "named", proof);
    }
}
