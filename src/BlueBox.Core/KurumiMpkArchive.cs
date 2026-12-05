namespace BlueBox.Core;

internal static partial class LegacyArchives
{
    private static void ReadKurumiMpk(DirectoryReader reader)
    {
        const int headerSize = 12, recordSize = 0x104;
        Check(reader.Byte(2) <= 1);
        int count = Count(reader.Dword(4));
        long payloadStart = reader.Dword(8);
        Check(payloadStart >= headerSize + 9 && payloadStart < reader.Length);
        byte[] directory = RestoreKurumiBlock(reader.Read(headerSize, checked((int)(payloadStart - headerSize)),
            LegacyCompression.MaxOutput), reader.Cancellation);
        Check(directory.Length >= count * recordSize);
        for (int i = 0; i < count; i++)
        {
            reader.Cancellation.ThrowIfCancellationRequested();
            var row = directory.AsSpan(i * recordSize, recordSize);
            long offset = payloadStart + U32(row[0xf8..]), length = U32(row[0xfc..]);
            Check(length >= 9);
            reader.Add(CString(row[..0xf8]), offset, length, Storage.KurumiMpk);
        }
    }

    private static byte[] RestoreKurumiBlock(ReadOnlySpan<byte> stored, CancellationToken token)
    {
        Check(stored.Length >= 9);
        uint length = U32Be(stored);
        Check(length <= LegacyCompression.MaxOutput);
        if (stored[8] == 0)
        {
            Check(length <= stored.Length - 9);
            return stored.Slice(9, (int)length).ToArray();
        }
        if (length == 0) return [];
        byte[] output = new byte[(int)length];
        var bits = new BurikoBits(stored[9..]);
        int written = 0;
        while (written < output.Length)
        {
            token.ThrowIfCancellationRequested();
            int symbols = bits.Take(16);
            Check(symbols > 0);
            var lengths = ReadKurumiLengths(ref bits, 19, 5, 3);
            var literals = ReadKurumiLiterals(ref bits, lengths);
            var distances = ReadKurumiLengths(ref bits, 16, 4);
            for (int i = 0; i < symbols; i++)
            {
                if ((i & 0x3fff) == 0) token.ThrowIfCancellationRequested();
                Check(written < output.Length);
                int symbol = literals.Read(ref bits);
                if (symbol < 256)
                {
                    output[written++] = (byte)symbol;
                    continue;
                }
                int slot = distances.Read(ref bits);
                int distance = slot == 0 ? 1 : 1 + (1 << (slot - 1)) + bits.Take(slot - 1);
                int repeat = symbol - 253;
                Check(repeat <= output.Length - written);
                for (int j = 0; j < repeat; j++, written++)
                    output[written] = written >= distance ? output[written - distance] : (byte)0;
            }
        }
        return output;
    }

    private static KurumiCodes ReadKurumiLengths(ref BurikoBits bits, int alphabetSize, int width, int omitAfter = -1)
    {
        int count = bits.Take(width);
        if (count == 0) return new KurumiCodes(bits.Take(width), alphabetSize);
        Check(count <= alphabetSize);
        Span<int> lengths = stackalloc int[alphabetSize];
        lengths.Clear();
        int at = 0;
        while (at < count)
        {
            int value = bits.Take(3);
            if (value == 7)
            {
                while (bits.Take(1) != 0)
                {
                    value++;
                    Check(value <= 16);
                }
            }
            lengths[at++] = value;
            if (at == omitAfter)
            {
                at += bits.Take(2);
                Check(at <= count);
            }
        }
        return new KurumiCodes(lengths);
    }

    private static KurumiCodes ReadKurumiLiterals(ref BurikoBits bits, KurumiCodes lengths)
    {
        const int literals = 510;
        int count = bits.Take(9);
        if (count == 0) return new KurumiCodes(bits.Take(9), literals);
        Check(count <= literals);
        Span<int> codes = stackalloc int[literals];
        codes.Clear();
        int at = 0;
        while (at < count)
        {
            int value = lengths.Read(ref bits);
            switch (value)
            {
                case 0: at++; break;
                case 1: at += 3 + bits.Take(4); break;
                case 2: at += 20 + bits.Take(9); break;
                default: codes[at++] = value - 2; break;
            }
            Check(at <= count);
        }
        return new KurumiCodes(codes);
    }

    private sealed class KurumiCodes
    {
        private readonly int constant = -1;
        private readonly int[] counts = [], firstCode = [], firstSymbol = [], symbols = [];

        internal KurumiCodes(int value, int alphabetSize)
        {
            Check(value < alphabetSize);
            constant = value;
        }

        internal KurumiCodes(ReadOnlySpan<int> lengths)
        {
            counts = new int[17];
            firstCode = new int[17];
            firstSymbol = new int[17];
            foreach (int length in lengths)
            {
                Check(length is >= 0 and <= 16);
                if (length > 0) counts[length]++;
            }
            int code = 0, symbolStart = 0;
            for (int n = 1; n <= 16; n++)
            {
                code = (code + counts[n - 1]) << 1;
                Check(code + counts[n] <= 1 << n);
                firstCode[n] = code;
                firstSymbol[n] = symbolStart;
                symbolStart += counts[n];
            }
            Check(code + counts[16] == 1 << 16);
            symbols = new int[symbolStart];
            Span<int> next = stackalloc int[17];
            firstSymbol.CopyTo(next);
            for (int i = 0; i < lengths.Length; i++)
            {
                int length = lengths[i];
                if (length > 0) symbols[next[length]++] = i;
            }
        }

        internal int Read(ref BurikoBits bits)
        {
            if (constant >= 0) return constant;
            int code = 0;
            for (int n = 1; n <= 16; n++)
            {
                code = (code << 1) | bits.Take(1);
                int index = code - firstCode[n];
                if ((uint)index < (uint)counts[n]) return symbols[firstSymbol[n] + index];
            }
            throw new InvalidDataException("Kurumi MPK 的码字无效");
        }
    }
}
