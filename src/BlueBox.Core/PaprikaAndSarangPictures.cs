namespace BlueBox.Core;

internal static partial class LegacyPictures
{
    private static bool PaprikaNpHeader(ReadOnlySpan<byte> head, long length) =>
        head.Length >= 16 && head.StartsWith("NP"u8) && U(head, 2) > 0 && I(head, 4) > 0 && I(head, 8) > 0 &&
        I(head, 12) >= 16 && I(head, 12) <= length - 9;

    private static (byte[] Body, string Ext) ReadPaprikaNp(ReadOnlySpan<byte> data, CancellationToken token)
    {
        Need(PaprikaNpHeader(data, data.Length));
        int width = I(data, 4), height = I(data, 8), count = PixelCount(width, height), start = I(data, 12);
        int size = I(data, start);
        Need(size == 28 + count * 3 && size <= MaxBytes);
        var output = new byte[size];

        Span<int> symbols = stackalloc int[274];
        int used = 0;
        for (int s = 256; s < 272; s++) symbols[used++] = s;
        symbols[used++] = 0;
        symbols[used++] = 0x20;
        symbols[used++] = 0x30;
        symbols[used++] = 0xff;
        for (int s = 1; s < 255; s++)
            if (s != 0x20 && s != 0x30) symbols[used++] = s;
        symbols[272] = 272;
        symbols[273] = 273;
        Span<int> widths = stackalloc int[] { 2,3,3,4,4,4,4,4,4,4,4,4,4,5,5,5 };
        Span<int> offsets = stackalloc int[16];
        SetPaprikaOffsets(widths, offsets);

        var bits = new BurikoBits(data[(start + 8)..]);
        var window = new byte[65536];
        int frame = 0;
        for (int dst = 0, packets = 0; dst < output.Length; packets++)
        {
            if ((packets & 0xfff) == 0) token.ThrowIfCancellationRequested();
            int bank = bits.Take(4);
            int index = offsets[bank] + bits.Take(widths[bank]);
            Need(index < symbols.Length);
            int symbol = symbols[index];
            if (symbol < 256)
            {
                output[dst++] = window[frame++ & 65535] = (byte)symbol;
                continue;
            }
            if (symbol == 273)
            {
                bits.Align();
                continue;
            }
            if (symbol == 272)
            {
                // The reference rebuild keeps slot zero and sorts the remaining symbol IDs descending.
                for (int i = 1; i < symbols.Length; i++) symbols[i] = 274 - i;
                int bitsPerBank = 0;
                for (int i = 0; i < widths.Length; i++)
                {
                    while (bits.Take(1) == 0) Need(++bitsPerBank <= 8);
                    widths[i] = bitsPerBank;
                }
                SetPaprikaOffsets(widths, offsets);
                continue;
            }

            int countBits = symbol - 263;
            int length = symbol < 264 ? symbol - 252 : 10 + (1 << countBits) + bits.Take(countBits);
            int range = bits.Take(3);
            int distance = bits.Take(9 + Math.Max(0, range - 1));
            if (range > 0) distance += 512 << (range - 1);
            Need(length <= output.Length - dst - 4);
            int source = frame - distance, fromWindow = Math.Min(length, distance);
            for (int i = 0; i < fromWindow; i++)
                output[dst + i] = window[(source + i) & 65535];
            for (int i = fromWindow; i < length; i++)
                output[dst + i] = output[dst + i - distance];

            // A reference writes its bytes, advances another four output bytes, and updates
            // the window with the leading value. These intervals are zero-filled in the reference.
            for (int i = 0; i < length; i++) window[frame++ & 65535] = output[dst];
            dst += length + 4;
        }
        return Raster(width, height, output.AsSpan(28), 3, false, false, token);
    }

    private static void SetPaprikaOffsets(ReadOnlySpan<int> widths, Span<int> offsets)
    {
        for (int i = 0, first = 0; i < offsets.Length; i++)
        {
            offsets[i] = first;
            first += 1 << widths[i];
        }
    }

    private static bool SarangAbcHeader(ReadOnlySpan<byte> head, long length)
    {
        if (head.Length < 8 || length <= 8 || I(head, 0) is < 0x38 or > MaxBytes) return false;
        int stamp = I(head, 4);
        return (stamp & 0xffff) == 0x1321 || stamp == 0x620a1122;
    }

    private static (byte[] Body, string Ext) ReadSarangAbc(ReadOnlySpan<byte> source, CancellationToken token)
    {
        Need(SarangAbcHeader(source, source.Length));
        var payload = new byte[I(source, 0)];
        var bits = new BurikoBits(source[4..]);
        var dictionary = new SarangPhrases();
        Span<byte> work = stackalloc byte[100];
        int last = SarangPhrases.NoCode, lastSize = 0;
        for (int dst = 0; dst < payload.Length;)
        {
            if ((dst & 0xfff) < work.Length) token.ThrowIfCancellationRequested();
            int code = bits.Take(1) == 0 ? bits.Take(8) : 256 + bits.Take(dictionary.CodeWidth);
            var phrase = dictionary.Expand(code, work);
            int take = Math.Min(phrase.Length, payload.Length - dst);
            phrase[..take].CopyTo(payload.AsSpan(dst));
            dst += take;
            if (dst == payload.Length) break;
            dictionary.Extend(last, lastSize, phrase);
            last = code;
            lastSize = phrase.Length;
        }

        if (payload.AsSpan().StartsWith("DDS "u8)) return DdsTexture(payload, token);
        Need(payload.AsSpan().StartsWith("BM"u8) && I(payload, 2) == payload.Length);
        int dib = I(payload, 14), pixels = I(payload, 10);
        Need(dib >= 12 && dib <= payload.Length - 14 && pixels >= dib + 14 && pixels < payload.Length);
        return (payload, ".bmp");
    }

    private sealed class SarangPhrases
    {
        internal const int NoCode = 4096;
        private readonly byte[] symbols = new byte[NoCode];
        private readonly int[] prefix = new int[NoCode];
        private readonly int[] firstChild = new int[NoCode];
        private readonly int[] laterSibling = new int[NoCode];
        private readonly int[] earlierSibling = new int[NoCode];
        private readonly int[] older = new int[NoCode];
        private readonly int[] newer = new int[NoCode];
        private int oldest = NoCode, newest = NoCode, next = 256;

        internal SarangPhrases()
        {
            Array.Fill(firstChild, NoCode);
            for (int i = 0; i < 256; i++)
            {
                prefix[i] = NoCode;
                symbols[i] = (byte)i;
            }
        }

        internal int CodeWidth => next < 258 ? 1 : System.Numerics.BitOperations.Log2((uint)(next - 256)) + 1;

        internal Span<byte> Expand(int code, Span<byte> work)
        {
            int pos = work.Length;
            while (code != NoCode)
            {
                Need((uint)code < (uint)next && pos > 0);
                if (code >= 256 && code != newest)
                {
                    RemoveFromRecency(code);
                    PlaceAfter(code, newest);
                }
                work[--pos] = symbols[code];
                code = prefix[code];
            }
            return work[pos..];
        }

        internal void Extend(int code, int length, ReadOnlySpan<byte> tail)
        {
            if (code == NoCode) return;
            foreach (byte value in tail)
            {
                if (++length > 100) break;
                int child = firstChild[code];
                while (child != NoCode && symbols[child] != value) child = laterSibling[child];
                if (child == NoCode)
                {
                    if (next < NoCode)
                        child = next++;
                    else
                    {
                        child = oldest;
                        Need(child != NoCode);
                        if (child == code) return;
                        RemoveFromRecency(child);
                        RemoveFromPrefix(child);
                    }

                    prefix[child] = code;
                    symbols[child] = value;
                    firstChild[child] = NoCode;
                    earlierSibling[child] = NoCode;
                    int sibling = firstChild[code];
                    laterSibling[child] = sibling;
                    if (sibling != NoCode) earlierSibling[sibling] = child;
                    firstChild[code] = child;
                    PlaceAfter(child, code < 256 ? newest : older[code]);
                }
                code = child;
            }
        }

        private void RemoveFromPrefix(int code)
        {
            int left = earlierSibling[code], right = laterSibling[code];
            if (left == NoCode) firstChild[prefix[code]] = right;
            else laterSibling[left] = right;
            if (right != NoCode) earlierSibling[right] = left;
        }

        private void RemoveFromRecency(int code)
        {
            int left = older[code], right = newer[code];
            if (left == NoCode) oldest = right;
            else newer[left] = right;
            if (right == NoCode) newest = left;
            else older[right] = left;
        }

        private void PlaceAfter(int code, int prior)
        {
            int after = prior == NoCode ? oldest : newer[prior];
            older[code] = prior;
            newer[code] = after;
            if (prior == NoCode) oldest = code;
            else newer[prior] = code;
            if (after == NoCode) newest = code;
            else older[after] = code;
        }
    }
}
