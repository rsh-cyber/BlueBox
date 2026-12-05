namespace BlueBox.Core;

internal static partial class RenpyScenario
{
    internal static void Read(StaticScenarioContext context) => new Reader(context).Read();

    private static string? FolderLanguage(string member)
    {
        int boundary = member.StartsWith("tl/", StringComparison.OrdinalIgnoreCase) ? member.IndexOf('/', 3) : -1;
        return boundary >= 0 ? member[3..boundary] : null;
    }

    private sealed record Script(StaticScenarioSource Source, List<Statement> Lines, RenpyCompiledScripts.Scenario? Compiled = null)
    {
        internal string? Language { get; } = FolderLanguage(Source.Member);
    }
    private sealed record Declaration<T>(Script Script, Statement Statement, T Value);
    private sealed record Section(string Name, string Evidence, string? Language = null, string? TranslationId = null,
        bool SingleSay = false, string? IdEvidence = null, string? AlternateId = null);
    private sealed record Voice(Statement Statement, string Path);
    private sealed record Say(string Text, string Speaker, string Kind, string? ExplicitId, bool HasTransition,
        string? SpeakerToken = null, string? SpeakerEvidence = null, string? SpeakerStatus = null, string? DeclaredSpeaker = null);
    private sealed record Fragment(Script Script, Statement Statement, Section Section, Say Say, Voice? Voice, int? Choice = null);

    private sealed partial class Reader(StaticScenarioContext context)
    {
        private readonly List<Script> scripts = [];
        private readonly List<Fragment> fragments = [];
        private readonly HashSet<string> pending = new(StringComparer.Ordinal);
        private readonly Dictionary<string, Declaration<Character>?> characters = new(StringComparer.Ordinal);
        private readonly Dictionary<string, Declaration<string>?> images = new(StringComparer.Ordinal);
        private readonly Dictionary<string, Declaration<Character>> characterImages = new(StringComparer.Ordinal);
        private readonly Dictionary<string, int> assignments = new(StringComparer.Ordinal);
        private readonly Dictionary<string, int> explicitIds = new(StringComparer.Ordinal);
        private readonly Dictionary<(string Language, string Id), int> translateIds = [];
        private bool incompleteSources;
        private bool customVoiceFilenames;
        private bool hasCompiledSources;

        internal void Read()
        {
            incompleteSources = context.UnavailableMembers.Count != 0;
            foreach (var source in context.Sources)
            {
                context.Token.ThrowIfCancellationRequested();
                try
                {
                    if (StaticScenarioFiles.IsRenpyCompiled(source.Member))
                    {
                        var compiled = RenpyCompiledScripts.ReadScenario(source.Data, context.Token);
                        scripts.Add(new(source, [], compiled));
                        context.Parsed(source, evidence: compiled.Evidence);
                        if (compiled.Retried) Pending("静态转换槽无法读取，已按原始槽记录已核验语句。");
                    }
                    else
                    {
                        scripts.Add(new(source, Lex(source.Data, context.Token)));
                        context.Parsed(source);
                    }
                }
                catch (Exception error) when (error is InvalidDataException or System.Text.DecoderFallbackException)
                {
                    incompleteSources = true;
                    context.Reject(source, error is InvalidDataException ? error.Message : "Ren'Py 脚本不符合 UTF-8 编码。");
                }
            }

            hasCompiledSources = scripts.Any(script => script.Compiled != null);
            foreach (var script in scripts)
            {
                if (script.Compiled is not null) GatherCompiledDeclarations(script);
                else
                {
                    GatherAssignments(script);
                    GatherDeclarations(script, 0, script.Lines.Count);
                    GatherIdentifiers(script);
                }
            }
            if (incompleteSources)
                Pending("脚本来源或边界不完整，符号声明、逐句语音与双来源译文待核。");
            if (!incompleteSources && !assignments.ContainsKey("Character") && !characters.ContainsKey("Character"))
            {
                foreach (var (name, declaration) in characters)
                    if (!assignments.ContainsKey(name) && declaration?.Value.ImageTag is { } tag)
                        characterImages.TryAdd(tag, declaration);
            }

            foreach (var script in scripts)
            {
                if (script.Compiled != null) ReadCompiled(script);
                else ReadOuterBlock(script, 0, script.Lines.Count, initializing: false);
            }
            WriteFragments();
        }

        private void Pending(string issue)
        {
            if (pending.Add(issue)) context.Pending("Ren'Py：" + issue);
        }

        private void GatherIdentifiers(Script script)
        {
            for (int index = 0; index < script.Lines.Count;)
            {
                context.Token.ThrowIfCancellationRequested();
                var line = script.Lines[index];
                var words = line.Tokens;
                if (words[0].Is("translate"))
                {
                    if (words.Length >= 3 && IsName(words[1]) && IsImageComponent(words[2]))
                    {
                        var key = (words[1].Value, words[2].Value);
                        translateIds[key] = translateIds.GetValueOrDefault(key) + 1;
                    }
                    index = line.End;
                }
                else if (IsPythonHeader(line) || IsScreen(line)) index = line.End;
                else
                {
                    // Any visible ID in a possibly translatable statement reserves the ID, even if the say is unsupported.
                    if (script.Language is null && words.Any(IsLiteral))
                        for (int part = 1; part + 1 < words.Length; part++)
                            if (words[part].Is("id") && IsName(words[part + 1]))
                            {
                                string id = words[part + 1].Value;
                                explicitIds[id] = explicitIds.GetValueOrDefault(id) + 1;
                            }
                    index++;
                }
            }
        }

        private void GatherAssignments(Script script)
        {
            for (int index = 0; index < script.Lines.Count; index++)
            {
                context.Token.ThrowIfCancellationRequested();
                var statement = script.Lines[index];
                if (statement.Tokens[0].Is("$")) RecordAssignment(statement.Tokens, 1);
                if (!statement.HasBlock || !IsPythonHeader(statement)) continue;
                for (int body = index + 1; body < statement.End; body++)
                    RecordAssignment(script.Lines[body].Tokens, 0);
                index = statement.End - 1;
            }
        }

        private static bool IsPythonHeader(Statement statement) => statement.EndsWithColon &&
            (statement.Tokens[0].Is("python") ||
             statement.Tokens[0].Is("init") && statement.Tokens.Any(word => word.Is("python")) ||
             statement.Tokens[0].Is("translate") && statement.Tokens.Length >= 4 && statement.Tokens[2].Is("python"));

        private void RecordAssignment(Lexeme[] words, int index)
        {
            if (index >= words.Length || !IsName(words[index])) return;
            if (words[index].Is("store") && index + 2 < words.Length && words[index + 1].Is(".") && IsName(words[index + 2]))
                index += 2;
            string name = words[index].Value;
            if (index + 2 < words.Length && words[index].Is("config") && words[index + 1].Is(".") && words[index + 2].Is("voice_filename_format"))
                customVoiceFilenames = true;
            // Only visible assignments invalidate static declarations. Python is never executed.
            for (int cursor = index + 1; cursor < words.Length; cursor++)
            {
                if (words[cursor].Is("(")) return;
                if (words[cursor].Is("="))
                {
                    assignments[name] = assignments.GetValueOrDefault(name) + 1;
                    return;
                }
            }
        }

        private void GatherDeclarations(Script script, int start, int end)
        {
            for (int index = start; index < end;)
            {
                context.Token.ThrowIfCancellationRequested();
                var statement = script.Lines[index];
                var words = statement.Tokens;
                if (IsStaticInit(statement)) GatherDeclarations(script, index + 1, statement.End);
                else if (words[0].Is("define") || words[0].Is("default")) GatherCharacter(script, statement);
                else if (words[0].Is("image")) GatherImage(script, statement);
                index = statement.End;
            }
        }

        private static bool IsStaticInit(Statement statement)
        {
            if (!statement.HasBlock || !statement.Tokens[0].Is("init") || !statement.EndsWithColon) return false;
            int cursor = 1;
            return statement.Tokens.Length == 2 || TryNumber(statement.Tokens, ref cursor, integer: true) && cursor == statement.Tokens.Length - 1;
        }

        private void GatherCharacter(Script script, Statement statement)
        {
            var words = statement.Tokens;
            int index = 1;
            if (words[0].Is("define") && index < words.Length && !IsName(words[index]))
                _ = TryNumber(words, ref index, integer: true);
            if (index >= words.Length || !IsName(words[index])) return;
            string name = words[index].Value;
            if (index + 2 < words.Length && name == "config" && words[index + 1].Is(".") && words[index + 2].Is("voice_filename_format"))
                customVoiceFilenames = true;
            if (index + 1 >= words.Length || !words[index + 1].Is("=")) return;
            if (hasCompiledSources && script.Language is null)
                AddCompiledDefinition(name, ReadStaticValue(words.AsSpan(index + 2)), script, statement.Number);
            Character? value = words[0].Is("define") && !statement.HasBlock && script.Language is null
                ? ReadCharacter(words, index + 2) : null;
            var declaration = value is null ? null : new Declaration<Character>(script, statement, value);
            if (!characters.TryAdd(name, declaration)) characters[name] = null;
        }

        private void GatherImage(Script script, Statement statement)
        {
            var words = statement.Tokens;
            int index = 1;
            while (index < words.Length && IsImageNameComponent(words[index])) index++;
            if (index <= 1 || index == words.Length || !(words[index].Is("=") || words[index].Is(":"))) return;
            string name = ImageName(words, 1, index);
            Declaration<string>? declaration = null;
            if (!statement.HasBlock && index + 2 == words.Length && words[index].Is("=") && script.Language is null &&
                TryPath(words[index + 1], out string path))
                declaration = new(script, statement, path);
            if (!images.TryAdd(name, declaration)) images[name] = null;
        }

        private void ReadOuterBlock(Script script, int start, int end, bool initializing)
        {
            for (int index = start; index < end;)
            {
                context.Token.ThrowIfCancellationRequested();
                var statement = script.Lines[index];
                var words = statement.Tokens;
                if (IsStaticInit(statement))
                    ReadOuterBlock(script, index + 1, statement.End, initializing: true);
                else if (IsScreen(statement) && script.Language is null)
                    ReadScreen(script, index + 1, statement.End, words[1].Value);
                else if (!initializing && TryStorySection(script, index, out var section))
                    ReadStory(script, index + 1, statement.End, section);
                else if (IsPythonHeader(statement) && !ReadGallery(script, index))
                    Pending("Python 或自定义对象块已跳过，动态结果待核。");
                else if (words[0].Is("translate") && (words.Length < 3 || !words[2].Is("strings")))
                    Pending("语言目录、翻译样式或翻译块结构不在已核验范围内。");
                index = statement.End;
            }
        }

        private static bool IsScreen(Statement statement)
        {
            var words = statement.Tokens;
            return statement.HasBlock && words.Length >= 3 && words[0].Is("screen") && IsName(words[1]) && statement.EndsWithColon &&
                (words.Length == 3 || words[2].Is("(") && MatchingClose(words, 2) == words.Length - 2);
        }

        private bool TryStorySection(Script script, int index, out Section section)
        {
            section = null!;
            var statement = script.Lines[index];
            var words = statement.Tokens;
            if (!statement.HasBlock || !statement.EndsWithColon || words.Length < 3 || !IsName(words[1])) return false;
            string? folderLanguage = script.Language;
            if (words[0].Is("label") && folderLanguage is null && (words.Length == 3 ||
                words.Length == 5 && words[2].Is("(") && words[3].Is(")")))
            {
                string name = words[1].Value;
                section = new(name, $"Ren'Py label {name} · 第 {statement.Number} 行");
                return true;
            }
            if (!words[0].Is("translate") || words.Length != 4 || words[1].Is("None") ||
                !IsImageComponent(words[2]) || words[2].Value is "strings" or "python" or "style" ||
                folderLanguage is not null && folderLanguage != words[1].Value) return false;
            string language = words[1].Value;
            string id = words[2].Value;
            section = new($"{language} · {id}", $"Ren'Py translate {language} {id} · 第 {statement.Number} 行", language, id,
                SingleSay: statement.End == index + 2);
            return true;
        }

        private void ReadStory(Script script, int start, int end, Section section)
        {
            Voice? previousVoice = null;
            for (int index = start; index < end;)
            {
                context.Token.ThrowIfCancellationRequested();
                var statement = script.Lines[index];
                var words = statement.Tokens;
                if (!statement.HasBlock && ReadSay(words) is { } say)
                {
                    if (previousVoice is not null && (say.HasTransition || say.Kind == "script-text"))
                    {
                        UseVoice(script, previousVoice, null);
                        previousVoice = null;
                    }
                    fragments.Add(new(script, statement, section, say, previousVoice));
                    previousVoice = null;
                    index = statement.End;
                    continue;
                }
                if (previousVoice is not null) UseVoice(script, previousVoice, null);
                previousVoice = null;

                if (words[0].Is("voice"))
                {
                    if (section.Language is null && !incompleteSources && !customVoiceFilenames && !statement.HasBlock &&
                        words.Length == 2 && TryPath(words[1], out string path))
                        previousVoice = new(statement, path);
                    else Pending("动态语音、非字面语音格式、延续语音和本地化音轨待核。");
                }
                else if (words[0].Is("scene") || words[0].Is("show"))
                {
                    if (section.Language is null) ReadImageCall(script, statement);
                    else Pending("翻译块中的本地化图像调用待核。");
                }
                else if (words[0].Is("play"))
                {
                    if (section.Language is not null) Pending("翻译块中的本地化音频调用待核。");
                    else if (TryPlay(statement, out string path, out string category))
                        Use(script, statement, path, category, "play " + words[1].Value);
                    else Pending("非字面音频路径、播放列表或其他音频频道待核。");
                }
                else if (IsStoryControl(statement))
                {
                    Pending("分支内的静态片段按源码归档，控制流和运行次序待核。");
                    ReadStory(script, index + 1, statement.End, section);
                }
                else if (words[0].Is("menu") && statement.HasBlock && statement.EndsWithColon)
                    ReadMenu(script, index + 1, statement.End, section);
                else if (statement.HasBlock || IsLiteral(words[0]) || words.Length > 1 && IsLiteral(words[1]) || words[0].Is("$"))
                    Pending("动态插值、非静态角色、Python 或未支持的说话语法待核。");

                index = statement.End;
            }
            if (previousVoice is not null) UseVoice(script, previousVoice, null);
        }

        private static bool IsStoryControl(Statement statement) => statement.HasBlock && statement.EndsWithColon &&
            (statement.Tokens.Length == 2 && statement.Tokens[0].Is("else") || statement.Tokens.Length >= 3 &&
                statement.Tokens[0].Value is "if" or "elif" or "while" && statement.Tokens[0].Kind == TokenKind.Word);

        private void ReadMenu(Script script, int start, int end, Section section)
        {
            Pending("菜单标题与选择项待核，静态选项正文按源码归档。");
            for (int index = start; index < end;)
            {
                var statement = script.Lines[index];
                var words = statement.Tokens;
                if (statement.HasBlock && IsLiteral(words[0]) && statement.EndsWithColon &&
                    (words.Length == 2 || words.Length >= 4 && words[1].Is("if")))
                    ReadStory(script, index + 1, statement.End, section);
                index = statement.End;
            }
        }

        private Say? ReadSay(Lexeme[] words)
        {
            int textIndex = words.Length >= 2 && IsLiteral(words[1]) && words[0].End < words[1].Start ? 1 : 0;
            if (!TryText(words[textIndex], python: false, out string text) || string.IsNullOrWhiteSpace(text)) return null;
            string speaker = "";
            bool knownSpeaker = true;
            if (textIndex == 1)
            {
                if (IsLiteral(words[0]))
                {
                    if (!TryText(words[0], python: false, out speaker)) return null;
                }
                else if (IsName(words[0]) && !StoryStatements.Contains(words[0].Value) && StaticCharacter(words[0].Value) is { } declaration)
                    speaker = declaration.Value.Name;
                else if (hasCompiledSources && IsName(words[0]) && !StoryStatements.Contains(words[0].Value) &&
                    ResolveCompiledSpeaker(words[0].Value) is { Status: "named" or "narrator" } resolved)
                    speaker = resolved.Name;
                else return null;
            }
            else if (StaticCharacter("narrator") is { } narrator) speaker = narrator.Value.Name;
            else knownSpeaker = !incompleteSources && !characters.ContainsKey("narrator") && !assignments.ContainsKey("narrator");

            string? explicitId = null;
            bool hasTransition = false;
            for (int cursor = textIndex + 1; cursor < words.Length; cursor += 2)
            {
                if (cursor + 1 >= words.Length || !IsName(words[cursor + 1]) || words[cursor - 1].End == words[cursor].Start)
                    return null;
                if (words[cursor].Is("id") && explicitId is null) explicitId = words[cursor + 1].Value;
                else if (words[cursor].Is("with") && !hasTransition) hasTransition = true;
                else return null;
            }
            if (!knownSpeaker) Pending("叙述者被动态或冲突声明覆盖，旁白保留原文，角色与语音待核。");
            string kind = !knownSpeaker ? "script-text" : speaker.Length == 0 ? "narration" : "dialogue";
            return new(text, speaker, kind, explicitId, hasTransition);
        }

        private Declaration<Character>? StaticCharacter(string name) => !incompleteSources &&
            !assignments.ContainsKey("Character") && !characters.ContainsKey("Character") && !assignments.ContainsKey(name)
            ? characters.GetValueOrDefault(name) : null;

        private void WriteFragments()
        {
            var originals = fragments.Where(row => row.Section.Language is null && row.Say.ExplicitId is { } id &&
                explicitIds.GetValueOrDefault(id) == 1).ToDictionary(row => row.Say.ExplicitId!, StringComparer.Ordinal);
            foreach (var original in fragments.Where(row => row.Section.Language == null && row.Say.ExplicitId != null &&
                row.Section.AlternateId != null && explicitIds.GetValueOrDefault(row.Section.AlternateId) == 1))
                originals.TryAdd(original.Section.AlternateId!, original);

            var stringGroups = compiledStrings.ToLookup(item => (item.Language, item.Old));
            var exactStrings = stringGroups.Where(group => !incompleteSources && group.Take(2).ToArray() is [{ Certain: true }])
                .Select(group => group.Single()).ToLookup(item => item.Old, StringComparer.Ordinal);
            var pairings = new Dictionary<Fragment, List<PatchReading>>();
            var pairedTranslations = new HashSet<Fragment>();
            var usedMenuStrings = new HashSet<CompiledString>();
            var candidates = new List<(Fragment Original, Fragment Translated)>();
            foreach (var translated in fragments.Where(row => row.Section.Language is not null))
            {
                context.Token.ThrowIfCancellationRequested();
                var section = translated.Section;
                string language = section.Language!;
                if (incompleteSources || !section.SingleSay || section.TranslationId is not { } id ||
                    translateIds.GetValueOrDefault((language, id)) != 1 ||
                    !originals.TryGetValue(id, out var original) || translated.Script == original.Script)
                {
                    Pending("未找到唯一显式 ID 或单句结构的译文按实际来源独立归档。");
                    continue;
                }
                candidates.Add((original, translated));
            }
            foreach (var group in candidates.GroupBy(pair => (pair.Original, pair.Translated.Section.Language)))
            {
                if (group.Take(2).ToArray() is not [(var original, var translated)])
                {
                    Pending("同一编译台词存在多个主要或备用翻译 ID，译文按实际来源独立归档。");
                    continue;
                }
                string id = translated.Section.TranslationId!;
                string language = translated.Section.Language!;
                if (!pairings.TryGetValue(original, out var readings)) pairings[original] = readings = [];
                string plainEvidence = $"Ren'Py say id {id} ↔ translate {language} {id}，唯一显式 ID 与单句译文";
                if (original.Script.Compiled == null && translated.Script.Compiled == null)
                    readings.Add(new(translated.Say.Text, translated.Say.Speaker, translated.Script.Source.Asset.Id,
                        ReadingLocation(translated), translated.Statement.Number, plainEvidence));
                else
                {
                    string originalId = original.Section.IdEvidence ?? $"say id {id} · {ReadingLocation(original)}";
                    string localizedId = translated.Section.IdEvidence ?? $"translate {language} {id} · {ReadingLocation(translated)}";
                    string evidence = $"Ren'Py 唯一单句 ID {id} · {original.Script.Source.Asset.Id} {originalId} ↔ {localizedId}";
                    readings.Add(CompiledReading(translated, evidence, exactStrings));
                }
                pairedTranslations.Add(translated);
            }

            foreach (var fragment in fragments)
            {
                context.Token.ThrowIfCancellationRequested();
                if (pairedTranslations.Contains(fragment)) continue;
                var row = context.AddLine(fragment.Script.Source, fragment.Say.Text, fragment.Say.Speaker, fragment.Statement.Offset,
                    fragment.Statement.Number, fragment.Section.Name, fragment.Section.Evidence, fragment.Say.Kind);
                if (fragment.Choice is { } option)
                {
                    row.Id += "." + option.ToString(System.Globalization.CultureInfo.InvariantCulture);
                    if (fragment.Section.Language is null && !incompleteSources)
                        foreach (var variant in exactStrings[fragment.Say.Text])
                        {
                            (row.PatchReadings ??= []).Add(StringReading(variant, "AST Menu 选项与 TranslateString.old 完全一致"));
                            usedMenuStrings.Add(variant);
                        }
                }
                if (fragment.Script.Compiled != null)
                {
                    row.SourceScope = fragment.Script.Compiled.Evidence + " · 解压 pickle";
                    row.RawText = fragment.Say.Text;
                    row.SpeakerBindingStatus = fragment.Say.SpeakerStatus;
                    row.SpeakerEvidence = fragment.Say.SpeakerEvidence;
                    row.SpeakerToken = fragment.Say.SpeakerToken;
                    row.DeclaredSpeaker = fragment.Say.DeclaredSpeaker;
                    if (fragment.Section.Language is { } locale)
                    {
                        row.PatchOnly = true;
                        row.OriginalLanguage = locale.Length > 0 ? locale : null;
                        row.PatchReadings = [CompiledReading(fragment, fragment.Section.Evidence + " · 对应原句待核", exactStrings)];
                    }
                }
                if (pairings.TryGetValue(fragment, out var readings)) row.PatchReadings = readings;
                if (!row.PatchOnly && row.PatchReadings is { } patches)
                    row.Translation = patches.FirstOrDefault(reading => IsChineseLocale(reading.Language))?.Text ?? "";
                if (fragment.Voice is { } voice) UseVoice(fragment.Script, voice, row);
            }
            foreach (var item in compiledStrings)
            {
                context.Token.ThrowIfCancellationRequested();
                if (usedMenuStrings.Contains(item)) continue;
                bool exact = !incompleteSources && item.Certain && stringGroups[(item.Language, item.Old)].Take(2).Count() == 1;
                string evidence = exact ? "AST TranslateString 显式 old/new" : "AST TranslateString 语言或 old 键待核";
                var reading = StringReading(item, evidence);
                var row = context.AddLine(item.Script.Source, exact ? item.Old : item.New, "", item.Node.Offset,
                    item.Node.Line, "界面文字与译名", reading.Evidence, "system-text");
                row.PatchOnly = !exact;
                row.SourceScope = item.Script.Compiled!.Evidence + " · 解压 pickle";
                row.PatchReadings = [reading];
                if (exact && IsChineseLocale(item.Language)) row.Translation = item.New;
            }
        }

        private static string ReadingLocation(Fragment row) => row.Script.Compiled is { } compiled
            ? $"{compiled.Evidence} · 第 {row.Statement.Number} 行 · 解压 pickle @0x{row.Statement.Offset:X}"
            : $"第 {row.Statement.Number} 行 @0x{row.Statement.Offset:X}";

        private static PatchReading CompiledReading(Fragment row, string evidence, ILookup<string, CompiledString> strings)
        {
            string? language = row.Section.Language is { Length: > 0 } locale ? locale : null;
            string speaker = row.Say.Speaker;
            if (language != null && speaker.Length > 0 && strings[speaker].SingleOrDefault(item => item.Language == language) is { } alias)
            {
                speaker = alias.New;
                evidence += $" · 译名来自 {alias.Script.Source.Asset.Id} {AstLocation(alias.Script, alias.Node)}";
            }
            return new(row.Say.Text, speaker, row.Script.Source.Asset.Id, ReadingLocation(row), row.Statement.Number, evidence)
                { Language = language };
        }

        private static PatchReading StringReading(CompiledString item, string evidence) =>
            new(item.New, "", item.Script.Source.Asset.Id, AstLocation(item.Script, item.Node), item.Node.NewStringLine,
                $"Ren'Py {evidence} · {item.Language} · {AstLocation(item.Script, item.Node)}") { Language = item.Language };

        private static bool IsChineseLocale(string? language) => language?.ToLowerInvariant() is
            "chinese" or "simplified_chinese" or "traditional_chinese" or "schinese" or "tchinese" or "chs" or "cht" or "zh" ||
            language?.StartsWith("zh_", StringComparison.OrdinalIgnoreCase) == true ||
            language?.StartsWith("zh-", StringComparison.OrdinalIgnoreCase) == true;

        private void UseVoice(Script script, Voice voice, DialogueLine? row)
        {
            if (row is null) Pending("未紧邻同一块内静态对白的字面语音仅记录资源用途。");
            Use(script, voice.Statement, voice.Path, "语音", "voice", row);
        }

        private void ReadImageCall(Script script, Statement statement)
        {
            var words = statement.Tokens;
            if (words.Length == 1 && words[0].Is("scene") || words.Length > 1 && words[0].Is("show") &&
                (words[1].Is("screen") || words[1].Is("layer"))) return;
            if (!TryImageCall(statement, out string name, out bool mainLayer) || !TryImage(name, out var declaration))
            {
                Pending("动态图像、隐式图像或无唯一字面定义的 scene/show 调用待核。");
                return;
            }
            string operation = words[0].Value + " " + name + " · " + DescribeImage(declaration);
            string category = words[0].Is("scene") && mainLayer ? "背景" : "场景图像";
            var support = new List<StaticScenarioSource> { declaration.Script.Source };
            string tag = name.Split(' ', 2)[0];
            if (words[0].Is("show") && characterImages.TryGetValue(tag, out var performer))
            {
                category = "立绘";
                operation += $" · Character(image={tag}) {performer.Script.Source.Asset.Id} 第 {performer.Statement.Number} 行";
                support.Add(performer.Script.Source);
            }
            Use(script, statement, declaration.Value, category, operation, support: support);
        }

        private bool TryImage(string name, out Declaration<string> value)
        {
            value = null!;
            if (incompleteSources || images.GetValueOrDefault(name) is not { } declaration) return false;
            value = declaration;
            return true;
        }

        private static string DescribeImage(Declaration<string> declaration) =>
            $"image 字面声明 {declaration.Script.Source.Asset.Id} 第 {declaration.Statement.Number} 行";

        private void ReadScreen(Script script, int first, int end, string name)
        {
            for (int index = first; index < end;)
            {
                context.Token.ThrowIfCancellationRequested();
                var statement = script.Lines[index];
                var words = statement.Tokens;
                if (words[0].Is("add"))
                {
                    if (!TryScreenAdd(statement, out string literal) ||
                        !UseDisplayable(script, statement, literal, "界面", $"screen {name} add"))
                        Pending("Screen 的动态或未核验 add 调用待核。");
                }
                else if (statement.HasBlock && statement.EndsWithColon && words[0].Kind == TokenKind.Word &&
                    words[0].Value is "vbox" or "hbox" or "fixed" or "window" or "frame" or "grid" or "side" or "if" or "elif" or "else" or "showif" or "for")
                    ReadScreen(script, index + 1, statement.End, name);
                else if (IsPythonHeader(statement) || words[0].Is("$"))
                    Pending("Screen 里的 Python 动态调用待核。");
                index = statement.End;
            }
        }

        private bool ReadGallery(Script script, int index)
        {
            var header = script.Lines[index];
            var words = header.Tokens;
            if (incompleteSources || script.Language is not null || characters.ContainsKey("Gallery") || assignments.ContainsKey("Gallery") ||
                !header.HasBlock || words.Length != 3 || !words[0].Is("init") || !words[1].Is("python")) return false;
            var constructor = script.Lines[index + 1];
            words = constructor.Tokens;
            if (constructor.HasBlock || words.Length != 5 || !IsName(words[0]) || !words[1].Is("=") ||
                !words[2].Is("Gallery") || !words[3].Is("(") || !words[4].Is(")")) return false;
            string receiver = words[0].Value;
            if (assignments.GetValueOrDefault(receiver) != 1 || characters.ContainsKey(receiver)) return false;

            var buttons = new HashSet<string>(StringComparer.Ordinal);
            string? activeButton = null;
            var calls = new List<(Statement Statement, string Method, string Button, string Literal)>();
            // Restrict recognition to a complete, straight-line Gallery declaration on one receiver.
            for (int child = index + 2; child < header.End; child++)
            {
                var statement = script.Lines[child];
                words = statement.Tokens;
                if (statement.HasBlock || words.Length != 6 || !words[0].Is(receiver) || !words[1].Is(".") ||
                    !words[3].Is("(") || !TryLiteral(words[4], python: true, out string literal) || !words[5].Is(")") ||
                    string.IsNullOrWhiteSpace(literal)) return false;
                if (words[2].Is("button") && buttons.Add(literal)) activeButton = literal;
                else if ((words[2].Is("image") || words[2].Is("unlock_image")) && activeButton is not null)
                    calls.Add((statement, words[2].Value, activeButton, literal));
                else return false;
            }
            foreach (var call in calls)
                if (!UseDisplayable(script, call.Statement, call.Literal, "CG", $"Gallery.{call.Method} 按钮 {call.Button}"))
                    Pending("画廊项目未能解析为唯一字面图像。");
            return calls.Count != 0;
        }

        private bool UseDisplayable(Script script, Statement statement, string literal, string category, string operation)
        {
            if (IsPath(literal)) Use(script, statement, literal, category, operation);
            else if (TryImage(literal, out var declaration))
                Use(script, statement, declaration.Value, category, operation + " · " + DescribeImage(declaration), support: [declaration.Script.Source]);
            else return false;
            return true;
        }

        private void Use(Script script, Statement statement, string path, string category, string operation, DialogueLine? row = null,
            IReadOnlyList<StaticScenarioSource>? support = null)
        {
            int sourceOffset = statement.Offset;
            if (script.Compiled is { } compiled)
            {
                sourceOffset = compiled.PayloadStart;
                operation += $" · {compiled.Evidence} · 解压 pickle @0x{statement.Offset:X}";
            }
            context.Use(script.Source, path, category, "Ren'Py " + operation, sourceOffset, row, support, statement.Number);
        }
    }
}
