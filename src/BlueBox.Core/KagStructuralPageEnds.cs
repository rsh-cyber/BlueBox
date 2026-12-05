using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace BlueBox.Core;

internal static partial class KagScript
{
    // Page endings have to agree in both effective script sets. This catalog
    // handles the native page wait and a small, auditable subset of wrappers.
    internal sealed class StructuralPageEnds
    {
        private static readonly StringComparer Names = StringComparer.OrdinalIgnoreCase;
        private const string Identifier = @"[A-Za-z_][A-Za-z0-9_]*";
        private const string Member = Identifier + @"(?:\." + Identifier + @")+";
        private const string IndexedMember = Identifier + @"(?:\." + Identifier + @"|\[[0-9]+\])+";
        private const string Test = @"!?\s*(?:" + Member + @"|\(\s*" + Member + @"\s*\))";
        private const string VoiceOperand = @"(?:mp\.(?:buf|file|wait)|void|[0-9]+)";
        private const string VoiceComparison = VoiceOperand + @"\s*(?:===|!==|==|!=|<=|>=|<|>)\s*" + VoiceOperand;
        private const string VoiceHistoryCall = """&'kag.se['+(mp.buf===void?0:mp.buf)+'].play(%[storage:\''+mp.file+'\'])'""";
        private static readonly Regex ReadOnlyTest = new(@"\A\s*" + Test + @"(?:\s*(?:&&|\|\|)\s*" + Test + @")*\s*\z", RegexOptions.CultureInvariant);
        private static readonly Regex Assignment = new(@"\A\s*(?<left>" + Member + @")\s*=\s*(?<right>" + Member + @"|true)\s*\z", RegexOptions.CultureInvariant);
        private static readonly Regex VoiceGuard = new(@"\A\s*" + VoiceComparison + @"(?:\s*&&\s*" + VoiceComparison + @")*\s*\z", RegexOptions.CultureInvariant);
        private static readonly Regex VoiceBufferAssignment = new(@"\A\s*mp\.buf\s*=\s*[0-9]+\s*\z", RegexOptions.CultureInvariant);
        private static readonly Regex RoleGuard = new(@"\A\s*" + IndexedMember + @"\s*(?:===|!==|==|!=)\s*(?:void|true|false)\s*\z", RegexOptions.CultureInvariant);
        private static readonly Regex RoleAssignment = new(@"\A\s*(?:mp|f)\." + Identifier + @"\s*=\s*(?:(?:mp|f)\." + Identifier + @"|void|[0-9]+)\s*\z", RegexOptions.CultureInvariant);
        private static readonly Regex RoleText = new(@"\A\s*f\." + Identifier + @"\s*\z", RegexOptions.CultureInvariant);
        private static readonly Regex MacroArgument = new(@"\A&mp\." + Identifier + @"\z", RegexOptions.CultureInvariant);
        private static readonly Regex MessageLayer = new(@"\Amessage[0-9]+\z", RegexOptions.CultureInvariant);
        private static readonly Regex GuardMember = new(@"\A(?<object>" + Identifier + @")\." + Identifier + @"\z", RegexOptions.CultureInvariant);
        private static readonly Regex LabelName = new(@"\A\*[A-Za-z0-9_.-]+\z", RegexOptions.CultureInvariant);
        private static readonly Regex LiteralHandlerWrite = new("""\btagHandlers\s*(?:\.\s*(?<tag>[A-Za-z_][A-Za-z0-9_]*)|\[\s*['"](?<tag>[A-Za-z_][A-Za-z0-9_]*)['"]\s*\])\s*=(?!=)""", RegexOptions.CultureInvariant);
        private static readonly Regex Tooltip = new("""\A(?<field>[A-Za-z_][A-Za-z0-9_]*\.hint)\s*=\s*"[^"\\`]*"\s*;\z""", RegexOptions.CultureInvariant);
        private static readonly Regex LoadedOnce = new("""\Atypeof\(\.?[A-Za-z_][A-Za-z0-9_.]*\)\s*!==?\s*['"]undefined['"]\z""", RegexOptions.CultureInvariant);
        private static readonly Regex HistoryReset = new(@"kag\.tagHandlers\.(?<saved>(?<tag>cm|er)_[A-Za-z0-9_]+)=kag\.tagHandlers\.\k<tag>;" +
            @"kag\.tagHandlers\.\k<tag>=function\(elm\)\{tagHandlers\.\k<saved>\(elm\);storeTag\('resethfont',elm\);return0;\}incontextofkag;", RegexOptions.CultureInvariant);
        private static readonly Regex HistoryStore = new(@"\Astorefunc:function\(e,curwidth\)\{varo=owner;if\(e\.hwidth!==void\)returntrue;" +
            @"varhi=newHistoryImageLayer\(o\.window,o\);hi\.setOptions\(e\);e\.hwidth=o\.verticalView\?hi\.height:hi\.width;invalidatehi;returntrue;\}incontextofthis\z", RegexOptions.CultureInvariant);
        private static readonly Regex HistoryDraw = new(@"\Adrawfunc:function\(e,x,y,t_x,t_y,dx,dy\)\{varo=owner;varhi=newHistoryImageLayer\(o\.window,o\);" +
            @"himages\.add\(hi\);hi\.setOptions\(e\);vari=\(e\.idx===void\)\?0:\+e\.idx;if\(o\.verticalView\)\{" +
            @"hi\.setPos\(x-\(o\.lineHeight\+hi\.width\)/2\+i,y\);returnhi\.height;\}else\{" +
            @"hi\.setPos\(x,y\+o\.rubyHeight\+o\.fontHeight-hi\.height\+i\);returnhi\.width;\}\}incontextofthis\z", RegexOptions.CultureInvariant);
        private readonly Dictionary<string, Edition> editions = new(Names);

        internal StructuralPageEnds(IEnumerable<(string Package, string Name, string Body)> scripts, CancellationToken token)
        {
            foreach (var package in scripts.GroupBy(script => script.Package, Names))
            {
                token.ThrowIfCancellationRequested();
                var sources = package.Select(script => new PageSource(Key(script.Name), script.Body)).ToArray();
                editions.Add(package.Key, new Edition(sources, token));
            }
        }

        internal Func<string, string?> ForPair(string sourcePackage, string patchPackage)
        {
            if (!editions.TryGetValue(sourcePackage, out var source) || !editions.TryGetValue(patchPackage, out var patch))
                return _ => null;

            var fingerprints = new Dictionary<string, string?>(Names);
            return tag =>
            {
                if (fingerprints.TryGetValue(tag, out var fingerprint)) return fingerprint;
                string? proof = source.Prove(tag);
                string? translated = proof == null ? null : patch.Prove(tag);
                if (proof != null && StringComparer.Ordinal.Equals(proof, translated))
                    fingerprint = $"{tag.ToLowerInvariant()}:sha256:{Hash(proof)}";
                return fingerprints[tag] = fingerprint;
            };
        }

        internal bool HasMacroBinding(string name) => editions.Values.Any(edition => edition.HasMacroBinding(name));

        internal Func<string, bool> RolesForPair(string sourcePackage, string patchPackage)
        {
            if (!editions.TryGetValue(sourcePackage, out var source) || !editions.TryGetValue(patchPackage, out var patch))
                return _ => false;
            return tag =>
            {
                string? proof = source.RoleProof(tag);
                return proof != null && StringComparer.Ordinal.Equals(proof, patch.RoleProof(tag));
            };
        }

        private static string Hash(string text) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
        private static bool LiteralPath(string text) => !text.Contains('`') && SafeLiteral(text);
        private static bool LiteralTag(string name) => name.Length is > 0 and <= 128 &&
            !name.Any(c => char.IsWhiteSpace(c) || char.IsControl(c) || "&%*|`[]".Contains(c));
        private static bool Args(Token command, params string[] expected) => !command.Data.Contains('`') && ExactArgs(command, expected);
        private static bool Integer(string text) => int.TryParse(text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out _);
        private static string Expression(string text) => string.Concat(text.Where(c => !char.IsWhiteSpace(c)));

        private sealed record PageSource(string Name, string Body);
        private sealed record Definition(PageSource Source, Token[] Commands);
        private sealed record HistoryGraphics(PageSource Source, string Fingerprint, HashSet<string> ResetHandlers);

        private sealed class Edition
        {
            private readonly Dictionary<string, Definition?> macros = new(Names);
            private readonly Dictionary<string, HashSet<PageSource>> handlerWrites = new(Names);
            private readonly Dictionary<string, string?> proofs = new(Names);
            private readonly Dictionary<string, string?> roleProofs = new(Names);
            private readonly HashSet<PageSource> loaded = [];
            private readonly PageSource[] sources;
            private bool unknownShadow;
            private HistoryGraphics? history;
            private bool checkedHistory;

            internal Edition(PageSource[] sources, CancellationToken token)
            {
                this.sources = sources;
                var starts = sources.Where(s => Names.Equals(Path.GetFileName(s.Name), "first.ks")).Take(2).ToArray();
                if (starts.Length == 1) FindStartupCalls(starts[0]);
                foreach (var source in sources)
                {
                    token.ThrowIfCancellationRequested();
                    if (source.Name.EndsWith(".ks", StringComparison.OrdinalIgnoreCase)) IndexMacros(source, token);
                    else if (source.Name.EndsWith(".tjs", StringComparison.OrdinalIgnoreCase)) IndexHandlers(source, source.Body);
                }
            }

            private PageSource? Resolve(string name)
            {
                if (!LiteralPath(name) || !name.EndsWith(".ks", StringComparison.OrdinalIgnoreCase)) return null;
                var key = Key(name);
                var matches = sources.Where(s => Names.Equals(key, key.Contains('/') ? s.Name : Path.GetFileName(s.Name))).Take(2).ToArray();
                return matches.Length == 1 ? matches[0] : null;
            }

            private void FindStartupCalls(PageSource first)
            {
                loaded.Add(first);
                using var reader = new StringReader(first.Body);
                bool initialLabel = true;
                while (reader.ReadLine() is { } raw)
                {
                    string line = raw.Trim();
                    if (line.Length == 0 || line.StartsWith(';')) continue;
                    if (initialLabel && line.StartsWith('*')) { initialLabel = false; continue; }
                    initialLabel = false;
                    var commands = Tokens(line).ToArray();
                    if (commands.Length != 1) return;
                    var command = commands[0];
                    if (command.Name == "loadplugin" && Args(command, "module") && LiteralPath(Value(command, "module"))) continue;
                    if (command.Name != "call" || !Args(command, "storage") || Resolve(Value(command, "storage")) is not { } next) return;
                    loaded.Add(next);
                }
            }

            private void IndexHandlers(PageSource file, string code)
            {
                if (code.TrimStart().StartsWith("//", StringComparison.Ordinal)) return;
                foreach (Match assignment in LiteralHandlerWrite.Matches(code))
                {
                    string tag = assignment.Groups["tag"].Value;
                    if (!handlerWrites.TryGetValue(tag, out var owners)) handlerWrites[tag] = owners = [];
                    owners.Add(file);
                }
            }

            private void Register(string name, Definition? definition)
            {
                if (macros.ContainsKey(name)) macros[name] = null;
                else macros.Add(name, definition);
            }

            private void IndexMacros(PageSource file, CancellationToken token)
            {
                using var reader = new StringReader(file.Body);
                string? macro = null;
                var body = new List<Token>();
                bool reached = true, valid = false, inCode = false;
                int depth = 0;
                while (reader.ReadLine() is { } raw)
                {
                    token.ThrowIfCancellationRequested();
                    string line = raw.Trim();
                    if (line.Length == 0 || line.StartsWith(';')) continue;
                    if (inCode)
                    {
                        if (line.Equals("[endscript]", StringComparison.OrdinalIgnoreCase) || line.Equals("@endscript", StringComparison.OrdinalIgnoreCase)) inCode = false;
                        else IndexHandlers(file, line);
                        continue;
                    }
                    if (line.StartsWith('*')) { if (macro != null) valid = false; continue; }
                    foreach (var command in Tokens(line))
                    {
                        if (command.Name == "iscript") { inCode = true; if (macro != null) valid = false; break; }
                        if (command.Name == "eval") IndexHandlers(file, Value(command, "exp"));
                        if (command.Name == "macro")
                        {
                            bool nested = macro != null;
                            if (nested) Register(macro!, null);
                            macro = Value(command, "name");
                            valid = !nested && reached && depth == 0 && Args(command, "name") && LiteralTag(macro);
                            if (!LiteralTag(macro)) unknownShadow = true;
                            body.Clear();
                            continue;
                        }
                        if (command.Name == "erasemacro")
                        {
                            string name = Value(command, "name");
                            if (!Args(command, "name") || !LiteralTag(name)) unknownShadow = true;
                            else Register(name, null);
                        }
                        if (command.Name == "renamemacro")
                        {
                            string from = Value(command, "from"), to = Value(command, "to");
                            if (!Args(command, "from", "to") || !LiteralTag(from) || !LiteralTag(to))
                            {
                                // A forwarded rename is an opaque command in its
                                // containing definition, rather than an active binding.
                                if (macro == null) unknownShadow = true;
                            }
                            else { Register(from, null); Register(to, null); }
                        }
                        if (macro != null)
                        {
                            if (command.Name == "endmacro")
                            {
                                if (LiteralTag(macro)) Register(macro, valid && Args(command) ? new Definition(file, body.ToArray()) : null);
                                macro = null;
                            }
                            else if (command.Name.Length > 0) body.Add(command);
                            else if (!string.IsNullOrWhiteSpace(command.Data) || command.Data.Length == 0) valid = false;
                            continue;
                        }
                        if (command.Name is "if" or "ignore") depth++;
                        if (command.Name is "endif" or "endignore") depth = Math.Max(0, depth - 1);
                        if (command.Name is "jump" or "call" or "s" || command.Name == "return" &&
                            (!Args(command, "cond") || !LoadedOnce.IsMatch(Value(command, "cond")))) reached = false;
                    }
                }
                if (macro != null && LiteralTag(macro)) Register(macro, null);
            }

            private Definition? ActiveMacro(string name) => !unknownShadow && macros.GetValueOrDefault(name) is { } definition &&
                loaded.Contains(definition.Source) && !handlerWrites.ContainsKey(name) ? definition : null;

            internal bool HasMacroBinding(string name) => unknownShadow || macros.ContainsKey(name);

            private bool Unshadowed(string name) => !HasMacroBinding(name) && !handlerWrites.ContainsKey(name);

            internal string? Prove(string tag)
            {
                if (proofs.TryGetValue(tag, out var prior)) return prior;
                string name = tag.ToLowerInvariant();
                string? proof = name switch
                {
                    "p" => Unshadowed("p") ? "native:p" : null,
                    "l" or "rl" => null,
                    _ => ProveWrapper(name)
                };
                return proofs[tag] = proof;
            }

            private string? ProveWrapper(string tag)
            {
                if (!Unshadowed("p") || ActiveMacro(tag) is not { } definition) return null;
                var signature = new List<string> { "macro:" + tag };
                bool page = false;
                foreach (var command in definition.Commands)
                {
                    if (!page && command.Name == "ws" && Unshadowed("ws") && TryWait(command, out var wait)) signature.Add(wait);
                    else if (!page && command.Name == "p" && Args(command)) { page = true; signature.Add("native:p"); }
                    else if (page && command.Name == "cm" && Args(command) && ProveReset("cm") is { } clear) signature.Add(clear);
                    else if (page && command.Name == "himage" && Unshadowed("himage") && ProveGraphic(command) is { } graphic) signature.Add(graphic);
                    else if (page && Args(command) && ActiveMacro(command.Name) is { } helper && ProveSaveLabel(helper) is { } save)
                        signature.Add(command.Name + ":" + save);
                    else return null;
                }
                return page ? string.Join('\n', signature) : null;
            }

            private static bool TryWait(Token command, out string proof)
            {
                proof = "";
                string buffer = Value(command, "buf"), condition = Value(command, "cond");
                if (!int.TryParse(buffer, NumberStyles.None, CultureInfo.InvariantCulture, out _) ||
                    !(Args(command, "buf") || Args(command, "buf", "cond") && ReadOnlyTest.IsMatch(condition))) return false;
                proof = $"native:ws\t{buffer}\t{Expression(condition)}";
                return true;
            }

            private string? ProveReset(string tag)
            {
                if (Unshadowed(tag)) return "native:" + tag;
                if (HasMacroBinding(tag) || GetHistory() is not { } provider || !provider.ResetHandlers.Contains(tag) ||
                    !handlerWrites.TryGetValue(tag, out var owners) || owners.Count != 1 || !owners.Contains(provider.Source)) return null;
                return $"history:{tag}:{provider.Fingerprint}";
            }

            private string? ProveGraphic(Token command)
            {
                string graphic = Value(command, "graphic"), index = Value(command, "idx");
                if (!Args(command, "graphic", "idx") || !LiteralPath(graphic) || !Integer(index) || GetHistory() is not { } provider) return null;
                return $"history:himage\t{graphic}\t{index}\t{provider.Fingerprint}";
            }

            private HistoryGraphics? GetHistory()
            {
                if (checkedHistory) return history;
                checkedHistory = true;
                var candidates = loaded.Where(file => file.Body.Contains("himage:", StringComparison.Ordinal)).Take(2).ToArray();
                if (candidates.Length != 1) return null;

                var source = candidates[0];
                var lines = source.Body.ReplaceLineEndings("\n").Split('\n');
                var dependencies = ReadHistoryImports(lines);
                if (dependencies == null) return null;

                var code = lines.Select(CodeLine).ToArray();
                var fields = new List<string>();
                for (int i = 0; i < code.Length; i++)
                {
                    if (code[i] != "himage:%[") continue;
                    var section = new StringBuilder();
                    int end = i + 1;
                    for (; end < code.Length && end - i < 24 && code[end] != "],"; end++) section.Append(code[end]);
                    if (end == code.Length || code[end] != "],") return null;
                    fields.Add(section.ToString());
                    i = end;
                }
                if (fields.Count != 2 || !HistoryStore.IsMatch(fields[0]) || !HistoryDraw.IsMatch(fields[1])) return null;

                // Register the known history-only callbacks. The provider and its
                // imports must match across editions, including the registration code.
                const string register = "vartagfuncs=keys(currentLine.tagFuncs);for(vari=tagfuncs.count-1;i>=0;i--){" +
                    "window.tagHandlers[tagfuncs[i]]=function(elm){if(!window.historyWriteEnabled)return0;addTag(elm);return0;}incontextofthis;}";
                string joined = string.Concat(code);
                if (!joined.Contains(register, StringComparison.Ordinal)) return null;
                var handlerCounts = LiteralHandlerWrite.Matches(source.Body).ToLookup(m => m.Groups["tag"].Value, Names);
                var resets = HistoryReset.Matches(joined).Select(m => m.Groups["tag"].Value)
                    .GroupBy(name => name, Names).Where(group => group.Count() == 1 && handlerCounts[group.Key].Count() == 1)
                    .Select(group => group.Key).ToHashSet(Names);
                string fingerprint = Hash(string.Join('\n', new[] { CanonicalHistory(lines) }.Concat(dependencies)));
                return history = new HistoryGraphics(source, fingerprint, resets);
            }

            private List<string>? ReadHistoryImports(string[] lines)
            {
                var dependencies = new List<string>();
                foreach (string raw in lines)
                {
                    string line = raw.Trim();
                    if (line.Length == 0 || line.StartsWith(';')) continue;
                    if (Tokens(line).ToArray() is not [var command]) return null;
                    if (command.Name == "iscript" && Args(command)) return dependencies;
                    if (command.Name == "return" && dependencies.Count == 0 && Args(command, "cond") && LoadedOnce.IsMatch(Value(command, "cond"))) continue;
                    string storage = Value(command, "storage");
                    if (command.Name != "call" || !Args(command, "storage") || Resolve(storage) is not { } imported) return null;
                    dependencies.Add(Key(storage).ToUpperInvariant() + ":" + Hash(imported.Body.ReplaceLineEndings("\n").TrimEnd()));
                }
                return null;
            }

            private static string CodeLine(string line)
            {
                int comment = line.IndexOf("//", StringComparison.Ordinal);
                return Expression(comment < 0 ? line : line[..comment]);
            }

            private static string CanonicalHistory(string[] lines) => string.Join('\n', lines.Select(raw =>
            {
                string line = raw.TrimEnd();
                var hint = Tooltip.Match(line.TrimStart());
                return hint.Success ? hint.Groups["field"].Value + "=<tooltip>;" : line;
            })).TrimEnd();

            internal string? RoleProof(string tag)
            {
                string name = tag.ToLowerInvariant();
                if (name is not ("speaker" or "name" or "voice")) return null;
                if (roleProofs.TryGetValue(name, out var known)) return known;
                string? proof = name == "voice" ? ProveVoice() : Unshadowed(name) ? "unbound:" + name : ProveRoleMacro(name, new(Names));
                return roleProofs[name] = proof;
            }

            // The structural caller permits only the literal file argument. A wait in
            // the wrapper is safe solely in a branch disabled by the absent wait argument.
            private string? ProveVoice()
            {
                if (!Unshadowed("playse") || ActiveMacro("voice") is not { } definition) return null;
                var brackets = new Stack<(bool OptionalWait, bool HasElse)>();
                bool plays = false, historyButton = false;
                foreach (var command in definition.Commands)
                {
                    if (command.Name is "if" or "elsif")
                    {
                        string guard = Value(command, "exp");
                        if (!Args(command, "exp") || !VoiceGuard.IsMatch(guard) ||
                            command.Name == "elsif" && (!brackets.TryPop(out var previous) || previous.HasElse)) return null;
                        string expression = Expression(guard);
                        brackets.Push((expression is "mp.wait!=void" or "mp.wait!==void", false));
                    }
                    else if (command.Name is "else" or "endif")
                    {
                        if (!Args(command) || !brackets.TryPop(out var previous) || command.Name == "else" && previous.HasElse) return null;
                        if (command.Name == "else") brackets.Push((false, true));
                    }
                    else if (command.Name == "playse")
                    {
                        if (plays || brackets.Count != 0 || Value(command, "storage") != "%file" ||
                            !(Args(command, "storage") || Args(command, "storage", "buf") && Value(command, "buf") == "%buf|0")) return null;
                        plays = true;
                    }
                    else if (command.Name == "hbutton")
                    {
                        if (historyButton || !Unshadowed("hbutton") || !Args(command, "exp", "graphic") ||
                            !LiteralPath(Value(command, "graphic")) || Expression(Value(command, "exp")) != VoiceHistoryCall) return null;
                        historyButton = true;
                    }
                    else if (!Unshadowed(command.Name) || !SafeVoiceCommand(command, brackets.Any(branch => branch.OptionalWait))) return null;
                }
                return plays && brackets.Count == 0 ? Hash(string.Join('\n', definition.Commands.Select(c => c.Name + "\t" + c.Data))) : null;
            }

            private static bool SafeVoiceCommand(Token command, bool optionalWait) => command.Name switch
            {
                "eval" => Args(command, "exp") && VoiceBufferAssignment.IsMatch(Value(command, "exp")),
                "stopse" => Args(command, "buf") && int.TryParse(Value(command, "buf"), NumberStyles.None, CultureInfo.InvariantCulture, out _),
                "ws" => optionalWait && Args(command, "buf", "canskip") && Value(command, "buf") == "%buf|0" &&
                    Value(command, "canskip") == "%canskip|true",
                _ => false
            };

            private string? ProveRoleMacro(string tag, HashSet<string> path)
            {
                if (path.Count >= 8 || ActiveMacro(tag) is not { } definition || !path.Add(tag)) return null;
                try
                {
                    var signature = new List<string> { "role:" + tag };
                    var brackets = new Stack<bool>();
                    foreach (var command in definition.Commands)
                    {
                        if (command.Name is "if" or "elsif")
                        {
                            if (!Args(command, "exp") || !RoleGuard.IsMatch(Value(command, "exp")) ||
                                command.Name == "elsif" && (!brackets.TryPeek(out bool hadElse) || hadElse)) return null;
                            if (command.Name == "if") brackets.Push(false);
                        }
                        else if (command.Name is "else" or "endif")
                        {
                            if (!Args(command) || !brackets.TryPop(out bool hadElse) || command.Name == "else" && hadElse) return null;
                            if (command.Name == "else") brackets.Push(true);
                        }
                        else if (command.Name == "er")
                        {
                            if (!Args(command) || ProveReset("er") is not { } reset) return null;
                            signature.Add(reset);
                        }
                        else if (command.Name is "jump" or "call" or "return" or "link" or "endlink" or "button" or
                            "p" or "pl" or "l" or "rl" or "s" or "wait" or "ws" or "cm") return null;
                        else if (!Unshadowed(command.Name) || !SafeRoleCommand(command))
                        {
                            if (!Args(command) || ProveRoleMacro(command.Name, path) is not { } nested) return null;
                            signature.Add(nested);
                        }
                        signature.Add(command.Name + "\t" + command.Data);
                    }
                    return brackets.Count == 0 ? Hash(string.Join('\n', signature)) : null;
                }
                finally { path.Remove(tag); }
            }

            private static bool SafeRoleCommand(Token command)
            {
                return command.Name switch
                {
                    "eval" => Args(command, "exp") && RoleAssignment.IsMatch(Value(command, "exp")),
                    "emb" => Args(command, "exp") && RoleText.IsMatch(Value(command, "exp")),
                    "current" => Args(command, "layer", "page") && RoleLayer(command),
                    "position" or "layopt" => Args(command, "layer", "page", "visible") && RoleLayer(command) &&
                        Value(command, "visible") is "true" or "false",
                    "style" => Args(command, "align") && Value(command, "align") is "left" or "center" or "right",
                    "delay" => Args(command, "speed") && Value(command, "speed") is "nowait" or "user",
                    "trans" => Args(command, "method", "time") && Value(command, "method") == "crossfade" &&
                        (Integer(Value(command, "time")) || MacroArgument.IsMatch(Value(command, "time"))),
                    "backlay" or "stoptrans" or "wt" => Args(command),
                    _ => false
                };
            }

            private static bool RoleLayer(Token command) => MessageLayer.IsMatch(Value(command, "layer")) &&
                Value(command, "page") is "fore" or "back";

            private string? ProveSaveLabel(Definition helper)
            {
                if (helper.Commands is not [var guard, var save, var enable, var call, var restore, var end] ||
                    guard.Name != "if" || !Args(guard, "exp") || end.Name != "endif" || !Args(end) ||
                    call.Name != "call" || !Args(call, "storage", "target")) return null;
                var state = GuardMember.Match(Value(guard, "exp").Trim());
                if (!state.Success) return null;
                var backup = ReadAssignment(save);
                var on = ReadAssignment(enable);
                var reset = ReadAssignment(restore);
                if (backup is not { } first || on is not { } second || reset is not { } last ||
                    !first.Left.StartsWith("mp.", StringComparison.Ordinal) ||
                    !first.Right.StartsWith(state.Groups["object"].Value + ".", StringComparison.Ordinal) ||
                    second != (first.Right, "true") || last != (first.Right, first.Left)) return null;
                string target = Value(call, "target");
                if (!LabelName.IsMatch(target) || Resolve(Value(call, "storage")) != helper.Source || !ReturnOnly(helper.Source, target)) return null;
                string dependency = Key(Value(call, "storage")).ToUpperInvariant() + ":" +
                    Hash(helper.Source.Body.ReplaceLineEndings("\n").TrimEnd());
                return $"{state.Value}\t{first.Left}\t{first.Right}\t{target}\treturn\t{dependency}";
            }

            private static (string Left, string Right)? ReadAssignment(Token command)
            {
                if (command.Name != "eval" || !Args(command, "exp")) return null;
                var match = Assignment.Match(Value(command, "exp"));
                return match.Success ? (match.Groups["left"].Value, match.Groups["right"].Value) : null;
            }

            private static bool ReturnOnly(PageSource source, string label)
            {
                using var reader = new StringReader(source.Body);
                bool inside = false, found = false, returned = false;
                while (reader.ReadLine() is { } raw)
                {
                    string line = raw.Trim();
                    if (line.Length == 0 || line.StartsWith(';')) continue;
                    if (line.StartsWith('*'))
                    {
                        inside = StringComparer.Ordinal.Equals(line.Split('|', 2)[0].TrimEnd(), label);
                        if (inside && found) return false;
                        found |= inside;
                    }
                    else if (inside)
                    {
                        if (returned || Tokens(line).ToArray() is not [{ Name: "return" } command] || !Args(command)) return false;
                        returned = true;
                    }
                }
                return found && returned;
            }
        }
    }
}
