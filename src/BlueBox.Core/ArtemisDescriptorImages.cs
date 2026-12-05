using System.Globalization;
using System.Text;

namespace BlueBox.Core;

internal static partial class LegacyPictures
{
    private static bool ArtemisDescriptorHeader(ReadOnlySpan<byte> data)
    {
        if (data.StartsWith(new byte[] {0xEF,0xBB,0xBF})) data = data[3..];
        while (!data.IsEmpty && data[0] is (byte)' ' or (byte)'\t' or (byte)'\r' or (byte)'\n') data = data[1..];
        if (!data.StartsWith("ipt"u8)) return false;
        data = data[3..];
        while (!data.IsEmpty && data[0] is (byte)' ' or (byte)'\t' or (byte)'\r' or (byte)'\n') data = data[1..];
        return data.StartsWith("="u8);
    }

    internal static (byte[] Body, string Ext) ReadArtemisIpt(byte[] input, string directory,
        CancellationToken token, out int x, out int y) =>
        ReadArtemisIpt(input, name => ReadDescriptorPeer(directory, name, token), token, out x, out y, out _, out _);

    internal static (byte[] Body, string Ext) ReadArtemisIpt(byte[] input, Func<string, byte[]> readPeer,
        CancellationToken token, out int x, out int y, out int width, out int height,
        long tilePixelBudget = long.MaxValue, bool requireVisibleTile = false)
    {
        Need(input.Length <= 128 * 1024 && ArtemisDescriptorHeader(input));
        string text;
        try { text = new UTF8Encoding(false, true).GetString(input); }
        catch (DecoderFallbackException) { text = DataJson.Japanese.GetString(input); }
        var parser = new ArtemisParser(text.AsSpan().TrimStart('\uFEFF'));
        var root = parser.Read();
        string mode = ArtemisField<string>(root, "mode");
        Need(mode is "cut" or "diff");
        var baseNode = ArtemisField<ArtemisNode>(root, "base");
        width = ArtemisField<int>(baseNode, "w");
        height = ArtemisField<int>(baseNode, "h");
        x = ArtemisField<int>(baseNode, "x");
        y = ArtemisField<int>(baseNode, "y");
        int count = PixelCount(width, height);
        bool diff = mode == "diff";
        Need(baseNode.Values.Count > 0 && baseNode.Values[0] is string && (diff || root.Values.Count > 0));
        var canvas = new byte[count * 4];
        bool hasVisibleTile = diff;
        if (diff)
        {
            var picture = ReadTile((string)baseNode.Values[0]);
            CopyDescriptorLayer(canvas, width, height, picture, 0, 0, false, false, token);
        }
        foreach (var value in root.Values)
        {
            token.ThrowIfCancellationRequested();
            Need(value is ArtemisNode);
            var node = (ArtemisNode)value;
            _ = ArtemisField<int>(node, "id");
            int tx = ArtemisField<int>(node, "x"), ty = ArtemisField<int>(node, "y");
            Need(tx >= 0 && ty >= 0);
            string file = ArtemisField<string>(node, "file");
            if (tx >= width || ty >= height) continue;
            var tile = ReadTile(file);
            CopyDescriptorLayer(canvas, width, height, tile, tx, ty, true, false, token);
            hasVisibleTile = true;
        }
        if (requireVisibleTile && !hasVisibleTile) throw new InvalidDataException("IPT 未引用画布内可核验的图块。");
        if (diff)
        {
            for (int i = 3; i < canvas.Length; i += 4)
            {
                if ((i & 0xFFFF) == 3) token.ThrowIfCancellationRequested();
                canvas[i] = 255;
            }
        }
        return Encode(width, height, canvas, token);

        PgdRaster ReadTile(string name)
        {
            var tile = ReadArtemisTile(readPeer, name, token);
            tilePixelBudget -= (long)tile.Width * tile.Height;
            Need(tilePixelBudget >= 0);
            return tile;
        }
    }

    private static PgdRaster ReadArtemisTile(Func<string, byte[]> readPeer, string name, CancellationToken token)
    {
        var source = readPeer(name + ".png");
        string? tag = WrappedPictures.Candidate(source.AsSpan(0, Math.Min(96, source.Length)), ".png", source.Length);
        Need(tag == "PNG" || tag != null && WrappedPictures.Owner(tag) == "ArcFormats|GameRes.Formats.Artemis.ImageNekoPNG");
        var (png, extension) = WrappedPictures.Restore(source, tag!, ".png", token);
        Need(extension == ".png");
        return WrappedPictures.DecodePngPixels(png, token);
    }

    private static T ArtemisField<T>(ArtemisNode node, string name)
    {
        Need(node.Fields.TryGetValue(name, out var value) && value is T);
        return (T)value!;
    }

    private sealed class ArtemisNode
    {
        internal Dictionary<string, object> Fields { get; } = new(StringComparer.Ordinal);
        internal List<object> Values { get; } = [];
    }

    private ref struct ArtemisParser(ReadOnlySpan<char> text)
    {
        private readonly ReadOnlySpan<char> body = text;
        private int pos;

        internal ArtemisNode Read()
        {
            Need(Identifier() == "ipt" && Eat('='));
            var root = Object(0);
            Need(Peek() == '\0' && pos == body.Length);
            return root;
        }

        private ArtemisNode Object(int depth)
        {
            Need(depth <= 8 && Eat('{'));
            var node = new ArtemisNode();
            int members = 0;
            while (!Eat('}'))
            {
                Need(++members <= 4096);
                if (char.IsAsciiLetter(Peek()))
                {
                    string key = Identifier();
                    Need(Eat('=') && node.Fields.TryAdd(key, Value(depth)));
                }
                else
                {
                    node.Values.Add(Value(depth));
                }
                if (!Eat(','))
                {
                    Need(Eat('}'));
                    break;
                }
            }
            return node;
        }

        private object Value(int depth)
        {
            char c = Peek();
            if (c == '{') return Object(depth + 1);
            if (c == '"') return Quoted();
            int start = pos;
            if (c == '-') pos++;
            while (pos < body.Length && char.IsAsciiDigit(body[pos])) pos++;
            Need(int.TryParse(body[start..pos], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out int n));
            return n;
        }

        private string Quoted()
        {
            pos++;
            var value = new StringBuilder();
            while (pos < body.Length)
            {
                char c = body[pos++];
                if (c == '"') return value.ToString();
                if (c == '\\')
                {
                    Need(pos < body.Length);
                    c = body[pos++];
                    Need(c is '"' or '\\');
                }
                Need(c != '\0' && c is not ('\r' or '\n') && value.Length < 1024);
                value.Append(c);
            }
            throw new InvalidDataException("Artemis 图块文件名缺少结束引号。");
        }

        private string Identifier()
        {
            Peek();
            int start = pos;
            while (pos < body.Length && char.IsAsciiLetter(body[pos])) pos++;
            Need(pos > start);
            return body[start..pos].ToString();
        }

        private bool Eat(char expected)
        {
            if (Peek() != expected) return false;
            pos++;
            return true;
        }

        private char Peek()
        {
            while (pos < body.Length && char.IsWhiteSpace(body[pos])) pos++;
            return pos == body.Length ? '\0' : body[pos];
        }
    }
}
