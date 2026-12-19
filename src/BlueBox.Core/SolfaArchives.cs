// Format reference: GARbro2 v2.0.0, GameRes.Formats.Solfa (MIT).
using System.Buffers.Binary;
using System.Text;
using System.Text.Json;

namespace BlueBox.Core;

internal static partial class LegacyArchives
{
    private const int Sec4HeaderSize = 108;
    private const int Sec4MaxRows = 65_536;
    private const int Sec4MaxText = 2 * 1024 * 1024;

    private static void ReadSolfaSec4(DirectoryReader reader)
    {
        byte[] header = reader.Read(0, Sec4HeaderSize);
        uint version = U32(header.AsSpan(4));
        long blobOffset = U32(header.AsSpan(104));
        uint blobSize = U32(header.AsSpan(84));
        Check(At(header, "SEC4"u8) && version is >= 0x57e40 and <= 0x57e43 &&
            blobOffset >= Sec4HeaderSize && blobSize <= 4 * 1024 * 1024);
        byte[] blob = reader.Read(blobOffset, (int)blobSize);

        int totalRows = 0, textLength = 0;
        var strings = new Dictionary<uint, string?>();
        uint classPointer = U32(header.AsSpan(12));
        string? className = ReferencedString(classPointer);
        var pointers = new Sec4Pointer[7];
        for (int i = 0; i < pointers.Length; i++)
        {
            uint pointer = U32(header.AsSpan(16 + 4 * i));
            pointers[i] = new($"Pointer[{i}]", Hex(pointer), ReferencedString(pointer));
        }

        var first = ReadArray(0);
        var second = ReadArray(1);
        var third = ReadArray(2);
        var blobStrings = new List<Sec4String>();
        for (int at = 0; at < blob.Length;)
        {
            reader.Cancellation.ThrowIfCancellationRequested();
            int length = blob.AsSpan(at).IndexOf((byte)0);
            if (length < 0) break;
            if (length is >= 2 and <= 4096 && DecodeString(blob.AsSpan(at, length)) is { Length: >= 2 } value)
            {
                Check(blobStrings.Count < Sec4MaxRows);
                AddText(value);
                blobStrings.Add(new(Hex(blobOffset + at), Hex(at), value));
            }
            at += length + 1;
        }

        reader.Memory("metadata.json", JsonSerializer.SerializeToUtf8Bytes(new
        {
            Version = Value(version),
            ClassNamePointer = Hex(classPointer),
            ClassName = className,
            HeaderPointers = pointers,
            Array1 = first,
            Array2 = second,
            Array3 = third,
            DataBlobStrings = blobStrings
        }));

        Sec4Row[] ReadArray(int section)
        {
            uint count = U32(header.AsSpan(72 + 4 * section));
            long offset = U32(header.AsSpan(92 + 4 * section));
            Check(count <= Sec4MaxRows - totalRows);
            if (count == 0) return [];
            int size = 12 * (int)count;
            Check(offset >= Sec4HeaderSize && (offset + size <= blobOffset || offset >= blobOffset + blobSize));
            byte[] table = reader.Read(offset, size);
            totalRows += (int)count;
            var rows = new Sec4Row[count];
            for (int i = 0; i < rows.Length; i++)
            {
                reader.Cancellation.ThrowIfCancellationRequested();
                var row = table.AsSpan(12 * i, 12);
                uint pointer = U32(row[8..]);
                rows[i] = new(i, Value(U32(row)), Value(U32(row[4..])), Hex(pointer), ReferencedString(pointer));
            }
            return rows;
        }

        string? ReferencedString(uint pointer)
        {
            if (pointer >= blob.Length) return null;
            if (!strings.TryGetValue(pointer, out var text))
            {
                var data = blob.AsSpan((int)pointer, Math.Min(4097, blob.Length - (int)pointer));
                int end = data.IndexOf((byte)0);
                text = end > 0 ? DecodeString(data[..end]) : null;
                strings.Add(pointer, text);
            }
            if (text != null) AddText(text);
            return text;
        }

        void AddText(string text)
        {
            textLength += text.Length;
            Check(textLength <= Sec4MaxText);
        }

        static string? DecodeString(ReadOnlySpan<byte> data)
        {
            try
            {
                string text = Japanese.GetString(data);
                return !string.IsNullOrWhiteSpace(text) && text.All(ch => !char.IsControl(ch)) ? text : null;
            }
            catch (DecoderFallbackException) { return null; }
        }

        static string Hex(long value) => $"0x{value:X8}";
        static string Value(uint value) => FormattableString.Invariant($"0x{value:X8} ({value})");
    }

    private sealed record Sec4Pointer(string Name, string RawValue, string? PointsToString);
    private sealed record Sec4Row(int Index, string Field1, string Field2, string Pointer, string? PointsToString);
    private sealed record Sec4String(string Offset, string RelativeOffset, string Value);

    private static void ReadSolfaSgf(DirectoryReader reader)
    {
        var header = reader.Read(0, 8);
        Check(At(header, "SGF0"u8) && U32(header.AsSpan(4)) is > 0 and <= 1000);
        int count = (int)U32(header.AsSpan(4));
        long data = 8 + 4L * count;
        byte[] table = reader.Read(8, count * 4);
        var offsets = new long[count];
        for (int i = 0; i < count; i++) offsets[i] = data + U32(table.AsSpan(4 * i));
        long[] starts = offsets.Distinct().Order().ToArray();
        var frames = new Dictionary<long, (long Length, bool Packed)>(starts.Length);
        for (int i = 0; i < starts.Length; i++)
        {
            long start = starts[i], end = i + 1 < starts.Length ? starts[i + 1] : reader.Length;
            var frame = reader.Read(start, 48);
            Check(end - start >= 48 && LegacyPictures.SolfaSgfHeader(frame, end - start));
            bool packed = (frame[0] & 2) != 0;
            long length = packed ? end - start : 48L + U32(frame.AsSpan(12)) + U32(frame.AsSpan(8));
            Check(length <= LegacyPictures.MaxBytes);
            frames.Add(start, (length, packed));
        }
        for (int i = 0; i < count; i++)
        {
            var frame = frames[offsets[i]];
            reader.Add(FormattableString.Invariant($"image_{i:D4}.sgf"), offsets[i], frame.Length,
                frame.Packed ? Storage.SolfaSgfFrame : Storage.Plain, role: "image");
        }
    }

    private static byte[] RestoreSolfaSgfFrame(byte[] source, CancellationToken token)
    {
        Check(LegacyPictures.SolfaSgfHeader(source, source.Length) && (source[0] & 2) != 0);
        int size = (int)U32(source.AsSpan(8));
        int start = 48 + (int)U32(source.AsSpan(12));
        var restored = new byte[48 + size];
        source.AsSpan(0, 48).CopyTo(restored);
        restored[0] &= 0xfd;
        BinaryPrimitives.WriteUInt32LittleEndian(restored.AsSpan(12), 0);
        ExpandSasIar(source.AsSpan(start), restored.AsSpan(48), token);
        return restored;
    }

    internal static byte[] ExpandSolfaSgf(byte[] source, CancellationToken token) => RestoreSolfaSgfFrame(source, token);
}
