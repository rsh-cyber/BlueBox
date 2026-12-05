using System.Globalization;
using System.Text;

namespace BlueBox.Core;

internal static class ArcPlainText
{
    private const int MaxProbeLength = 8 * 1024 * 1024;
    private static readonly Encoding Gbk = CodePagesEncodingProvider.Instance
        .GetEncoding(936, EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback)!;

    internal static void InspectUnclaimed(ScanInventory scan)
    {
        var claimed = scan.Findings.Select(f => f.File.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var file in scan.Files)
        {
            scan.Token.ThrowIfCancellationRequested();
            if (file.Extension != ".arc" || claimed.Contains(file.Path) || Describe(scan, file) is not { } description)
                continue;

            string relative = Path.GetRelativePath(scan.Selected, file.Path);
            file.AuxiliaryText = new() { Kind = "auxiliary-text", Path = relative, Description = description };
            scan.Note($"{relative} · {description}");
        }
    }

    private static string? Describe(ScanInventory scan, ScanFile file)
    {
        if (file.Length is < 256 or > MaxProbeLength) return null;
        var prefix = scan.Read(file, 0, (int)Math.Min(1024, file.Length));
        if (!prefix.AsSpan().Contains((byte)'\n') || !prefix.Any(value => value > 0x7f) ||
            prefix.Any(value => value is (< 0x20 and not (0x09 or 0x0a or 0x0d)) or 0x7f))
            return null;

        byte[] bytes = scan.Read(file, 0, (int)file.Length, wholeFile: true);
        if (bytes.Length != file.Length || !bytes.AsSpan().StartsWith(prefix)) return null;

        string text;
        try
        {
            text = Gbk.GetString(bytes);
            if (!Gbk.GetBytes(text).AsSpan().SequenceEqual(bytes)) return null;
        }
        catch (Exception ex) when (ex is DecoderFallbackException or EncoderFallbackException) { return null; }

        // A valid code-page decode alone can still admit binary data. Require chapter
        // structure and prose across the file, while checking every line for controls.
        var body = text.AsSpan();
        int firstChapter = 0, headings = 0, proseLines = 0, nonemptyLines = 0, han = 0, printable = 0;
        bool distinctChapters = false;
        foreach (Range range in body.Split('\n'))
        {
            scan.Token.ThrowIfCancellationRequested();
            var line = body[range];
            if (range.End.Value < body.Length && !line.IsEmpty && line[^1] == '\r') line = line[..^1];
            if (line.Length > 4096) return null;

            int lineHan = 0, linePrintable = 0;
            foreach (char value in line)
            {
                if (value != '\t' && (char.GetUnicodeCategory(value) is UnicodeCategory.Control or UnicodeCategory.Format or
                    UnicodeCategory.PrivateUse or UnicodeCategory.OtherNotAssigned or UnicodeCategory.Surrogate || value == '\ufffd'))
                    return null;
                if (!char.IsWhiteSpace(value)) linePrintable++;
                if (value is >= '\u3400' and <= '\u4dbf' or >= '\u4e00' and <= '\u9fff') lineHan++;
            }
            if (linePrintable == 0) continue;
            han += lineHan;
            printable += linePrintable;
            nonemptyLines++;
            if (lineHan >= 8 && line.IndexOfAny('。', '！', '？') >= 0) proseLines++;

            int chapter = ChapterNumber(line.TrimStart());
            if (chapter == 0) continue;
            if (headings++ == 0) firstChapter = chapter;
            distinctChapters |= chapter != firstChapter;
        }
        if (!distinctChapters || han * 2 < printable || proseLines < 8 || proseLines * 4 < nonemptyLines) return null;
        return $"散装 GBK 章回文本（.arc 扩展名）。全文严格解码并逐字节回编码一致，含 {headings} 行章节标题和 {proseLines} 行中文正文。";
    }

    private static int ChapterNumber(ReadOnlySpan<char> line)
    {
        if (line.Length < 3 || line[0] != '第') return 0;
        int number = 0, digits = 0;
        foreach (char value in line[1..])
        {
            char digit = value is >= '０' and <= '９' ? (char)(value - '０' + '0') : value;
            if (!char.IsAsciiDigit(digit)) return value == '章' ? number : 0;
            if (++digits > 9) return 0;
            number = number * 10 + digit - '0';
        }
        return 0;
    }
}
