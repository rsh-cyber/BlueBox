using System.Text;
using System.Xml;

namespace BlueBox.Core;

internal static partial class EntisScenario
{
    private const int MaxTextLength = 64 * 1024;
    private static readonly Encoding Utf8 = new UTF8Encoding(false, true);
    private static readonly Encoding Utf16Le = new UnicodeEncoding(false, false, true);
    private static readonly Encoding Utf16Be = new UnicodeEncoding(true, false, true);

    internal static void Read(StaticScenarioContext context)
    {
        foreach (var source in context.Sources)
        {
            context.Token.ThrowIfCancellationRequested();
            try
            {
                switch (Path.GetExtension(source.Member).ToLowerInvariant())
                {
                    case ".srcxml":
                    case ".xml":
                        ReadXml(context, source);
                        break;
                    case ".csx":
                        ReadCsx(context, source);
                        break;
                    default:
                        throw new InvalidDataException("Cotopha 的此类脚本缺少可静态确认的场景记录。");
                }
                context.Parsed(source);
            }
            catch (Exception error) when (error is InvalidDataException or XmlException or DecoderFallbackException)
            {
                context.Reject(source, error.Message);
            }
        }
    }

    // The SRCXML reader in msg-tool documents xscript/code/msg and xscript/code/select/menu.
    // Other elements and attributes carry no resource meanings in that source.
    private static void ReadXml(StaticScenarioContext context, StaticScenarioSource source)
    {
        var settings = new XmlReaderSettings
        {
            ConformanceLevel = ConformanceLevel.Document,
            DtdProcessing = DtdProcessing.Prohibit,
            XmlResolver = null,
            MaxCharactersInDocument = 32 * 1024 * 1024,
        };
        var (encoding, preamble) = XmlEncoding(source.Data, settings);
        string text = encoding.GetString(source.Data.AsSpan(preamble));
        var offsets = new XmlOffsets(text, encoding, preamble);
        using var xml = XmlReader.Create(new StringReader(text), settings);
        var positions = (IXmlLineInfo)xml;
        var records = new List<XmlText>();
        string? language = null;
        bool inCode = false, inSelect = false, pending = false;
        int nodes = 0;
        while (xml.Read())
        {
            context.Token.ThrowIfCancellationRequested();
            if (++nodes > 250_000 || xml.Depth > 64 || xml.AttributeCount > 128)
                throw new InvalidDataException("SRCXML 超出静态读取的结构范围。");
            if (xml.NodeType == XmlNodeType.ProcessingInstruction || xml.NodeType == XmlNodeType.Element &&
                (xml.LocalName.Equals("script", StringComparison.OrdinalIgnoreCase) ||
                 xml.NamespaceURI == "http://www.w3.org/2001/XInclude"))
                throw new InvalidDataException("SRCXML 含处理指令、内联脚本或外部包含。");
            if (xml.NodeType == XmlNodeType.EndElement)
            {
                if (xml.Depth == 1) inCode = false;
                if (xml.Depth == 2) inSelect = false;
            }
            if (xml.NodeType != XmlNodeType.Element) continue;
            if (xml.Depth == 0 && !IsElement(xml, "xscript"))
                throw new InvalidDataException("XML 根元素与 Entis SRCXML 不符。");
            if (xml.Depth == 1) inCode = IsElement(xml, "code") && !xml.IsEmptyElement;
            if (xml.Depth == 2 && inCode)
            {
                inSelect = IsElement(xml, "select") && !xml.IsEmptyElement;
                pending |= !inSelect && !IsElement(xml, "msg");
            }
            bool message = xml.Depth == 2 && inCode && IsElement(xml, "msg");
            bool choice = xml.Depth == 3 && inSelect && IsElement(xml, "menu");
            if (!message && !choice) continue;

            language ??= FirstLanguage(xml);
            string suffix = language is { Length: > 0 } ? "_" + language : "";
            string? dialogue = xml.GetAttribute("text" + suffix, "");
            string speaker = choice ? "" : xml.GetAttribute("name" + suffix, "") ?? "";
            if (dialogue is not { Length: > 0 and <= MaxTextLength } || string.IsNullOrWhiteSpace(dialogue) ||
                speaker.Length > MaxTextLength)
            {
                pending = true;
                continue;
            }
            records.Add(new(offsets.At(positions), positions.LineNumber, dialogue, speaker, choice));
        }
        if (records.Count == 0) throw new InvalidDataException("SRCXML 不含可确认的字面台词或选项。");

        foreach (var record in records)
        {
            context.Token.ThrowIfCancellationRequested();
            context.AddLine(source, record.Text, record.Speaker, record.Offset, record.Line, "code",
                record.Choice ? "Entis SRCXML xscript/code/select/menu" : "Entis SRCXML xscript/code/msg",
                record.Choice ? "choice" : "script-text");
        }
        if (pending) context.Pending(source.Member + " · SRCXML 的其余命令或语言变体待核。");
        context.Pending(source.Member + " · SRCXML 逐句语音与资源用途尚缺可验证的语法。");
    }

    private static bool IsElement(XmlReader xml, string name) => xml.NamespaceURI.Length == 0 && xml.LocalName == name;

    private static string? FirstLanguage(XmlReader xml)
    {
        string? language = xml.GetAttribute("text", "") != null ? "" : null;
        while (language == null && xml.MoveToNextAttribute())
        {
            if (xml.NamespaceURI.Length == 0 && xml.LocalName.StartsWith("text_", StringComparison.Ordinal) &&
                xml.LocalName.Length is > 5 and <= 37)
                language = xml.LocalName[5..];
        }
        xml.MoveToElement();
        return language;
    }

    private static (Encoding Encoding, int Preamble) XmlEncoding(byte[] bytes, XmlReaderSettings settings)
    {
        // Let XML validate the declaration, then decode strictly with the same byte encoding for offsets.
        using var probe = XmlReader.Create(new MemoryStream(bytes, writable: false), settings);
        string? declared = probe.Read() && probe.NodeType == XmlNodeType.XmlDeclaration ? probe.GetAttribute("encoding") : null;
        var data = bytes.AsSpan();
        return declared?.ToLowerInvariant() switch
        {
            null or "utf-8" when data.StartsWith(new byte[] { 0xef, 0xbb, 0xbf }) => (Utf8, 3),
            null or "utf-16" or "utf-16le" when data.StartsWith(new byte[] { 0xff, 0xfe }) => (Utf16Le, 2),
            null or "utf-16" or "utf-16be" when data.StartsWith(new byte[] { 0xfe, 0xff }) => (Utf16Be, 2),
            "utf-16" or "utf-16le" when data.StartsWith("<\0?\0"u8) => (Utf16Le, 0),
            "utf-16" or "utf-16be" when data.StartsWith("\0<\0?"u8) => (Utf16Be, 0),
            null or "utf-8" => (Utf8, 0),
            "shift_jis" or "shift-jis" =>
                (Encoding.GetEncoding(DataJson.Japanese.CodePage, EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback), 0),
            _ => throw new InvalidDataException("SRCXML 的编码声明或字节顺序未经支持。"),
        };
    }

    private sealed record XmlText(int Offset, int Line, string Text, string Speaker, bool Choice);

    private sealed class XmlOffsets(string text, Encoding encoding, int preamble)
    {
        private int line = 1, lineStart, character;
        private int bytes = preamble;

        internal int At(IXmlLineInfo position)
        {
            while (line < position.LineNumber)
            {
                int newline = text.AsSpan(lineStart).IndexOfAny('\r', '\n');
                if (newline < 0) throw new InvalidDataException("SRCXML 的行偏移不符。");
                lineStart += newline + 1;
                if (text[lineStart - 1] == '\r' && lineStart < text.Length && text[lineStart] == '\n') lineStart++;
                line++;
            }
            // XmlReader reports the first character of the element name, immediately after '<'.
            int at = lineStart + position.LinePosition - 2;
            if (at < character || at >= text.Length || text[at] != '<')
                throw new InvalidDataException("SRCXML 的元素偏移不符。");
            bytes += encoding.GetByteCount(text.AsSpan(character, at - character));
            character = at;
            return bytes;
        }
    }
}
