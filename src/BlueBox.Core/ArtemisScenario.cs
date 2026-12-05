using System.Globalization;
using System.Text;

namespace BlueBox.Core;

internal static partial class ArtemisScenario
{
    private sealed record Block(string Name, LuaTable Commands, LuaValue? Text, bool Guarded = false);
    private sealed record Message(string Text, string Speaker, string? Identity, Position At, LuaValue? Voice);
    private sealed record Media(string Path, string Category, string Operation, Position At);

    internal static void Read(StaticScenarioContext context)
    {
        foreach (var source in context.Sources)
        {
            context.Token.ThrowIfCancellationRequested();
            List<Block> blocks;
            try { blocks = Blocks(Parse(source.Data, context.Token), context.Token); }
            catch (Exception error) when (error is InvalidDataException or DecoderFallbackException or EncoderFallbackException)
            {
                context.Reject(source, error.Message);
                continue;
            }
            foreach (var block in blocks)
            {
                context.Token.ThrowIfCancellationRequested();
                ReadBlock(context, source, block);
            }
            context.Parsed(source);
        }
    }

    private static List<Block> Blocks(LuaTable root, CancellationToken token)
    {
        if (root["label"] is { IsNil: false, Table: null } label)
            throw Bad(label.At, "label 不是静态标号表");
        LuaTable? labels = root["label"]?.Table;
        if (root["text"] is { } oldText)
        {
            if (labels?["top"] != null || oldText.Table == null)
                throw Bad(oldText.At, "无法确定编号文本表布局");
            return NumberedBlocks(root, oldText.Table, token);
        }

        var blocks = new Dictionary<string, Block>(StringComparer.Ordinal);
        foreach (var field in root.Fields)
        {
            token.ThrowIfCancellationRequested();
            if (field.Key.Name == "label") continue;
            string name = BlockName(field.Key);
            if (field.Value.Table is not { } table || !IsSectionName(name) ||
                (labels == null && field.Key.Name != null && !IsUnlabelledBlock(name)) ||
                !blocks.TryAdd(name, new(name, table, table["text"])))
                throw Bad(field.Value.At, "无法确定静态剧本块");
        }
        if (blocks.Count == 0) throw Bad(root.At, "缺少 Artemis 剧本块");

        // In the labelled layout, entry labels and linknext identify the script blocks to read.
        var starts = new List<string>();
        if (labels != null)
        {
            if (labels["top"] is not { } top) throw Bad(labels.At, "标号表缺少 top 入口");
            starts.Add(LabelTarget(top));
            foreach (var field in labels.Fields.Where(field => field.Key.Name != "top"))
                starts.Add(LabelTarget(field.Value));
        }
        else starts.AddRange(blocks.Keys);

        var result = new List<Block>();
        var visited = new HashSet<string>(StringComparer.Ordinal);
        var successors = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (string start in starts)
        {
            if (visited.Contains(start)) continue;
            var chain = new HashSet<string>(StringComparer.Ordinal);
            for (string? name = start; name != null;)
            {
                token.ThrowIfCancellationRequested();
                if (!blocks.TryGetValue(name, out var block)) throw Bad(root.At, $"块链接找不到目标 {name}");
                if (!chain.Add(name)) throw Bad(block.Commands.At, $"块链接形成循环 {name}");
                if (!visited.Add(name)) break;
                result.Add(block);
                LuaValue? next = block.Commands["linknext"];
                string? target = next == null || next.IsNil || next.Text == "" ? null :
                    LinkTarget(next) ?? throw Bad(next.At, "linknext 不含静态块名");
                if (target != null) successors.Add(name, target);
                name = target;
            }
        }

        // The literal table does not prove how a control scope resumes in later blocks.
        var guarded = new HashSet<string>(StringComparer.Ordinal);
        foreach (var block in result.Where(block => OpensControlScope(block.Commands)))
        {
            string name = block.Name;
            while (successors.TryGetValue(name, out string? successor) && guarded.Add(successor))
            {
                token.ThrowIfCancellationRequested();
                name = successor;
            }
        }
        for (int i = 0; i < result.Count; i++)
            if (guarded.Contains(result[i].Name)) result[i] = result[i] with { Guarded = true };
        return result;
    }

    private static List<Block> NumberedBlocks(LuaTable root, LuaTable text, CancellationToken token)
    {
        // Older AST uses one numbered text slot per direct text or select opcode.
        LuaValue[] records = Sequence(text) ?? throw Bad(text.At, "旧式文本记录编号不连续");
        if (records.Length != text.Fields.Count) throw Bad(text.At, "旧式文本表含非编号字段");
        int recordIndex = 0, blockIndex = 0;
        bool guarded = false;
        var blocks = new List<Block>();
        foreach (var field in root.Fields)
        {
            token.ThrowIfCancellationRequested();
            if (field.Key.Name is "text" or "label") continue;
            if (field.Key.Name != null || field.Key.Index != ++blockIndex ||
                field.Value.Table is not { } block || block["text"] != null)
                throw Bad(field.Value.At, "旧式剧本块编号或布局不确定");
            var commands = Sequence(block) ?? throw Bad(block.At, "旧式剧本命令编号不连续");
            var display = commands.Select(command => command.Table?[1]?.Text)
                .Where(tag => tag is "text" or "select").Take(2).ToArray();
            LuaValue? record = null;
            if (display.Length > 0)
            {
                if (display is not [var tag] || recordIndex == records.Length ||
                    records[recordIndex++].Table is not { } slot ||
                    (tag == "select") != (slot["select"]?.Table != null))
                    throw Bad(block.At, "旧式文本记录无法唯一对应显示命令");
                if (tag == "text") record = records[recordIndex - 1];
            }
            blocks.Add(new(BlockName(field.Key), block, record, guarded));
            guarded |= OpensControlScope(block);
        }
        if (blocks.Count == 0 || recordIndex != records.Length)
            throw Bad(root.At, "旧式文本记录数与显示块不一致");
        return blocks;
    }

    private static string LabelTarget(LuaValue label) => LinkTarget(label.Table?["block"]) ??
        throw Bad(label.At, "标号不含静态块名");

    private static string? LinkTarget(LuaValue? name) => name?.Text is { } text && IsSectionName(text) ? text :
        name?.Number is double numeric && numeric is >= 1 and <= int.MaxValue && numeric == Math.Truncate(numeric)
            ? BlockName(new(null, (int)numeric)) : null;

    private static string BlockName(LuaKey key) => key.Name ?? $"[{key.Index.ToString(CultureInfo.InvariantCulture)}]";

    private static bool IsSectionName(string name) => name.Length is > 0 and <= 128 && !name.Any(char.IsControl);

    private static bool IsUnlabelledBlock(string name) => name.StartsWith("block_", StringComparison.Ordinal) &&
        name.Length > 6 && name.Skip(6).All(c => char.IsAsciiLetterOrDigit(c) || c == '_');

    private static LuaValue[]? Sequence(LuaTable table)
    {
        int count = table.Fields.Count(field => field.Key.Name == null);
        var result = new LuaValue[count];
        for (int index = 0; index < count; index++)
        {
            if (table[index + 1] is not { } value) return null;
            result[index] = value;
        }
        return result;
    }

    private static void ReadBlock(StaticScenarioContext context, StaticScenarioSource source, Block block)
    {
        string scope = source.Member + " · " + block.Name;
        if (block.Guarded)
        {
            context.Pending(scope + " · 前序控制范围未能静态核验。");
            return;
        }
        LuaValue[]? values = Sequence(block.Commands);
        if (values == null || values.Any(value => value.Table?[1]?.Text == null))
        {
            context.Pending(scope + " · 命令序列布局待核。");
            return;
        }
        LuaTable[] commands = values.Select(value => value.Table!).ToArray();
        if (HasGuard(block.Commands) || commands.Any(command => IsConditional(command[1]!.Text!)))
        {
            context.Pending(scope + " · 含条件、循环或脚本命令，块用途待核。");
            return;
        }
        if (block.Commands["delay"]?.Table is { Fields.Count: > 0 })
            context.Pending(scope + " · 延时命令用途待核。");

        int next = Array.FindIndex(commands, command => IsTransfer(command[1]!.Text!));
        int end = next < 0 ? commands.Length : next;
        int marker = -1, markers = 0;
        var voices = new List<Media>();
        bool unresolvedVoice = false, guardedText = false;
        for (int i = 0; i < end; i++)
        {
            context.Token.ThrowIfCancellationRequested();
            LuaTable command = commands[i];
            string tag = command[1]!.Text!;
            if (tag == "text")
            {
                marker = i;
                markers++;
                guardedText |= HasGuard(command);
                continue;
            }
            if (Category(tag) is not { } category) continue;
            Media? media = GetMedia(command, tag, category);
            if (media == null)
            {
                context.Pending($"{scope} · Artemis {tag} @0x{command.At.Offset:X} · 文件参数或调用条件待核。");
                if (tag == "vo") unresolvedVoice = true;
                continue;
            }
            if (tag != "vo")
                context.Use(source, media.Path, media.Category, media.Operation, media.At.Offset, lineNumber: media.At.Line);
            else
            {
                voices.Add(media);
                unresolvedVoice |= markers != 0;
            }
        }

        var bindings = new Dictionary<Media, DialogueLine>();
        if (block.Text?.Table is { } text && !guardedText && markers <= 1 && (next < 0 || marker >= 0))
        {
            if (marker < 0 && voices.Count > 0) unresolvedVoice = true;
            ReadText(context, source, scope, block.Name, text, voices, bindings, unresolvedVoice);
        }
        else if (block.Text is { IsNil: false } || voices.Count > 0 || unresolvedVoice)
            context.Pending(scope + " · 文案记录或逐句配音位置待核。");
        foreach (var voice in voices)
            context.Use(source, voice.Path, voice.Category, voice.Operation, voice.At.Offset,
                bindings.GetValueOrDefault(voice), lineNumber: voice.At.Line);
    }

    private static bool OpensControlScope(LuaTable block)
    {
        if (Sequence(block) is not { } commands) return false;
        var scopes = new Stack<string>();
        foreach (var command in commands)
        {
            string? tag = command.Table?[1]?.Text;
            if (ScopeStart(tag)) scopes.Push(tag!);
            else if (ScopeEnd(tag) is { } scope && scopes.TryPeek(out string? previous))
            {
                if (previous != scope) return true;
                scopes.Pop();
            }
        }
        return scopes.Count != 0;
    }

    private static bool ScopeStart(string? tag) => tag is "if" or "switch" or "loop" or "while" or "repeat" or "for" or "macro" or "iscript";

    private static string? ScopeEnd(string? tag) => tag switch
    {
        "/if" or "endif" => "if",
        "/switch" or "endswitch" => "switch",
        "/loop" or "endloop" => "loop",
        "/while" or "endwhile" => "while",
        "until" => "repeat",
        "/for" or "endfor" => "for",
        "/macro" or "endmacro" => "macro",
        "/iscript" or "endscript" => "iscript",
        _ => null,
    };

    private static bool IsConditional(string tag) => ScopeStart(tag) || ScopeEnd(tag) != null ||
        tag is "elsif" or "elseif" or "else" or "case" or "lua" or "luacall" or "eval";

    private static bool IsTransfer(string tag) => tag is "jump" or "call" or "return" or "stop" or "end" or
        "exit" or "break" or "goto" or "select";

    private static bool HasGuard(LuaTable table) => table.Fields.Any(field => field.Key.Name is "if" or "cond" or
        "condition" or "estimate" or "exp" or "onlyif" or "unless" or "branch" or "branches");

    private static string? Category(string tag) => tag switch
    {
        "bg" => "背景",
        "fg" => "立绘",
        "cg" or "ev" => "CG",
        "bgm" => "音乐",
        "se" => "音效",
        "vo" => "语音",
        _ => null,
    };

    private static Media? GetMedia(LuaTable command, string tag, string category)
    {
        if (command.Fields.Count(field => field.Key.Name == null) != 1 || command[1]?.Text != tag ||
            HasGuard(command) || command["file"] is not { Text: { Length: > 0 } literal } argument || literal.Contains('$'))
            return null;
        bool absolute = literal.StartsWith(':');
        string? member = StaticScenarioFiles.Member(absolute ? literal[1..] : literal);
        if (member == null) return null;
        if (command["path"] is { IsNil: false } folder)
        {
            if (absolute || folder.Text is not { } prefix || prefix.Contains('$')) return null;
            prefix = prefix.StartsWith(':') ? prefix[1..] : prefix;
            if (prefix.EndsWith('/') || prefix.EndsWith('\\')) prefix = prefix[..^1];
            if (prefix.Length != 0)
            {
                member = StaticScenarioFiles.Member(prefix + "/" + member);
                if (member == null) return null;
            }
            else if (folder.Text is "/" or "\\") return null;
        }
        string extension = Path.GetExtension(member).ToLowerInvariant();
        if (extension.Length != 0 && (category is "音乐" or "音效" or "语音" ?
            extension is not (".ogg" or ".wav") : extension is not (".png" or ".webp" or ".ipt"))) return null;
        return new(member, category, "Artemis " + tag, argument.At);
    }

    private static bool AddVoices(LuaValue? value, List<Media> voices)
    {
        if (value == null || value.IsNil) return true;
        if (value.Table is not { } table || HasGuard(table)) return false;
        if (table[1]?.Text == "vo")
        {
            if (GetMedia(table, "vo", "语音") is not { } media) return false;
            voices.Add(media);
            return true;
        }
        if (Sequence(table) is not { } sequence || sequence.Length != table.Fields.Count) return false;
        var calls = new Media[sequence.Length];
        for (int i = 0; i < sequence.Length; i++)
        {
            if (sequence[i].Table is not { } command || GetMedia(command, "vo", "语音") is not { } media) return false;
            calls[i] = media;
        }
        voices.AddRange(calls);
        return true;
    }

    private static void ReadText(StaticScenarioContext context, StaticScenarioSource source, string scope, string section,
        LuaTable text, List<Media> voices, Dictionary<Media, DialogueLine> bindings, bool unresolvedVoice)
    {
        var languages = text.Fields.Where(field => IsLanguage(field.Key.Name)).ToArray();
        string? primary = text["ja"] != null ? "ja" :
            languages.Select(field => field.Key.Name).FirstOrDefault(key => EmbeddedMultilingualText.CanonicalLanguageBucket(key) == "ja") ??
            languages.FirstOrDefault().Key.Name;
        string? primaryLanguage = EmbeddedMultilingualText.CanonicalLanguageBucket(primary);
        LuaTable? primaryTable = primary == null ? text : text[primary]?.Table;
        if (primaryTable == null || HasGuard(text) ||
            (primary != null && text.Fields.Any(field => field.Key.Name == null)) ||
            ReadMessages(primaryTable, primary, text["name"]) is not { } messages)
        {
            context.Pending(scope + " · 文案记录结构待核。");
            return;
        }
        LuaValue? commonVoice = text["vo"];
        unresolvedVoice |= !AddVoices(commonVoice, voices) || text.Fields.Any(field => IsVoiceVariant(field.Key.Name));
        if (primaryTable != text)
            unresolvedVoice |= primaryTable.Fields.Any(field => IsVoiceVariant(field.Key.Name)) ||
                primaryTable["vo"] is { IsNil: false } ownVoice && messages.All(message => message.Voice != ownVoice);
        int commonCount = voices.Count;
        Media? shared = commonCount == 1 ? voices[0] : null;

        var translations = new List<(string Language, Message[] Rows)>();
        foreach (var field in languages)
        {
            string language = field.Key.Name!;
            if (language == primary) continue;
            if (field.Value.Table is not { } languageTable || ReadMessages(languageTable, language, text["name"]) is not { } rows ||
                rows.Length != messages.Length)
                context.Pending($"{scope} · text.{language} 与原文的记录位置待核。");
            else translations.Add((language, rows));
        }
        if (unresolvedVoice || commonCount > 1 || (commonCount == 1 && messages.Length != 1))
        {
            string paths = string.Join("、", voices.Select(voice => voice.Path).Distinct(StaticScenarioFiles.Names).Take(8));
            context.Pending($"{scope} · Artemis vo {paths} · 无法确定唯一语音与显示记录的对应关系。");
        }

        for (int i = 0; i < messages.Length; i++)
        {
            context.Token.ThrowIfCancellationRequested();
            Message message = messages[i];
            if (message.Text.Length == 0) continue;
            string recordKey = primary == null ? "text" : "text." + primary;
            var evidence = new StringBuilder($"{scope} · {recordKey}[{i + 1}] @0x{message.At.Offset:X}");
            var variants = new List<ScriptTextVariant>();
            var readings = new List<PatchReading>();
            foreach (var alternative in translations)
            {
                Message candidate = alternative.Rows[i];
                if (candidate.Text.Length == 0 || message.Identity is { } identity &&
                    candidate.Identity is { } otherIdentity && identity != otherIdentity) continue;
                variants.Add(new(variants.Count + 1, candidate.Speaker, candidate.Text));
                string location = $"text.{alternative.Language}[{i + 1}]";
                string alternativeEvidence = $"{location} @0x{candidate.At.Offset:X}";
                evidence.Append(" · ").Append(alternativeEvidence);
                readings.Add(new(candidate.Text, candidate.Speaker, source.Asset.Id, location, candidate.At.Line,
                    $"{EmbeddedMultilingualText.EmbeddedMultilingualEvidence} · Artemis {alternativeEvidence}")
                    { Language = EmbeddedMultilingualText.CanonicalLanguageBucket(alternative.Language) });
            }
            var line = context.AddLine(source, message.Text, message.Speaker, message.At.Offset, message.At.Line, section,
                evidence.ToString(), message.Speaker.Length == 0 ? "narration" : "dialogue");
            line.OriginalLanguage = primaryLanguage;
            if (readings.Count > 0)
            {
                line.ScriptVariants = variants;
                line.PatchReadings = readings.OrderBy(reading => EmbeddedMultilingualText.LanguagePriority(reading.Language)).ToList();
                line.Translation = EmbeddedMultilingualText.PreferredChinese(readings) ?? "";
            }

            var local = new List<Media>();
            bool localValid = message.Voice == commonVoice || AddVoices(message.Voice, local);
            voices.AddRange(local);
            if (!localValid || local.Count > 1 || (local.Count > 0 && commonCount > 0))
            {
                context.Pending($"{scope} · {recordKey}[{i + 1}] · 语音参数或位置待核。");
                continue;
            }
            Media? voice = !unresolvedVoice && local is [var specific] ? specific :
                !unresolvedVoice && messages.Length == 1 ? shared : null;
            if (voice != null) bindings.Add(voice, line);
        }
    }

    private static Message[]? ReadMessages(LuaTable table, string? language, LuaValue? name)
    {
        if (HasGuard(table) || Sequence(table) is not { } sequence) return null;
        name = table["name"] ?? name;
        if (sequence.Length == 0)
            return table.Fields.All(field => field.Key.Name is "name" or "vo") ? [] : null;
        if (sequence.Any(value => value.Text != null))
            return ReadMessage(table, sequence, language, name) is { } flat ? [flat] : null;

        var messages = new Message[sequence.Length];
        for (int i = 0; i < sequence.Length; i++)
        {
            if (sequence[i].Table is not { } box || Sequence(box) is not { } body ||
                ReadMessage(box, body, language, name) is not { } row)
                return null;
            messages[i] = row;
        }
        return messages;
    }

    private static Message? ReadMessage(LuaTable table, LuaValue[] body, string? language, LuaValue? inherited)
    {
        if (table.Fields.Any(field => field.Key.Name is not (null or "name" or "vo")) ||
            !ReadName(table["name"] ?? inherited, language, out string speaker, out string? identity)) return null;
        var result = new StringBuilder();
        Position? position = null;
        foreach (LuaValue item in body)
        {
            if (item.Text is { } literal)
            {
                if (literal.Any(c => char.IsControl(c) && c is not ('\t' or '\r' or '\n'))) return null;
                if (literal.Length > 0) position ??= item.At;
                result.Append(literal);
            }
            else if (item.Table is { } inline && !HasGuard(inline))
            {
                string? tag = inline[1]?.Text;
                if (tag is "rt2" or "ret2" && inline.Fields.Count == 1) result.Append('\n');
                else if (tag is not ("ruby" or "/ruby" or "exfont" or "/exfont" or "txkey" or "txruby")) return null;
            }
            else return null;
            if (result.Length > MaxLiteralCharacters) return null;
        }
        string text = result.ToString().ReplaceLineEndings("\n").TrimEnd('\n');
        return new(string.IsNullOrWhiteSpace(text) ? "" : text, speaker, identity, position ?? table.At, table["vo"]);
    }

    private static bool ReadName(LuaValue? value, string? language, out string speaker, out string? identity)
    {
        speaker = "";
        identity = null;
        if (value == null || value.IsNil) return true;
        if (value.Text is { } literal) return Assign(literal, out speaker);
        if (value.Table is not { } table || Sequence(table) is not { } sequence) return false;
        if (table.Fields.Count == sequence.Length)
        {
            if (sequence.Any(item => item.Text == null || !ValidName(item.Text))) return false;
            if (sequence.Length > 1) identity = sequence[0].Text;
            speaker = sequence.LastOrDefault()?.Text ?? "";
            return true;
        }
        if (sequence.Length != 0 && sequence is not [{ Text: "name" }] ||
            table.Fields.Any(field => field.Key.Name != null && field.Key.Name != "name" && !IsLanguage(field.Key.Name)))
            return false;
        LuaValue? selected = (language == null ? null : table[language]) ?? table["name"];
        return selected?.Text is { } name && Assign(name, out speaker);

        static bool Assign(string name, out string speaker)
        {
            speaker = name;
            return ValidName(name);
        }

        static bool ValidName(string name) => name.Length <= 1024 && !name.Any(char.IsControl);
    }

    private static bool IsLanguage(string? key) => key is not ("vo" or "if" or "exp") && !IsVoiceVariant(key) &&
        EmbeddedMultilingualText.IsLanguageKey(key);

    private static bool IsVoiceVariant(string? key) => key is { Length: > 2 } &&
        (key.StartsWith("vl", StringComparison.Ordinal) || key.StartsWith("lv", StringComparison.Ordinal)) &&
        key.Skip(2).All(char.IsAsciiDigit);
}
