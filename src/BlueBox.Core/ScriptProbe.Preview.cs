using System.Buffers.Binary;
using System.Text;
using System.Text.RegularExpressions;

namespace BlueBox.Core;

internal static partial class ScriptProbe
{
    internal sealed record PreviewInfo(string HeaderHex, string[] Markers, int FramedRecords, int TextRuns, int Controls, string[] Encodings);
    private sealed record Marker(long Offset, string Value);
    private sealed record Frame(long Offset, int Length, int LengthBytes);
    private sealed record Run(long Offset, int Length, string Encoding);

    private static readonly Regex Markers = new(@"(?<![a-zA-Z])[a-zA-Z]{4,24}[0-9]{2,6}(?![0-9])",
        RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));

    internal static PreviewInfo Preview(byte[] bytes)
    {
        var data = bytes.AsSpan(0, Math.Min(4096, bytes.Length));
        return Analyze(data, 0, [], [], []);
    }

    private static PreviewInfo Analyze(ReadOnlySpan<byte> data, long at, List<Marker> markers, List<Frame> frames, List<Run> runs)
    {
        foreach (Match match in Markers.Matches(Encoding.Latin1.GetString(data)))
        {
            markers.Add(new Marker(at + match.Index, match.Value));
            if (markers.Count == 16) break;
        }
        int controls = 0, framed = 0;
        for (int pos = 0; pos < data.Length; ++pos)
        {
            if (data[pos] < 32 && data[pos] is not (9 or 10 or 13)) ++controls;
            if (pos + 4 > data.Length) continue;
            int size = BinaryPrimitives.ReadInt32LittleEndian(data[pos..]);
            if (size < 3 || size > data.Length - pos - 4) continue;
            ++framed;
            if (frames.Count < 8) frames.Add(new Frame(at + pos + 4, size, 4));
        }
        var encodings = new HashSet<string>(StringComparer.Ordinal);
        int count = 0;
        void Candidate(int start, int end, string encoding)
        {
            ++count;
            encodings.Add(encoding);
            if (runs.Count < 8) runs.Add(new Run(at + start, end - start, encoding));
        }
        for (int i = 0; i < data.Length;)
        {
            int start = i, chars = 0;
            bool wide = false;
            while (i < data.Length && Rune.DecodeFromUtf8(data[i..], out Rune r, out int n) == System.Buffers.OperationStatus.Done &&
                !Rune.IsControl(r) && r.Value != 0xFFFD)
            {
                wide |= n > 1;
                ++chars;
                i += n;
            }
            if (chars >= 4 || wide && chars >= 2) Candidate(start,i,wide ? "utf-8" : "ascii");
            ++i;
        }
        // Strictly decodable adjacent pairs with a kana cue. Binary values can overlap this
        // alphabet, so only offsets and lengths are returned, never inferred lines.
        for (int i = 0; i + 1 < data.Length;)
        {
            int start = i;
            bool kana = false;
            while (i + 1 < data.Length && data[i] is >= 0x81 and <= 0x9f or >= 0xe0 and <= 0xfc &&
                data[i+1] is >= 0x40 and <= 0x7e or >= 0x80 and <= 0xfc)
            {
                kana |= (data[i] == 0x82 && data[i+1] is >= 0x9f and <= 0xf1) ||
                    (data[i] == 0x83 && data[i+1] is >= 0x40 and <= 0x96);
                i += 2;
            }
            if (kana && i - start >= 6)
            {
                try
                {
                    _ = Japanese.GetCharCount(data[start..i]);
                    Candidate(start,i,"cp932");
                }
                catch(DecoderFallbackException) { /* Invalid pair in a binary window. */ }
            }
            ++i;
        }
        for (int endian = 0; endian <= 1; ++endian)
        for (int alignment = 0; alignment <= 1; ++alignment)
        {
            for (int p = alignment; p + 1 < data.Length;)
            {
                int first = p, highs = 0;
                bool bom = false;
                while (p + 1 < data.Length)
                {
                    int code = data[p + endian] | data[p + 1 - endian] << 8;
                    if (code == 0xFEFF) bom = true;
                    else if (code is < 32 or > 0xFFFD || char.IsSurrogate((char)code)) break;
                    if (code is >= 32 and <= 126 or >= 0x3040 and <= 0x30FF) ++highs;
                    p += 2;
                }
                if (p - first >= 6 && (bom || highs >= 3 && highs * 4 >= p - first))
                    Candidate(first,p,endian == 0 ? "utf-16le" : "utf-16be");
                p += 2;
            }
        }
        return new PreviewInfo(Convert.ToHexString(data[..Math.Min(4,data.Length)]),
            markers.Select(x=>x.Value).Distinct(StringComparer.Ordinal).ToArray(), framed, count, controls, encodings.ToArray());
    }

    private static readonly Encoding Japanese = CodePagesEncodingProvider.Instance.GetEncoding(
        932, EncoderFallback.ExceptionFallback,DecoderFallback.ExceptionFallback)!;
}
