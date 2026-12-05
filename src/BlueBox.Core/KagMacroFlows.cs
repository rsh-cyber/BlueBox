using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace BlueBox.Core;

internal static partial class KagScript
{
    private const string FlowIdentifier = @"[A-Za-z_]\w*";
    private const string FlowVariable = @"(?:tf|mp)\." + FlowIdentifier;
    private static readonly Regex FlowMember = new(@"\A" + FlowVariable + @"\z", RegexOptions.CultureInvariant);
    private static readonly Regex FlowAssignment = new(@"\A\s*(?<key>" + FlowVariable + @")\s*=(?!=)\s*(?<value>.+?)\s*;?\s*\z",
        RegexOptions.CultureInvariant);
    private static readonly Regex PossibleFlowWrite = new(@"\b(?<key>" + FlowVariable + @")\s*(?:\+\+|--|[+\-*/&|^%]?\s*=(?!=))",
        RegexOptions.CultureInvariant);
    private static readonly Regex FlowParameter = new(@"\A%(?<name>" + FlowIdentifier + @")(?:\|(?<default>[^|]+))?\z",
        RegexOptions.CultureInvariant);
    private static readonly Regex GuardComparison = new(@"\A(?<left>.+?)\s*(?<op>!==|===|!=|==|<=|>=|<|>)\s*(?<right>.+)\z",
        RegexOptions.CultureInvariant);
    private static readonly Regex SoundExists = new(@"\AisExistSoundStorage\(\s*(?<storage>" + FlowVariable + @")\s*\)\z",
        RegexOptions.CultureInvariant);
    private static readonly Regex AlreadyLoaded = new("""\Atypeof\(\.?[A-Za-z_][\w.]*\)\s*!==?\s*['"]undefined['"]\z""",
        RegexOptions.CultureInvariant);
    private static readonly Regex ReplayCall = new(@"\A\s*kag\s*\.\s*se\s*\[\s*(?<buf>[0-9]{1,4})\s*\]\s*\.\s*play\s*\(\s*%\[(?<fields>.*)\]\s*\)\s*;?\s*\z",
        RegexOptions.CultureInvariant);
    private static readonly Regex ReplayField = new("""\G\s*(?:(?:storage\s*:\s*(?<quote>['"])(?<path>[^'"\\]+)\k<quote>)|(?:loop\s*:\s*(?<loop>false|0)))\s*(?<more>,|\z)""",
        RegexOptions.CultureInvariant);
    private static readonly Regex MessageLayerName = new(@"\Amessage[0-9]+\z", RegexOptions.CultureInvariant);
    private static readonly Regex NameWindowDraw = new(@"\A\.?[A-Za-z_]\w*\.draw_text\(\s*mp\.text\s*,\s*mp\.[A-Za-z_]\w*\s*\)\z",
        RegexOptions.CultureInvariant);
    private static readonly StringComparer KagNames = StringComparer.OrdinalIgnoreCase;

    private enum ValueType { Unknown, Empty, String, Integer, Boolean }
    private readonly record struct FlowValue(ValueType Type, string Text)
    {
        internal static readonly FlowValue Empty = new(ValueType.Empty, "");
        internal bool IsEmpty => Type == ValueType.Empty || Type == ValueType.String && Text.Length == 0 ||
            Type == ValueType.Integer && Text == "0" || Type == ValueType.Boolean && Text == "false";
    }

    private static FlowValue FlowLiteral(string value, bool unquoted = false)
    {
        if (value == "void") return FlowValue.Empty;
        if (value is "true" or "false") return new(ValueType.Boolean, value);
        if (long.TryParse(value, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out long number))
            return new(ValueType.Integer, number.ToString(CultureInfo.InvariantCulture));
        if (value.Length is >= 2 and <= 242 && value[0] is '\'' or '"' && value[0] == value[^1] &&
            !value.AsSpan(1, value.Length - 2).ContainsAny(value[0], '\\', '\u0060') && !value.Any(char.IsControl))
            return new(ValueType.String, value[1..^1]);
        return unquoted && (value.Length == 0 || SafeLiteral(value)) ? new(ValueType.String, value) : default;
    }

    private static FlowValue FlowRead(string expression, Dictionary<string, FlowValue> values, bool argument = false)
    {
        string value = expression.Trim();
        if (argument && FlowParameter.Match(value) is { Success: true } parameter)
        {
            var stored = values.GetValueOrDefault("mp." + parameter.Groups["name"].Value, FlowValue.Empty);
            return stored.Type == ValueType.Empty && parameter.Groups["default"].Success
                ? FlowLiteral(parameter.Groups["default"].Value, unquoted: true) : stored;
        }
        if (value.StartsWith('&')) value = value[1..].TrimStart();
        else if (argument) return FlowLiteral(value, unquoted: true);
        if (FlowMember.IsMatch(value))
            return values.GetValueOrDefault(value, value.StartsWith("mp.", StringComparison.Ordinal) ? FlowValue.Empty : default);
        return FlowLiteral(value);
    }

    private static bool TryFlowAssignment(Token command, out string key, out string value)
    {
        string expression = Value(command, "exp");
        var match = expression.Length <= 4096 ? FlowAssignment.Match(expression) : Match.Empty;
        key = match.Groups["key"].Value;
        value = match.Groups["value"].Value;
        return match.Success && !command.Data.Contains('\u0060') &&
            (!value.Contains(';') || FlowLiteral(value).Type == ValueType.String);
    }

    private static bool InvalidateWrites(string expression, Dictionary<string, FlowValue> values, bool scenario)
    {
        bool changed = false;
        foreach (Match match in PossibleFlowWrite.Matches(expression))
        {
            string name = match.Groups["key"].Value;
            if (scenario && name.StartsWith("mp.", StringComparison.Ordinal)) continue;
            if (values.Count < 64 || values.ContainsKey(name)) values[name] = default;
            changed = true;
        }
        return changed;
    }

    private static bool TryReplay(Token tag, out Replay replay)
    {
        replay = default;
        if (tag.Name is not ("eval" or "hbutton" or "button") || Value(tag, "cond").Length != 0 ||
            Attribute.Replace(tag.Data, "").Trim().Length != 0 || Value(tag, "target").Length != 0 || Value(tag, "storage").Length != 0)
            return false;
        var match = ReplayCall.Match(Value(tag, "exp"));
        if (!match.Success || match.Length > 1024) return false;
        string fields = match.Groups["fields"].Value;
        string? storage = null;
        bool loop = false;
        for (int offset = 0; offset < fields.Length;)
        {
            var field = ReplayField.Match(fields, offset);
            if (!field.Success || field.Length == 0) return false;
            if (field.Groups["path"].Success)
            {
                if (storage != null) return false;
                storage = field.Groups["path"].Value;
            }
            else if (loop) return false;
            else loop = true;
            offset += field.Length;
            if (offset == fields.Length && field.Groups["more"].Length != 0) return false;
        }
        if (storage == null || !SafeLiteral(storage)) return false;
        replay = new(storage, int.Parse(match.Groups["buf"].Value, CultureInfo.InvariantCulture));
        return true;
    }

    private readonly record struct Replay(string Storage, int Channel)
    {
        internal string Operation => $"kag.se[{Channel}].play";
    }

    private sealed record FlowPart(Token Tag, List<FlowBranch>? Branches);
    private sealed record FlowBranch(string? Condition, List<FlowPart> Body);
    private sealed record FlowMacro(string Name, string Site, Token[] Commands, List<FlowPart> Body)
    {
        internal string Digest { get; } = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
            string.Join('\n', Commands.Select(t => t.Name + "\t" + t.Data)))));
    }

    private static List<FlowPart> ReadFlowBlock(List<Token> tokens, ref int position, int depth)
    {
        if (depth > 16) throw new InvalidDataException();
        var result = new List<FlowPart>();
        while (position < tokens.Count)
        {
            var tag = tokens[position];
            if (tag.Name is "else" or "elsif" or "endif") break;
            position++;
            if (tag.Name != "if")
            {
                result.Add(new(tag, null));
                continue;
            }
            var branches = new List<FlowBranch>();
            bool fallback = false;
            while (true)
            {
                string? condition = fallback ? null : Value(tag, "exp");
                if (fallback ? !ExactArgs(tag) : !ExactArgs(tag, "exp") || condition!.Length == 0) throw new InvalidDataException();
                branches.Add(new(condition, ReadFlowBlock(tokens, ref position, depth + 1)));
                if (position == tokens.Count) throw new InvalidDataException();
                tag = tokens[position++];
                if (tag.Name == "endif" && ExactArgs(tag)) break;
                if (fallback || tag.Name is not ("else" or "elsif")) throw new InvalidDataException();
                fallback = tag.Name == "else";
            }
            result.Add(new(new("if", ""), branches));
        }
        return result;
    }

    private sealed record FlowImport(string Storage, bool Definite);
    private sealed record FlowSource(Dictionary<string, FlowMacro?> Macros, List<FlowImport> Calls, HashSet<string> NameLayers);

    private sealed class MacroFlowCatalog(List<Script> scripts, CancellationToken token)
    {
        private readonly Dictionary<string, FlowSource> parsed = new(KagNames);
        private readonly Dictionary<(string Package, string? Entrance), MacroLibrary> editions = [];
        private readonly ILookup<string, Script> byLeaf = scripts.ToLookup(s => Path.GetFileName(Key(s.Asset.Name)), KagNames);
        private readonly ILookup<string, Script> byPath = scripts.ToLookup(s => Key(s.Asset.Name), KagNames);

        private Script[] Resolve(string reference, AssetRecord site)
        {
            if (!SafeLiteral(reference) || !reference.EndsWith(".ks", StringComparison.OrdinalIgnoreCase)) return [];
            string path = Key(reference);
            var sameEntrance = (path.Contains('/') ? byPath[path] : byLeaf[path])
                .Where(s => KagNames.Equals(s.Asset.EntranceEngine, site.EntranceEngine)).ToArray();
            var local = sameEntrance.Where(s => KagNames.Equals(s.Asset.Package, site.Package)).ToArray();
            if (local.Length != 0) return local;
            return sameEntrance.Where(s => !ChinesePatchText.IsPatchSource(s.Asset) &&
                DeclaredPatchPackages.MountedPatchMember(s.Asset) == null).ToArray();
        }

        internal MacroLibrary For(Script script)
        {
            var asset = script.Asset;
            var key = (asset.Package, asset.EntranceEngine);
            if (!editions.TryGetValue(key, out var library))
            {
                library = new();
                var starts = Resolve("first.ks", asset);
                Populate(library, starts, asset);
                if (starts is [var first] && !library.OptionalNameLayer &&
                    ReadSource(first).NameLayers is { Count: > 0 } initialized)
                {
                    library.NameLayers.Clear();
                    if (initialized.Count == 1) library.NameLayers.UnionWith(initialized);
                }
                editions.Add(key, library);
            }
            if (library.Sources.Contains(asset.Id) ||
                !script.Body.Contains("macro", StringComparison.OrdinalIgnoreCase) &&
                !script.Body.Contains("call", StringComparison.OrdinalIgnoreCase)) return library;
            var local = ReadSource(script);
            if (local.Macros.Count == 0 && local.Calls.Count == 0) return library;
            var withLocal = new MacroLibrary(library);
            Populate(withLocal, [script], asset);
            return withLocal;
        }

        private void Populate(MacroLibrary library, Script[] roots, AssetRecord edition)
        {
            // Limit the traversal to the statically named startup/import graph for this edition.
            var pending = new Stack<(Script Script, bool Definite)>(roots.Select(s => (s, roots.Length == 1)));
            var possible = new Dictionary<string, FlowSource>(KagNames);
            while (pending.TryPop(out var item) && library.Sources.Count + possible.Count < 256)
            {
                token.ThrowIfCancellationRequested();
                var (current, definite) = item;
                if (library.Sources.Contains(current.Asset.Id) || !definite && possible.ContainsKey(current.Asset.Id)) continue;
                var source = ReadSource(current);
                if (definite)
                {
                    library.Sources.Add(current.Asset.Id);
                    possible.Remove(current.Asset.Id);
                    library.NameLayers.UnionWith(source.NameLayers);
                    foreach (var (name, definition) in source.Macros)
                        if (!library.Macros.TryAdd(name, definition)) library.Macros[name] = null;
                }
                else possible.Add(current.Asset.Id, source);
                foreach (var call in source.Calls)
                {
                    var targets = Resolve(call.Storage, edition);
                    foreach (var next in targets)
                        pending.Push((next, definite && call.Definite && targets.Length == 1));
                }
            }
            foreach (var source in possible.Values)
            {
                foreach (string name in source.Macros.Keys) library.Macros[name] = null;
                if (source.NameLayers.Count == 0) continue;
                library.OptionalNameLayer = true;
            }
            if (library.OptionalNameLayer) library.NameLayers.Clear();
        }

        private FlowSource ReadSource(Script script)
        {
            if (parsed.TryGetValue(script.Asset.Id, out var found)) return found;
            var definitions = new Dictionary<string, FlowMacro?>(KagNames);
            var calls = new List<FlowImport>();
            var layers = new HashSet<string>(KagNames);
            var commands = new List<Token>();
            string? macro = null;
            string block = "";
            int lineNumber = 0, macroLine = 0, depth = 0;
            bool valid = false, live = true, initial = true;
            void Finish(bool ended)
            {
                if (macro == null) return;
                FlowMacro? definition = null;
                if (ended && valid && commands.Count <= 768)
                {
                    int position = 0;
                    try
                    {
                        var body = ReadFlowBlock(commands, ref position, 0);
                        if (position == commands.Count)
                            definition = new(macro, script.Asset.Id + "#" + macroLine, commands.ToArray(), body);
                    }
                    catch (InvalidDataException) { }
                }
                if (!definitions.TryAdd(macro, definition)) definitions[macro] = null;
                macro = null;
                commands.Clear();
            }

            using var reader = new StringReader(script.Body);
            while (reader.ReadLine() is { } raw)
            {
                token.ThrowIfCancellationRequested();
                lineNumber++;
                string line = raw.Trim();
                if (line.Length == 0 || line[0] == ';') continue;
                if (block.Length == 0 && line.StartsWith('*'))
                {
                    if (initial) initial = false;
                    else if (macro != null) valid = false;
                    else live = false;
                    continue;
                }
                initial = false;
                foreach (var tag in Tokens(line))
                {
                    if (block.Length != 0)
                    {
                        if (tag.Name == block) block = "";
                        continue;
                    }
                    if (tag.Name is "iscript" or "ignore")
                    {
                        if (tag.Name == "iscript" && macro != null) valid = false;
                        block = tag.Name == "iscript" ? "endscript" : "endignore";
                        continue;
                    }
                    if (tag.Name == "macro")
                    {
                        bool nested = macro != null;
                        Finish(false);
                        string name = Value(tag, "name");
                        if (name.Length is 0 or > 128) continue;
                        macro = name.ToLowerInvariant();
                        macroLine = lineNumber;
                        valid = live && depth == 0 && !nested && ExactArgs(tag, "name");
                        continue;
                    }
                    if (macro != null)
                    {
                        if (tag.Name == "endmacro") Finish(ExactArgs(tag));
                        else if (commands.Count <= 768) commands.Add(tag);
                        continue;
                    }
                    if (tag.Name == "if") depth++;
                    else if (tag.Name == "endif") depth = Math.Max(0, depth - 1);
                    if (live && tag.Name == "call" && calls.Count < 128 && Value(tag,"storage") is { Length: > 0 } storage &&
                        (ExactArgs(tag, "storage") || ExactArgs(tag,"storage","cond") || ExactArgs(tag,"storage","target") ||
                        ExactArgs(tag,"storage","target","cond")))
                        calls.Add(new(storage, depth == 0 && ExactArgs(tag,"storage")));
                    if (!live || depth != 0) continue;
                    if (tag.Name == "namewin_init" && Value(tag, "cond").Length == 0 &&
                        MessageLayerName.IsMatch(Value(tag, "layer"))) layers.Add(Value(tag, "layer"));
                    if (tag.Name is "jump" or "s" && Value(tag, "cond").Length == 0 ||
                        tag.Name == "return" && !AlreadyLoaded.IsMatch(Value(tag, "cond")) ||
                        tag.Name.Length == 0 && tag.Data.Trim().Length > 0) live = false;
                    if (tag.Name == "erasemacro" && !string.IsNullOrWhiteSpace(Value(tag, "name"))) definitions[Value(tag, "name")] = null;
                    if (tag.Name == "renamemacro")
                        foreach (string field in new[] { "from", "to" })
                            if (!string.IsNullOrWhiteSpace(Value(tag, field))) definitions[Value(tag, field)] = null;
                }
            }
            Finish(false);
            return parsed[script.Asset.Id] = new(definitions, calls, layers);
        }
    }

    private sealed class FlowState
    {
        internal readonly Dictionary<string, FlowValue> Vars;
        internal FlowValue Layer;
        internal FlowValue Speaker = FlowValue.Empty;
        internal bool SpeakerSeen;
        internal bool Invalid;
        internal bool UnknownSound;
        internal string? CertainSound;
        internal readonly Dictionary<string, string> Sounds = new(KagNames);

        internal FlowState(Dictionary<string, FlowValue> values) => Vars = values;

        internal FlowState Copy()
        {
            var copy = new FlowState(new(Vars, StringComparer.Ordinal))
            {
                Layer = Layer, Speaker = Speaker, SpeakerSeen = SpeakerSeen, Invalid = Invalid,
                UnknownSound = UnknownSound, CertainSound = CertainSound
            };
            foreach (var (name, source) in Sounds) copy.Sounds.Add(name, source);
            return copy;
        }

        internal static FlowState Join(FlowState left, FlowState right)
        {
            JoinValues(left.Vars, right.Vars);
            left.Layer = left.Layer == right.Layer ? left.Layer : default;
            left.Speaker = left.Speaker == right.Speaker || left.Speaker.IsEmpty && right.Speaker.IsEmpty ? left.Speaker : default;
            left.SpeakerSeen |= right.SpeakerSeen;
            left.Invalid |= right.Invalid;
            left.UnknownSound |= right.UnknownSound;
            if (!KagNames.Equals(left.CertainSound, right.CertainSound)) left.CertainSound = null;
            foreach (var (name, source) in right.Sounds) left.Sounds.TryAdd(name, source);
            return left;
        }
    }

    private static void JoinValues(Dictionary<string, FlowValue> left, Dictionary<string, FlowValue> right)
    {
        foreach (string name in left.Keys.Concat(right.Keys).Distinct(StringComparer.Ordinal).ToArray())
        {
            var a = FlowRead(name, left);
            var b = FlowRead(name, right);
            left[name] = a == b ? a : default;
        }
    }

    private sealed class AdjacentValues
    {
        private sealed class Branch(Dictionary<string, FlowValue> start)
        {
            internal Dictionary<string, FlowValue> Start { get; } = new(start, StringComparer.Ordinal);
            internal Dictionary<string, FlowValue>? Joined { get; private set; }
            internal bool HasElse { get; set; }

            internal void Add(Dictionary<string, FlowValue> values)
            {
                if (Joined == null) Joined = new(values, StringComparer.Ordinal);
                else JoinValues(Joined, values);
            }
        }
        private readonly Stack<Branch> branches = new();
        internal Dictionary<string, FlowValue> Values { get; private set; } = new(StringComparer.Ordinal);
        internal void Update(Dictionary<string, FlowValue> values) => Values = new(values, StringComparer.Ordinal);
        internal void PreserveResets()
        {
            foreach (string name in Values.Where(pair => !pair.Value.IsEmpty).Select(pair => pair.Key).ToArray())
                Values.Remove(name);
        }

        internal void ReadBranch(string tag)
        {
            if (tag == "if" && branches.Count < 16)
            {
                branches.Push(new(Values));
                return;
            }
            if (tag == "if" || !branches.TryPeek(out var branch) || branch.HasElse && tag != "endif")
            {
                branches.Clear();
                Values.Clear();
                return;
            }
            branch.Add(Values);
            if (tag == "endif")
            {
                branches.Pop();
                if (!branch.HasElse) branch.Add(branch.Start);
                Values = branch.Joined!;
            }
            else
            {
                branch.HasElse = tag == "else";
                Values = new(branch.Start, StringComparer.Ordinal);
            }
        }
    }

    private sealed record FlowOutcome(FlowMacro Macro, FlowValue Speaker, bool SpeakerSeen,
        Dictionary<string, string> Sounds, string? CertainSound, bool UnknownSound, Dictionary<string, FlowValue> Values)
    {
        internal bool HasCue => SpeakerSeen || Sounds.Count > 0 || UnknownSound;
    }

    private sealed class MacroLibrary
    {
        internal readonly HashSet<string> Sources = new(KagNames);
        internal readonly Dictionary<string, FlowMacro?> Macros = new(KagNames);
        internal readonly HashSet<string> NameLayers = new(KagNames);
        internal bool OptionalNameLayer;
        private readonly Dictionary<string, FlowOutcome?> empty = new(KagNames);

        internal MacroLibrary() { }
        internal MacroLibrary(MacroLibrary existing)
        {
            Sources.UnionWith(existing.Sources);
            NameLayers.UnionWith(existing.NameLayers);
            OptionalNameLayer = existing.OptionalNameLayer;
            foreach (var (name, macro) in existing.Macros) Macros.Add(name, macro);
        }

        internal string? PageEnd(Token tag)
        {
            if (!ExactArgs(tag)) return null;
            if (tag.Name == "p" && !Macros.ContainsKey("p")) return "p";
            if (Macros.ContainsKey("p") || Macros.ContainsKey("ws") || Macros.GetValueOrDefault(tag.Name) is not { } wrapper ||
                wrapper.Body.LastOrDefault() is not { Tag.Name: "p" } stop || !ExactArgs(stop.Tag) ||
                !wrapper.Body.Take(wrapper.Body.Count - 1).All(PageWait)) return null;
            return wrapper.Digest;
        }

        private static bool PageWait(FlowPart step)
        {
            if (step.Branches != null)
                return step.Branches.All(branch => (branch.Condition == null ||
                    Regex.IsMatch(branch.Condition, @"\A\s*!?\s*[A-Za-z_]\w*(?:\.[A-Za-z_]\w*)+\s*\z")) && branch.Body.All(PageWait));
            return step.Tag.Name == "ws" && (ExactArgs(step.Tag, "buf") || ExactArgs(step.Tag, "buf", "canskip") &&
                    Value(step.Tag, "canskip") is "true" or "false") &&
                int.TryParse(Value(step.Tag, "buf"), NumberStyles.None, CultureInfo.InvariantCulture, out _);
        }

        internal FlowOutcome? Analyze(Token call, Dictionary<string, FlowValue> pending, Func<string, bool> audioExists)
        {
            if (Macros.GetValueOrDefault(call.Name) is not { } macro || Value(call, "cond").Length != 0) return null;
            bool cache = call.Data.Length == 0 && pending.Count == 0;
            if (cache && empty.TryGetValue(call.Name, out var prior)) return prior;
            var state = new FlowState(new(pending, StringComparer.Ordinal));
            int budget = 10000;
            state = RunMacro(macro, call, state, new(KagNames), audioExists, ref budget);
            FlowOutcome? outcome = state.Invalid ? null :
                new(macro, state.Speaker, state.SpeakerSeen, state.Sounds, state.CertainSound, state.UnknownSound, state.Vars);
            if (cache) empty[call.Name] = outcome;
            return outcome;
        }

        private FlowState RunMacro(FlowMacro macro, Token call, FlowState state, HashSet<string> stack, Func<string, bool> audioExists, ref int budget)
        {
            if (stack.Count >= 12 || !stack.Add(macro.Name))
            {
                state.Invalid = true;
                return state;
            }
            var parameters = state.Vars.Where(v => v.Key.StartsWith("mp.", StringComparison.Ordinal)).ToArray();
            var next = new Dictionary<string, FlowValue>(StringComparer.Ordinal);
            var matches = Attribute.Matches(call.Data);
            if (Attribute.Replace(call.Data, "").Trim() == "*")
                foreach (var (name, value) in parameters) next[name] = value;
            foreach (Match match in matches)
            {
                string name = match.Groups[1].Value;
                if (name.Equals("cond", StringComparison.OrdinalIgnoreCase)) continue;
                next["mp." + name] = FlowRead(Value(call, name), state.Vars, argument: true);
            }
            foreach (var (name, _) in parameters) state.Vars.Remove(name);
            foreach (var (name, value) in next) state.Vars[name] = value;
            state = Run(macro.Body, state, stack, audioExists, ref budget);
            foreach (string name in state.Vars.Keys.Where(key => key.StartsWith("mp.", StringComparison.Ordinal)).ToArray()) state.Vars.Remove(name);
            foreach (var (name, value) in parameters) state.Vars[name] = value;
            stack.Remove(macro.Name);
            return state;
        }

        private FlowState Run(List<FlowPart> parts, FlowState state, HashSet<string> stack, Func<string, bool> audioExists, ref int budget)
        {
            foreach (var (tag, branches) in parts)
            {
                if (--budget < 0 || state.Invalid) { state.Invalid = true; return state; }
                if (branches != null) state = RunBranches(branches, 0, state, stack, audioExists, ref budget);
                else
                {
                    string condition = Value(tag, "cond");
                    bool? applies = condition.Length == 0 ? true : Evaluate(condition, state.Vars, audioExists);
                    if (applies == true) state = Act(tag, state, stack, audioExists, ref budget);
                    else if (applies == null)
                        state = FlowState.Join(state, Act(tag, state.Copy(), stack, audioExists, ref budget));
                }
            }
            return state;
        }

        private FlowState RunBranches(List<FlowBranch> branches, int index, FlowState state, HashSet<string> stack,
            Func<string, bool> audioExists, ref int budget)
        {
            if (index == branches.Count) return state;
            var branch = branches[index];
            bool? applies = branch.Condition == null ? true : Evaluate(branch.Condition, state.Vars, audioExists);
            if (applies == true) return Run(branch.Body, state, stack, audioExists, ref budget);
            if (applies == false) return RunBranches(branches, index + 1, state, stack, audioExists, ref budget);
            var whenTrue = Run(branch.Body, state.Copy(), stack, audioExists, ref budget);
            return FlowState.Join(whenTrue, RunBranches(branches, index + 1, state, stack, audioExists, ref budget));
        }

        private FlowState Act(Token tag, FlowState state, HashSet<string> stack, Func<string, bool> audioExists, ref int budget)
        {
            var values = state.Vars;
            switch (tag.Name)
            {
                case "eval" when !Macros.ContainsKey("eval"):
                    if (stack.Contains("namewin_text") && ExactArgs(tag,"exp") && NameWindowDraw.IsMatch(Value(tag,"exp")))
                    {
                        state.SpeakerSeen = true;
                        state.Speaker = FlowRead("mp.text",values);
                    }
                    else if (TryFlowAssignment(tag, out string name, out var expression)) values[name] = FlowRead(expression, values);
                    else InvalidateWrites(Value(tag, "exp"), values, scenario: false);
                    return state;
                case "current" when !Macros.ContainsKey("current"):
                    state.Layer = FlowRead(Value(tag, "layer"), values, argument: true);
                    return state;
                case "namewin_clear" when !Macros.ContainsKey("namewin_clear"):
                    state.SpeakerSeen = true;
                    state.Speaker = FlowValue.Empty;
                    return state;
                case "namewin_text" when !Macros.ContainsKey("namewin_text"):
                case "speaker" when !Macros.ContainsKey("speaker"):
                case "name" when !Macros.ContainsKey("name"):
                    state.SpeakerSeen = true;
                    state.Speaker = FlowRead(Value(tag, tag.Name == "namewin_text" ? "text" : "name"), values, argument: true);
                    return state;
                case "emb" when !Macros.ContainsKey("emb") && state.Layer.Type == ValueType.String && NameLayers.Contains(state.Layer.Text):
                    AddName(state, FlowRead(Value(tag, "exp"), values));
                    return state;
                case "" when state.Layer.Type == ValueType.String && NameLayers.Contains(state.Layer.Text):
                    if (!string.IsNullOrWhiteSpace(tag.Data)) AddName(state, new(ValueType.String, tag.Data.Trim()));
                    return state;
                case "playse" or "fadeinse" when !Macros.ContainsKey(tag.Name):
                    var sound = FlowRead(Value(tag, "storage"), values, argument: true);
                    if (sound.Type == ValueType.String && SafeLiteral(sound.Text))
                    {
                        state.Sounds.TryAdd(sound.Text, tag.Name + ".storage");
                        state.CertainSound = sound.Text;
                    }
                    else if (!sound.IsEmpty) state.UnknownSound = true;
                    return state;
                case "return" or "jump" or "call" or "s" or "invalid":
                    state.Invalid = true;
                    return state;
            }
            if (Macros.GetValueOrDefault(tag.Name) is { } nested)
                return RunMacro(nested, tag, state, stack, audioExists, ref budget);
            return state;
        }

        private static void AddName(FlowState state, FlowValue value)
        {
            state.SpeakerSeen = true;
            if (value.IsEmpty) return;
            state.Speaker = state.Speaker.IsEmpty ? value :
                state.Speaker.Type == ValueType.String && value.Type == ValueType.String
                    ? new(ValueType.String, state.Speaker.Text + value.Text) : default;
        }

        private static bool? Evaluate(string expression, Dictionary<string, FlowValue> values, Func<string, bool> audioExists)
        {
            bool? total = false;
            foreach (string either in expression.Split("||"))
            {
                bool? both = true;
                foreach (string and in either.Split("&&")) both &= Test(and.Trim(), values, audioExists);
                total |= both;
            }
            return total;
        }

        private static bool? Test(string test, Dictionary<string, FlowValue> values, Func<string, bool> audioExists)
        {
            if (SoundExists.Match(test) is { Success: true } exists)
            {
                var reference = FlowRead(exists.Groups["storage"].Value, values);
                return reference.Type == ValueType.String ? audioExists(reference.Text) : reference.IsEmpty ? false : null;
            }
            if (GuardComparison.Match(test) is not { Success: true } comparison)
            {
                bool invert = test.StartsWith('!');
                var atom = FlowRead(invert ? test[1..] : test, values);
                return atom.Type == ValueType.Unknown ? null : invert == atom.IsEmpty;
            }
            var left = FlowRead(comparison.Groups["left"].Value, values);
            var right = FlowRead(comparison.Groups["right"].Value, values);
            if (left.Type == ValueType.Unknown || right.Type == ValueType.Unknown) return null;
            return comparison.Groups["op"].Value switch
            {
                "===" => left == right,
                "!==" => left != right,
                "==" => left == right || left.IsEmpty && right.IsEmpty,
                "!=" => left != right && !(left.IsEmpty && right.IsEmpty),
                var op when left.Type == ValueType.Integer && right.Type == ValueType.Integer =>
                    Compare(long.Parse(left.Text, CultureInfo.InvariantCulture), long.Parse(right.Text, CultureInfo.InvariantCulture), op),
                _ => null
            };
        }

        private static bool Compare(long left, long right, string operation) => operation switch
        {
            "<" => left < right, "<=" => left <= right, ">" => left > right, ">=" => left >= right, _ => false
        };
    }
}
