using AstNode = BlueBox.Core.RenpyCompiledScripts.AstNode;

namespace BlueBox.Core;

internal static partial class RenpyScenario
{
    private sealed record CompiledString(Script Script, AstNode Node, string Old, string New, string Language, bool Certain);

    private sealed partial class Reader
    {
        private readonly List<CompiledString> compiledStrings = [];

        private void ReadCompiled(Script script)
        {
            string? language = script.Language is "None" ? null : script.Language;
            var section = new Section(script.Source.Member, script.Compiled!.Evidence, language);
            GatherLegacyIds(script);
            ReadCompiledBlock(script, script.Compiled.Nodes, section);
        }

        private void ReadCompiledBlock(Script script, IReadOnlyList<AstNode> nodes, Section section, Voice? previousVoice = null,
            Dictionary<string, CompiledDefinition>? immediate = null)
        {
            immediate ??= new(StringComparer.Ordinal);
            foreach (var node in nodes)
            {
                context.Token.ThrowIfCancellationRequested();
                if (node.Kind is "Say" or "TranslateSay")
                {
                    var lineSection = node.Kind == "TranslateSay" ? TranslationSection(script, node, section, single: true) : section;
                    string? id = null;
                    if (lineSection.Language == null)
                    {
                        if (lineSection.SingleSay) id = lineSection.TranslationId;
                        else if (lineSection.IdEvidence == null) id = TranslationId(node, "identifier");
                    }
                    if (id == null && lineSection.Language == null && lineSection.TranslationId == null && legacyIds.TryGetValue(node, out string? legacy))
                    {
                        id = legacy;
                        lineSection = lineSection with { IdEvidence = $"AST 5003000 规范语句 MD5 {id} · {AstLocation(script, node)}" };
                    }
                    if (id != null && node.Kind == "Say" && lineSection.TranslationId == null) ReserveOriginal(id);
                    if (ReadCompiledSay(node, id, lineSection.Language == null ? immediate : null) is { } say)
                    {
                        if (previousVoice != null && (lineSection.Language != null || say.HasTransition || say.Kind == "script-text"))
                        {
                            UseVoice(script, previousVoice, null);
                            previousVoice = null;
                        }
                        string evidence = $"{lineSection.Evidence} · {node.Kind} {AstLocation(script, node)}";
                        fragments.Add(new(script, AstStatement(node), lineSection with { Evidence = evidence }, say, previousVoice));
                        if (say.HasTransition) immediate.Clear();
                        previousVoice = null;
                        continue;
                    }
                    Pending("编译台词的显示字段无可核验的文本。");
                }
                else if (node.Kind == "Translate")
                {
                    var unit = TranslationSection(script, node, section, IsSingleSay(node.Nodes));
                    if (previousVoice != null && !(unit is { Language: null, SingleSay: true } && node.Nodes[0].Kind == "Say"))
                    {
                        UseVoice(script, previousVoice, null);
                        previousVoice = null;
                    }
                    ReadCompiledBlock(script, node.Nodes, unit, previousVoice, unit.Language == null ? immediate : null);
                    previousVoice = null;
                    continue;
                }

                if (previousVoice != null) UseVoice(script, previousVoice, null);
                previousVoice = null;
                if (node.Kind is not ("Python" or "Pass" or "EndTranslate")) immediate.Clear();
                switch (node.Kind)
                {
                    case "Label":
                        string name = node.String("name") is { } label && IsStoreVariable(label) ? label : section.Name;
                        ReadCompiledBlock(script, node.Nodes, section with
                        {
                            Name = name, Evidence = $"Ren'Py AST Label {name} · {AstLocation(script, node)}"
                        });
                        break;
                    case "Init" or "While":
                        ReadCompiledBlock(script, node.Nodes, section);
                        break;
                    case "TranslateBlock" or "TranslateEarlyBlock":
                        ReadCompiledBlock(script, node.Nodes, TranslationSection(script, node, section, single: false));
                        break;
                    case "If" or "Menu":
                        Pending("编译 AST 分支按源码归档，运行条件与次序待核。");
                        ReadCompiledBranches(script, node, section);
                        break;
                    case "TranslateString":
                        if (node.String("language") is { } locale && IsName(locale) &&
                            node.String("old") is { } old && Displayable(old) && node.String("new") is { } updated && Displayable(updated))
                            compiledStrings.Add(new(script, node, old, updated, locale, script.Language == null || script.Language == locale));
                        break;
                    case "UserStatement":
                        previousVoice = ReadCompiledResource(script, node, section);
                        break;
                    case "Python":
                        if (section.Language == null) GatherImmediateName(script, node, immediate);
                        break;
                }
            }
            if (previousVoice != null) UseVoice(script, previousVoice, null);
        }

        private void ReadCompiledBranches(Script script, AstNode node, Section section)
        {
            for (int index = 0; index < node.Branches.Count; index++)
            {
                var branch = node.Branches[index];
                if (branch.Caption is { } caption && Displayable(caption))
                {
                    string evidence = $"{section.Evidence} · AST Menu 第 {index + 1} 项 · {AstLocation(script, node)}";
                    fragments.Add(new(script, AstStatement(node), section with { Evidence = evidence, SingleSay = false },
                        new(caption, "", "choice", null, false), null, index + 1));
                }
                if (branch.Nodes is { } children) ReadCompiledBlock(script, children, section);
            }
        }

        private Section TranslationSection(Script script, AstNode node, Section parent, bool single)
        {
            string? folder = script.Language is "None" ? null : script.Language;
            string? declared = node.String("language");
            bool primary = node.IsNull("language");
            bool localeValid = parent.IdEvidence == null && (primary ? folder == null && parent.Language == null :
                declared != null && IsName(declared) && (folder == null || folder == declared));
            string? id = TranslationId(node, "identifier");
            string? alternate = TranslationId(node, "alternate");
            if (id != null)
            {
                if (primary && localeValid)
                {
                    ReserveOriginal(id);
                    if (alternate != null && alternate != id) ReserveOriginal(alternate);
                }
                else if (declared != null && IsName(declared)) ReserveTranslation(declared, id);
            }
            string? language = primary && localeValid ? null : declared != null && IsName(declared) ? declared : folder ?? "";
            string label = language == null ? parent.Name : $"{(language.Length > 0 ? language : "语言待核")} · {id ?? parent.Name}";
            string proof = $"{node.Kind} identifier {id ?? "待核"} · {AstLocation(script, node)}";
            if (!localeValid) proof += " · AST 语言与目录待核";
            if (!localeValid) Pending("编译翻译的 AST 语言与挂载目录不一致或缺失。");
            return new(label, parent.Evidence + " · " + proof, language, id, single && localeValid && id != null, proof,
                primary && localeValid ? alternate : null);
        }

        private static bool IsSingleSay(IReadOnlyList<AstNode> block) => block.Count(node => node.Kind == "Say") == 1 &&
            block.All(node => node.Kind is "Say" or "UserStatement" or "Pass" or "Show" or "Hide" or "Scene" or "With");

        private void ReserveOriginal(string id) => explicitIds[id] = explicitIds.GetValueOrDefault(id) + 1;
        private void ReserveTranslation(string locale, string id)
        {
            var key = (locale, id);
            translateIds[key] = translateIds.GetValueOrDefault(key) + 1;
        }

        private Say? ReadCompiledSay(AstNode node, string? id, IReadOnlyDictionary<string, CompiledDefinition>? immediate)
        {
            if (node.String("what") is not { } text || !Displayable(text)) return null;
            string? who = node.Expression("who");
            var speaker = who is { Length: > 0 and <= 512 } && !who.Any(char.IsControl) ? ResolveCompiledSpeaker(who, immediate) :
                node.IsNull("who") ? new SpeakerResolution("", "narrator", "AST who = None") :
                new SpeakerResolution("", "missing", "AST who 字段缺失或无唯一静态值");
            string kind = speaker.Status switch { "named" => "dialogue", "narrator" => "narration", _ => "script-text" };
            if (kind == "script-text") Pending("部分编译台词的说话人由运行时表达式决定、缺少定义或存在冲突。");
            return new(text, speaker.Name, kind, id,
                !(node.IsAbsent("with_") || node.IsNull("with_")) || node.Flag("interact") == false,
                who is { Length: > 0 and <= 512 } && !who.Any(char.IsControl) ? who : null,
                speaker.Evidence, speaker.Status, speaker.Declared);
        }

        private Voice? ReadCompiledResource(Script script, AstNode node, Section section)
        {
            if (node.String("line") is not { } source || LexStoredSource(source, context.Token) is not [{ HasBlock: false } statement]) return null;
            if (statement.Tokens[0].Is("voice"))
            {
                if (section.Language == null && !incompleteSources && !customVoiceFilenames &&
                    statement.Tokens is [_, var path] && TryPath(path, out string voicePath))
                    return new(AstStatement(node), voicePath);
                Pending("编译 AST 中的动态、本地化或非相邻语音引用待核。");
            }
            if (statement.Tokens[0].Is("play") && section.Language == null)
            {
                if (TryPlay(statement, out string audioPath, out string category))
                    Use(script, AstStatement(node), audioPath, category, "UserStatement play " + statement.Tokens[1].Value);
                else Pending("编译 AST 中的非字面音频路径、播放列表或其他音频频道待核。");
            }
            return null;
        }

        private static Statement AstStatement(AstNode node) => new(0, node.Offset, node.Line, []);
        private static string? TranslationId(AstNode node, string field) =>
            node.String(field) is { Length: > 0 and <= 256 } id && IsImageComponent(id) ? id : null;
        private static bool Displayable(string text) => !string.IsNullOrWhiteSpace(text) && !text.Contains('\0');

        private static string AstLocation(Script script, AstNode node) =>
            $"{script.Compiled!.Evidence} · {node.Filename ?? script.Source.Member} 第 {node.Line} 行 · 解压 pickle @0x{node.Offset:X}";
    }
}
