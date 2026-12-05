using System.Buffers.Binary;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace BlueBox.Core;

[Flags]
internal enum SiglusStringEncoding { None = 0, Plain = 1, IndexedXor = 2, Either = Plain | IndexedXor }

internal sealed class SiglusCompiledScene
{
    // Section fields and 16-bit string mask are documented by SiglusSceneScriptUtility.
    // https://github.com/Jirehlov/SiglusSceneScriptUtility/blob/main/src/siglus_ssu/const.py
    private const int HeaderSize = 132;
    private const int MaxSceneBytes = 64 * 1024 * 1024;
    private const int MaxTableEntries = 250_000;
    private const int StringXorMultiplier = 28_807;
    private static readonly UnicodeEncoding Utf16 = new(false, false, true);
    private readonly string[]? plainStrings;
    private readonly string[]? maskedStrings;
    private readonly int[] stringOffsets;
    private readonly byte[] structureHash;

    internal int CodeOffset { get; }
    internal SiglusStringEncoding StringEncodings { get; }
    internal IReadOnlyList<SiglusSceneEvent> Events { get; }

    private SiglusCompiledScene(int codeOffset, string[]? plain, string[]? masked, int[] stringOffsets,
        byte[] structureHash, List<SiglusSceneEvent> events)
    {
        CodeOffset = codeOffset;
        plainStrings = plain;
        maskedStrings = masked;
        StringEncodings = (plain == null ? 0 : SiglusStringEncoding.Plain) |
            (masked == null ? 0 : SiglusStringEncoding.IndexedXor);
        this.stringOffsets = stringOffsets;
        this.structureHash = structureHash;
        Events = events;
    }

    internal bool MatchesStructure(SiglusCompiledScene other) => structureHash.AsSpan().SequenceEqual(other.structureHash);

    internal string? TextAt(int slot, SiglusStringEncoding encoding)
    {
        if ((uint)slot >= (uint)stringOffsets.Length) return null;
        return (StringEncodings & encoding) switch
        {
            SiglusStringEncoding.Plain => plainStrings![slot],
            SiglusStringEncoding.IndexedXor => maskedStrings![slot],
            SiglusStringEncoding.Either when plainStrings![slot] == maskedStrings![slot] => plainStrings[slot],
            _ => null,
        };
    }

    internal int StringOffset(int slot) => stringOffsets[slot];

    internal static bool IsValid(ReadOnlySpan<byte> bytes) => TryParse(bytes, out _, out _);

    internal static bool TryParse(ReadOnlySpan<byte> bytes, [NotNullWhen(true)] out SiglusCompiledScene? scene, out string diagnostic)
    {
        scene = null;
        diagnostic = "编译场景头或区段范围无效。";
        if (bytes.Length is < HeaderSize or > MaxSceneBytes || Integer(bytes, 0) != HeaderSize) return false;

        Span<int> h = stackalloc int[HeaderSize / 4];
        for (int i = 1; i < h.Length; i++) h[i] = Integer(bytes, i * 4);
        if (h[2] == 0 || h[4] != h[6] || h[16] != h[18] || h[22] != h[24] || h[26] != h[28]) return false;

        // These sections have fixed-width rows. The four UTF-16 blobs are bounded by their index tables.
        ReadOnlySpan<int> widths = [1, 8, 0, 4, 4, 8, 8, 8, 0, 4, 8, 0, 8, 0, 4, 4];
        Span<int> sectionLengths = stackalloc int[widths.Length];
        var sections = new List<Section>(widths.Length);
        for (int i = 0; i < widths.Length; i++)
        {
            int offset = h[i * 2 + 1], count = h[i * 2 + 2], width = widths[i];
            long length = (long)count * width;
            if (offset < 0 || offset > bytes.Length || count < 0 || (width != 1 && count > MaxTableEntries) ||
                length > bytes.Length - offset || (count > 0 && offset < HeaderSize)) return false;
            sectionLengths[i] = (int)length;
            if (length > 0) sections.Add(new(offset, (int)length));
        }

        if (!StringRanges(bytes, h[3], h[4], h[5], sections, out var textRanges, out _)) return false;
        ReadOnlySpan<int> nameTables = [15, 21, 25];
        foreach (int field in nameTables)
        {
            if (!StringRanges(bytes, h[field], h[field + 1], h[field + 2], sections, out var nameRanges, out int blobLength) ||
                ReadStrings(bytes, nameRanges, 0) == null) return false;
            sectionLengths[(field + 1) / 2] = blobLength;
        }
        if (!Disjoint(sections)) return false;

        int[] labels = Values(bytes, h[7], h[8]), zLabels = Values(bytes, h[9], h[10]),
            commandLabels = Values(bytes, h[11] + (h[12] > 0 ? 4 : 0), h[12], 8),
            nameSlots = Values(bytes, h[29], h[30]), readFlags = Values(bytes, h[31], h[32]);
        if (nameSlots.Any(slot => (uint)slot >= (uint)textRanges.Length) || readFlags.Any(line => line < 0)) return false;

        diagnostic = "字符串表未通过严格 UTF-16LE 校验。";
        string[]? masked = ReadStrings(bytes, textRanges, StringXorMultiplier);
        string[]? plain = ReadStrings(bytes, textRanges, 0);
        if (masked == null && plain == null) return false;

        var code = bytes.Slice(h[1], h[2]);
        if (!SiglusBytecode.TryRead(code, labels, zLabels, commandLabels, readFlags, textRanges.Length,
            flaglessGlobalKoe: false, out var events, out diagnostic))
        {
            // The documented unmasked profile 8 leaves the global KOE flag suffix out.
            // The alternate layout still has to account for every read flag and the entire opcode stream.
            if (plain == null || !SiglusBytecode.TryRead(code, labels, zLabels, commandLabels, readFlags, textRanges.Length,
                flaglessGlobalKoe: true, out events, out diagnostic)) return false;
        }

        // Dialogue translations can move data blocks and alter UTF-16 lengths. Relative bytecode,
        // every literal slot operand and the non-text tables must nevertheless remain identical.
        using var structure = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        AppendStructure(structure, bytes.Slice(16, 4));
        AppendStructure(structure, code);
        for (int i = 3; i < widths.Length; i++)
            AppendStructure(structure, bytes.Slice(h[1 + 2 * i], sectionLengths[i]));

        scene = new(h[1], plain, masked, textRanges.Select(range => range.Offset).ToArray(),
            structure.GetHashAndReset(), events);
        diagnostic = "";
        return true;
    }

    private static void AppendStructure(IncrementalHash hash, ReadOnlySpan<byte> data)
    {
        Span<byte> size = stackalloc byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(size, data.Length);
        hash.AppendData(size);
        hash.AppendData(data);
    }

    private static int[] Values(ReadOnlySpan<byte> data, int offset, int count, int stride = 4)
    {
        var result = new int[count];
        for (int i = 0; i < result.Length; i++) result[i] = Integer(data, offset + i * stride);
        return result;
    }

    private static bool StringRanges(ReadOnlySpan<byte> data, int table, int count, int start,
        List<Section> sections, out Section[] result, out int blobLength)
    {
        result = new Section[count];
        blobLength = 0;
        int end = start;
        var occupied = new List<Section>(count);
        for (int i = 0; i < count; i++)
        {
            long offset = start + 2L * Integer(data, table + i * 8);
            long length = 2L * Integer(data, table + i * 8 + 4);
            if (offset < start || offset > data.Length || length < 0 || length > data.Length - offset) return false;
            var range = new Section((int)offset, (int)length);
            result[i] = range;
            if (length > 0) occupied.Add(range);
            end = Math.Max(end, range.End);
        }
        if (!Disjoint(occupied)) return false;
        blobLength = end - start;
        if (blobLength > 0) sections.Add(new(start, blobLength));
        return true;
    }

    private static bool Disjoint(List<Section> sections)
    {
        sections.Sort(static (a, b) => a.Offset.CompareTo(b.Offset));
        for (int i = 1; i < sections.Count; i++)
            if (sections[i].Offset < sections[i - 1].End) return false;
        return true;
    }

    private static string[]? ReadStrings(ReadOnlySpan<byte> bytes, Section[] ranges, int multiplier)
    {
        var values = new string[ranges.Length];
        var scratch = new byte[ranges.Length == 0 || multiplier == 0 ? 0 : ranges.Max(range => range.Length)];
        try
        {
            for (int slot = 0; slot < ranges.Length; slot++)
            {
                var source = bytes.Slice(ranges[slot].Offset, ranges[slot].Length);
                ushort mask = unchecked((ushort)(multiplier * slot));
                if (mask != 0)
                {
                    var decoded = scratch.AsSpan(0, source.Length);
                    source.CopyTo(decoded);
                    foreach (ref ushort unit in MemoryMarshal.Cast<byte, ushort>(decoded))
                        unit ^= BitConverter.IsLittleEndian ? mask : BinaryPrimitives.ReverseEndianness(mask);
                    source = decoded;
                }
                string value = Utf16.GetString(source);
                if (value.Any(c => (char.IsControl(c) && c is not ('\t' or '\r' or '\n')) || c is '\ufffe' or '\uffff'))
                    return null;
                values[slot] = value;
            }
            return values;
        }
        catch (DecoderFallbackException) { return null; }
    }

    private static int Integer(ReadOnlySpan<byte> bytes, int offset) => BinaryPrimitives.ReadInt32LittleEndian(bytes[offset..]);

    private readonly record struct Section(int Offset, int Length)
    {
        internal int End => Offset + Length;
    }
}
