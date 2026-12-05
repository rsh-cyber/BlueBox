namespace BlueBox.Core;

internal static class QlieScenario
{
    private const string VoiceOperation = "QLIE ％";
    private const int MaxScriptLines = 65_536;
    private static readonly string[] Images = [".png", ".b", ".argb", ".bmp", ".jpg", ".jpeg"];
    private static readonly string[] Audio = [".ogg", ".wav"];
    private const string VariableSyntax = "[]{}()$%＆&+^=!#@`'＄％＠";
    private readonly record struct SourceLine(int Start, int End, int Number);
    private readonly record struct Voice(string Path, int Offset, int Line);
    private readonly record struct Argument(string Text, int Start);

    internal static void Read(StaticScenarioContext context)
    {
        context.Pending("QLIE · 只核验明文片段和已知静态调用。脚本库、跳转及运行时组合的资源和角色待核。");
        foreach (var source in context.Sources)
        {
            context.Token.ThrowIfCancellationRequested();
            try
            {
                var text = StaticScenarioText.Decode(source.Data, context.Token);
                ValidateStructure(text.Text, context.Token);
                ReadLines(context, source, text);
                context.Parsed(source);
            }
            catch (InvalidDataException error)
            {
                context.Reject(source, error.Message);
            }
        }
    }

    internal static IEnumerable<string> ResourceNames(string path, string category)
    {
        string[] suffixes = category is "音乐" or "音效" or "语音" ? Audio : Images;
        string extension = Path.GetExtension(path);
        if (extension.Length > 0)
        {
            if (suffixes.Contains(extension, StaticScenarioFiles.Names)) yield return path;
            yield break;
        }
        yield return path;
        foreach (string suffix in suffixes) yield return path + suffix;
    }

    private static void ValidateStructure(string text, CancellationToken token)
    {
        bool recognized = false;
        foreach (var line in Lines(text, token))
        {
            if (line.Number > MaxScriptLines) throw new InvalidDataException("QLIE 明文超出静态读取的物理行预算。");
            if (recognized) continue;
            var value = text.AsSpan(line.Start, line.End - line.Start);
            recognized = IsHeader(value) || !Label(value).IsEmpty || SpeakerEnd(value) > 0 || VoicePath(value) != null;
            if (!recognized && !value.IsEmpty && value[0] == '^')
            {
                var operation = Operation(value, out _);
                recognized = operation is "^iload" or "^mload" or "^sload" || IsChoice(operation);
            }
        }
        if (!recognized) throw new InvalidDataException("未找到可核验的 QLIE 明文结构，可能为未知脚本变体。");
    }

    private static void ReadLines(StaticScenarioContext context, StaticScenarioSource source, StaticScenarioText text)
    {
        string section = source.Member;
        string sectionEvidence = "QLIE · 剧本入口";
        string speaker = "";
        Voice? voice = null;
        bool voiceMarker = false;
        bool uncertain = false;

        foreach (var line in Lines(text.Text, context.Token))
        {
            var value = text.Text.AsSpan(line.Start, line.End - line.Start);
            int textStart = line.Start;
            if (!value.IsEmpty && value[0] == '％')
            {
                string? path = VoicePath(value);
                voice = path != null && !voiceMarker ? new(path, text.ByteOffset(line.Start), line.Number) : null;
                uncertain |= path == null || voiceMarker;
                voiceMarker = true;
                continue;
            }

            int nameEnd = SpeakerEnd(value);
            if (nameEnd > 0)
            {
                var name = value[1..nameEnd].Trim();
                // Some AVG scripts use 〖internal name＠displayed name〗.
                int alias = name.IndexOf('＠');
                if (alias >= 0) name = name[(alias + 1)..].Trim();
                speaker = name.ToString();
                var body = value[(nameEnd + 1)..];
                value = body.TrimStart();
                textStart += nameEnd + 1 + body.Length - value.Length;
                if (value.IsEmpty)
                {
                    // The evidenced separate-line order is speaker, optional voice, then dialogue.
                    if (voiceMarker)
                    {
                        uncertain = true;
                        voice = null;
                        voiceMarker = false;
                    }
                    continue;
                }
            }

            if (nameEnd < 0 && !value.IsEmpty && value[0] == '^')
                ReadControl(value, textStart, line.Number, section, sectionEvidence, context, source, text, ref uncertain);
            else if (nameEnd < 0 && Label(value) is { IsEmpty: false } label)
            {
                section = label.ToString();
                sectionEvidence = "QLIE @@ 标签 · 第 " + line.Number + " 行";
            }
            else if (IsDisplayLine(value))
            {
                if (DisplayText(value) is { } display)
                {
                    var dialogue = context.AddLine(source, display, speaker, text.ByteOffset(textStart), line.Number,
                        section, sectionEvidence);
                    if (voice is { } call)
                        context.Use(source, call.Path, "语音", VoiceOperation, call.Offset, dialogue, lineNumber: call.Line);
                    voiceMarker = false;
                }
                else uncertain = true;
            }

            uncertain |= voiceMarker;
            speaker = "";
            voice = null;
            voiceMarker = false;
        }
        if (uncertain || voiceMarker)
            context.Pending(source.Member + " · 动态、断开的语音或超出静态范围的文本和资源参数待核。");
    }

    private static void ReadControl(ReadOnlySpan<char> line, int start, int lineNumber, string section, string sectionEvidence,
        StaticScenarioContext context, StaticScenarioSource source, StaticScenarioText text, ref bool uncertain)
    {
        string operation = Operation(line, out int comma);
        if (operation is "^cbase" or "^cface" or "^cadd") uncertain = true;
        bool choice = IsChoice(operation);
        if (!choice && operation is not ("^iload" or "^mload" or "^sload")) return;
        if (comma < 0 || !TryArguments(line[(comma + 1)..], out var args))
        {
            uncertain = true;
            return;
        }
        if (choice)
        {
            foreach (var arg in args)
            {
                if (arg.Text.Length > 0 && arg.Text[0] is not ('$' or '#' or '@') &&
                    DisplayText(arg.Text) is { } display)
                    context.AddLine(source, display, "", text.ByteOffset(start + comma + 1 + arg.Start),
                        lineNumber, section, sectionEvidence, "choice");
                else uncertain = true;
            }
            return;
        }
        if (args.Count < 2)
        {
            uncertain = true;
            return;
        }

        // AVG load commands take an explicit channel followed by the reference.
        string channel = args[0].Text.ToUpperInvariant();
        string? category = operation switch
        {
            "^iload" when args.Count == 2 && channel is "BG1" or "BG2" => "背景",
            "^mload" when args.Count == 2 && channel == "BGM1" => "音乐",
            "^sload" when args.Count is >= 2 and <= 4 && (Channel(channel, "SE") || Channel(channel, "ENV")) &&
                args.Skip(2).All(arg => arg.Text.Length > 0 && arg.Text.All(char.IsAsciiDigit)) => "音效",
            _ => null,
        };
        string? path = category switch
        {
            "背景" => ScopedPath(args[1].Text, "Image"),
            "音效" => ScopedPath(args[1].Text, "Sound"),
            "音乐" => LiteralPath(args[1].Text) is { } literal && literal.Contains('/') ? literal : null,
            _ => null,
        };
        if (path != null && category != null)
            context.Use(source, path, category, "QLIE " + operation, text.ByteOffset(start));
        else uncertain = true;
    }

    private static string Operation(ReadOnlySpan<char> line, out int comma)
    {
        comma = line.IndexOf(',');
        var command = comma < 0 ? line : line[..comma];
        return command.Length <= 32 ? command.ToString().ToLowerInvariant() : "";
    }

    private static bool IsChoice(string operation) => operation.StartsWith("^select", StringComparison.Ordinal) &&
        operation[7..].All(char.IsAsciiDigit);

    private static bool Channel(string value, string prefix) => value.StartsWith(prefix, StringComparison.Ordinal) &&
        value.Length == prefix.Length + 1 && value[^1] is >= '1' and <= '9';

    private static bool TryArguments(ReadOnlySpan<char> tail, out List<Argument> args)
    {
        args = [];
        int from = 0;
        bool quoted = false;
        for (int index = 0; index <= tail.Length; index++)
        {
            if (index < tail.Length)
            {
                if (tail[index] == '"') quoted = !quoted;
                if (quoted || tail[index] != ',') continue;
            }
            if (quoted || args.Count >= 256) return false;
            var source = tail[from..index];
            var field = source.TrimStart();
            int start = from + source.Length - field.Length;
            field = field.TrimEnd();
            if (!field.IsEmpty && field[0] == '"')
            {
                if (field.Length < 2 || field[^1] != '"') return false;
                field = field[1..^1];
                start++;
            }
            if (field.Contains('"')) return false;
            args.Add(new(field.ToString(), start));
            from = index + 1;
        }
        return true;
    }

    private static string? VoicePath(ReadOnlySpan<char> value) => value.Length >= 3 && value[0] == '％' &&
        value[^1] == '％' ? ScopedPath(value[1..^1].ToString(), "Voice") : null;

    private static string? ScopedPath(string value, string folder)
    {
        if (LiteralPath(value) is not { } name) return null;
        string prefix = folder + "/";
        if (!name.Contains('/')) return prefix + name;
        return name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) ? prefix + name[prefix.Length..] : null;
    }

    private static string? LiteralPath(string value) =>
        value.AsSpan().IndexOfAny(VariableSyntax) < 0 && value.IndexOfAny(Path.GetInvalidPathChars()) < 0
            ? StaticScenarioFiles.Member(value) : null;

    private static bool IsHeader(ReadOnlySpan<char> value)
    {
        if (!value.StartsWith("@@@")) return false;
        string include = value[3..].Trim().ToString().Replace('\\', '/');
        return include.Equals("Library/Avg/header.s", StringComparison.OrdinalIgnoreCase) ||
            include.Equals("Library/Avg2/header.s", StringComparison.OrdinalIgnoreCase) ||
            include.Equals("Avg/header.s", StringComparison.OrdinalIgnoreCase) ||
            include.Equals("Avg2/header.s", StringComparison.OrdinalIgnoreCase);
    }

    private static ReadOnlySpan<char> Label(ReadOnlySpan<char> value)
    {
        if (!value.StartsWith("@@") || value.Length is < 3 or > 130) return default;
        value = value[2..];
        var name = value[0] == '!' ? value[1..] : value;
        if (name.IsEmpty) return default;
        foreach (char character in name)
            if (!char.IsLetterOrDigit(character) && character != '_') return default;
        return value;
    }

    private static int SpeakerEnd(ReadOnlySpan<char> text)
    {
        if (text.Length < 3 || text[0] is not ('【' or '〖')) return -1;
        int end = text[1..].IndexOf(text[0] == '【' ? '】' : '〗') + 1;
        if (end is <= 1 or > 129) return -1;
        var name = text[1..end].Trim();
        if (name.IsEmpty || name.IndexOfAny("【】〖〗[]{}$#％") >= 0) return -1;
        int alias = name.IndexOf('＠');
        if (alias >= 0 && (alias == 0 || name[(alias + 1)..].Trim().IsEmpty || name[(alias + 1)..].Contains('＠')))
            return -1;
        return end;
    }

    private static bool IsDisplayLine(ReadOnlySpan<char> text) => !text.IsEmpty &&
        text[0] is not ('@' or '^' or '\\' or '％' or '%' or '【' or '〖') &&
        !text.StartsWith("//");

    private static string? DisplayText(ReadOnlySpan<char> text)
    {
        string value = text.ToString().Replace("[n]", "\n", StringComparison.Ordinal);
        return value.AsSpan().Trim().IsEmpty || value.AsSpan().IndexOfAny('[', ']') >= 0 ? null : value;
    }

    private static IEnumerable<SourceLine> Lines(string text, CancellationToken token)
    {
        int at = 0, number = 0;
        while (at < text.Length)
        {
            token.ThrowIfCancellationRequested();
            int newline = text.AsSpan(at).IndexOfAny('\r', '\n');
            int end = newline < 0 ? text.Length : at + newline;
            int start = at;
            at = end;
            if (at < text.Length && text[at++] == '\r' && at < text.Length && text[at] == '\n') at++;
            while (start < end && char.IsWhiteSpace(text[start])) start++;
            while (end > start && char.IsWhiteSpace(text[end - 1])) end--;
            yield return new(start, end, ++number);
        }
    }
}
