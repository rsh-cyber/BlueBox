using System.Text;

namespace BlueBox.Core;

internal static partial class NitroplusScenario
{
    private sealed partial class Reader
    {
        private const int MaxDialogueCharacters = 256 * 1024;
        private const int MaxTagCharacters = 4096;

        private sealed record MarkupTag(string Name, bool Closing, Dictionary<string, string> Attributes, bool Unique, Location At);

        // NSS uses a PRE declaration followed by a block identifier. The markup parser
        // consumes voice tags in display text, with blank lines and halt tags as barriers.
        private void ReadDialogue(HashSet<string> parameters, bool collect, int depth)
        {
            int bodyStart = position;
            MoveTo(position + "<pre ".Length);
            string box = ReadDisplayField('>').Trim();
            if (box.Length == 0 || LiteralMember(box.TrimStart('@')) is null) throw Invalid("对话框标识无法核验");
            if (!SkipTrivia() || Current != '[') throw Invalid("缺少对话块标识");
            MoveTo(position + 1);
            string section = ReadDisplayField(']');
            if (section.Length == 0 || section.Any(value => !IsWord(value) && value != '-'))
                throw Invalid("对话块标识无法核验");

            string sectionEvidence = "<PRE " + box + "> [" + section + "]";
            var paragraphs = new List<Fragment>();
            var styles = new Stack<string>();
            var display = new StringBuilder();
            Location? start = null;
            VoiceTag? voice = null;
            int voiceCount = 0;
            bool significantLine = true, supported = true;
            while (!AtEnd && position - bodyStart <= MaxDialogueCharacters)
            {
                if (At("</pre>", StringComparison.OrdinalIgnoreCase))
                {
                    if (styles.Count != 0) supported = false;
                    FinishParagraph();
                    MoveTo(position + "</pre>".Length);
                    if (collect && supported) Fragments.AddRange(paragraphs);
                    else if (collect) Pending.Add("对话块含内嵌脚本或未接入的显示标记。");
                    return;
                }
                if (At("//"))
                {
                    SkipLine();
                    if (!AtEnd) MoveTo(AfterNewline(position));
                    significantLine = false;
                    continue;
                }
                if (Current is '\r' or '\n')
                {
                    if (!significantLine) FinishParagraph();
                    else if (start != null) display.Append('\n');
                    MoveTo(AfterNewline(position));
                    significantLine = false;
                    continue;
                }
                if (Current == '{')
                {
                    MoveTo(position + 1);
                    ReadBlock(parameters, collect: false, depth + 1);
                    supported = false;
                    significantLine = true;
                    continue;
                }
                if (Current == '<')
                {
                    var tag = ReadMarkupTag();
                    significantLine = true;
                    switch (tag.Name.ToUpperInvariant())
                    {
                        case "VOICE" when !tag.Closing:
                            voiceCount++;
                            if (voiceCount == 1 && start is null && styles.Count == 0) voice = ReadVoice(tag, collect);
                            else
                            {
                                voice = null;
                                if (collect) Pending.Add("同一段内有多个语音标签，或标签与首段台词不紧邻。");
                            }
                            break;
                        case "K" when !tag.Closing && tag.Attributes.Count == 0:
                            FinishParagraph();
                            break;
                        case "BR" when !tag.Closing && tag.Attributes.Count == 0:
                            if (start != null) display.Append('\n');
                            break;
                        case "?" when !tag.Closing && tag.Attributes.Count == 0:
                            break;
                        case "PRE" when !tag.Closing && tag.Attributes.Count == 0:
                            AppendVerbatim(bodyStart);
                            break;
                        case "FONT" or "RUBY" or "SPAN" or "U" or "I":
                            if (!ApplyStyle(tag, styles)) supported = false;
                            break;
                        default:
                            supported = false;
                            break;
                    }
                    continue;
                }
                if (Current is '&' or '\\' && position + 1 < text.Length && text[position + 1] is '.' or ',')
                {
                    Append(text[position + 1]);
                    MoveTo(position + 2);
                    continue;
                }
                Append(Current);
                MoveTo(position + 1);
            }
            throw Invalid(AtEnd ? "对话块未闭合" : "对话块超出核验范围");

            void Append(char value)
            {
                if (!char.IsWhiteSpace(value))
                {
                    start ??= Here;
                    significantLine = true;
                }
                if (start != null) display.Append(value);
            }

            void AppendVerbatim(int origin)
            {
                int length = Math.Min(text.Length - position, MaxDialogueCharacters - (position - origin));
                if (length < 0) throw Invalid("对话块超出核验范围");
                int end = text.AsSpan(position, length).IndexOf("</pre>", StringComparison.OrdinalIgnoreCase);
                if (end < 0) throw Invalid("预格式化文本未闭合");
                end += position;
                while (position < end)
                {
                    Append(Current);
                    MoveTo(position + 1);
                }
                MoveTo(end + "</pre>".Length);
            }

            void FinishParagraph()
            {
                if (collect && start is { } location)
                {
                    if (paragraphs.Count == 16_384) throw Invalid("对话段数量超出核验范围");
                    paragraphs.Add(new(display.ToString().TrimEnd(), section, sectionEvidence, location, voice));
                }
                else if (collect && voice?.Path != null) Pending.Add("语音标签缺少紧邻的静态台词。");
                display.Clear();
                start = null;
                voice = null;
                voiceCount = 0;
            }
        }

        private static bool ApplyStyle(MarkupTag tag, Stack<string> styles)
        {
            if (tag.Closing)
                return tag.Attributes.Count == 0 && styles.TryPop(out string? open) && tag.Name == open;
            if (!tag.Unique || styles.Count == MaxNesting) return false;
            if (tag.Name is "RUBY" && !tag.Attributes.ContainsKey("text") ||
                tag.Name.Equals("span", StringComparison.OrdinalIgnoreCase) && !tag.Attributes.ContainsKey("value")) return false;
            styles.Push(tag.Name);
            return true;
        }

        private VoiceTag? ReadVoice(MarkupTag tag, bool collect)
        {
            if (!tag.Unique || tag.Attributes.Keys.Any(key => key is not ("name" or "class" or "src" or "mode")) ||
                !tag.Attributes.TryGetValue("name", out string? speaker) || !tag.Attributes.TryGetValue("src", out string? path) ||
                speaker.Length > 200 || string.IsNullOrWhiteSpace(speaker) || speaker.IndexOfAny(['$', '#', '@', '%', '{', '}']) >= 0)
            {
                if (collect) Pending.Add("语音标签的说话人、属性或路径待核。");
                return null;
            }
            if (tag.Attributes.TryGetValue("mode", out string? mode) && mode != "on")
            {
                if (mode != "off" && collect) Pending.Add("未识别的语音模式待核。");
                return null;
            }
            string? member = LiteralMember(path);
            if (member == null && collect) Pending.Add("语音标签含动态或无效路径。");
            return new(speaker, member, tag.At);
        }

        private string ReadDisplayField(char terminator)
        {
            int start = position;
            int end = start;
            while (end < text.Length && end - start <= MaxTagCharacters && text[end] is not ('\r' or '\n') &&
                text[end] != terminator) end++;
            if (end == text.Length || end - start > MaxTagCharacters || text[end] != terminator)
                throw Invalid("对话块头部未闭合");
            MoveTo(end + 1);
            return text[start..end];
        }

        private MarkupTag ReadMarkupTag()
        {
            Location location = Here;
            MoveTo(position + 1);
            bool closing = Current == '/';
            if (closing) MoveTo(position + 1);
            string name = ReadMarkupWord();
            var attributes = new Dictionary<string, string>(StringComparer.Ordinal);
            bool unique = true;
            while (position - location.Start <= MaxTagCharacters)
            {
                SkipMarkupSpace();
                if (Current == '>')
                {
                    MoveTo(position + 1);
                    return new(name, closing, attributes, unique, location);
                }
                string key = ReadMarkupWord().ToLowerInvariant();
                SkipMarkupSpace();
                if (Current != '=') throw Invalid("显示标记缺少属性等号");
                MoveTo(position + 1);
                SkipMarkupSpace();
                if (Current != '"') throw Invalid("显示标记缺少属性引号");
                MoveTo(position + 1);
                int start = position;
                int end = start;
                while (end < text.Length && end - location.Start <= MaxTagCharacters && text[end] is not ('"' or '\r' or '\n' or '<' or '>'))
                    end++;
                if (end == text.Length || end - location.Start > MaxTagCharacters || text[end] != '"')
                    throw Invalid("显示标记属性未闭合");
                unique &= attributes.TryAdd(key, text[start..end]);
                MoveTo(end + 1);
            }
            throw Invalid("显示标记超出核验范围");
        }

        private void SkipMarkupSpace()
        {
            while (!AtEnd && char.IsWhiteSpace(Current)) MoveTo(AfterNewline(position));
        }

        private string ReadMarkupWord()
        {
            int start = position;
            while (!AtEnd && position - start <= MaxTagCharacters &&
                (char.IsAsciiLetterOrDigit(Current) || Current is '?' or '_')) MoveTo(position + 1);
            if (start == position || position - start > MaxTagCharacters) throw Invalid("无法识别显示标记");
            return text[start..position];
        }
    }
}
