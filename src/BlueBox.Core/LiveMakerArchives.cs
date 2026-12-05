using System.Buffers.Binary;
using System.Globalization;
using System.Numerics;
using System.Reflection.PortableExecutable;

namespace BlueBox.Core;

internal static partial class LegacyArchives
{
    private const int VffHeaderSize = 10;
    private const int VffFooterSize = 6;
    private const int VffMaxNameBytes = 256;

    private static bool IsLiveMakerExecutable(string path) =>
        Path.GetExtension(path).Equals(".exe", StringComparison.OrdinalIgnoreCase);

    private static bool LiveMakerVolumeCandidate(ScanFile file, ReadOnlySpan<byte> head)
    {
        if (file.Extension == ".dat")
            return head.StartsWith("vff\0"u8) || File.Exists(Path.ChangeExtension(file.Path, ".ext"));
        if (!head.StartsWith("MZ"u8)) return false;
        try
        {
            using var source = File.OpenRead(file.Path);
            return TryLocateLiveMakerVffOverlay(source, out _);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
    }

    internal static bool TryLocateLiveMakerVffOverlay(Stream source, out long origin) =>
        TryLocateLiveMakerVffOverlay(source, out origin, out _);

    private static bool TryLocateLiveMakerVffOverlay(Stream source, out long origin, out long end)
    {
        origin = end = 0;
        if (!source.CanRead || !source.CanSeek || source.Length < 64 + VffHeaderSize) return false;
        long length = source.Length, saved = source.Position;
        try
        {
            Span<byte> header = stackalloc byte[VffHeaderSize];
            source.Position = 0;
            source.ReadExactly(header[..2]);
            if (!header[..2].SequenceEqual("MZ"u8)) return false;
            source.Position = 0;
            using var image = new PEReader(source, PEStreamOptions.LeaveOpen, (int)Math.Min(length, int.MaxValue));
            var headers = image.PEHeaders;
            if (headers.PEHeader is not { } pe || headers.SectionHeaders.Length is < 1 or > 96) return false;
            long headerEnd = (uint)pe.SizeOfHeaders;
            long sectionTableEnd = (long)headers.PEHeaderStartOffset + headers.CoffHeader.SizeOfOptionalHeader +
                40L * headers.SectionHeaders.Length;
            if (headerEnd < sectionTableEnd || headerEnd > length) return false;

            long imageEnd = headerEnd;
            foreach (var section in headers.SectionHeaders)
            {
                long size = (uint)section.SizeOfRawData, start = (uint)section.PointerToRawData;
                if (size == 0) continue;
                if (start < headerEnd || size > length - start) return false;
                imageEnd = Math.Max(imageEnd, start + size);
            }
            var certificate = pe.CertificateTableDirectory;
            if (certificate.Size != 0)
            {
                // This data directory stores a file offset.
                long start = (uint)certificate.RelativeVirtualAddress, size = (uint)certificate.Size;
                if (start < imageEnd || size > length - start) return false;
                imageEnd = start + size;
            }

            Span<byte> footer = stackalloc byte[VffFooterSize];
            source.Position = length - footer.Length;
            source.ReadExactly(footer);
            if (footer[4..].SequenceEqual("lv"u8))
            {
                long pointer = U32(footer), footerAt = length - footer.Length;
                if (pointer >= imageEnd && HasLiveMakerVffHeader(source, pointer, footerAt, header))
                {
                    origin = pointer;
                    end = footerAt;
                    return true;
                }
            }
            // The section-end fallback uses the same overlay alignment as GARbro.
            long startAt = (imageEnd + 15) & ~15L;
            if (!HasLiveMakerVffHeader(source, startAt, length, header)) return false;
            origin = startAt;
            end = length;
            return true;
        }
        catch (Exception e) when (e is IOException or BadImageFormatException) { return false; }
        finally { source.Position = saved; }
    }

    private static bool HasLiveMakerVffHeader(Stream source, long start, long end, Span<byte> header)
    {
        if (start > end - header.Length) return false;
        source.Position = start;
        source.ReadExactly(header);
        long count = U32(header[6..]);
        return header.StartsWith("vff\0"u8) && count is >= 1 and <= 200000 && VffHeaderSize + 8 + 14 * count <= end - start;
    }

    private static IEnumerable<string> LiveMakerVolumeFiles(string path)
    {
        for (int i = 1; i < 100; i++)
        {
            string part = Path.ChangeExtension(path, i.ToString("D3", CultureInfo.InvariantCulture));
            if (!File.Exists(part)) yield break;
            yield return part;
        }
    }

    private static IEnumerable<string> LiveMakerCompanions(string path)
    {
        if (IsLiveMakerExecutable(path)) yield break;
        string index = Path.ChangeExtension(path, ".ext");
        if (File.Exists(index)) yield return index;
        foreach (string part in LiveMakerVolumeFiles(path)) yield return part;
    }

    private static void ReadLiveMakerVf(DirectoryReader reader)
    {
        const int maxIndex = 32 * 1024 * 1024;
        bool overlay = IsLiveMakerExecutable(reader.PathName);
        long origin = 0, bodyEnd = reader.Length;
        if (overlay) Check(TryLocateLiveMakerVffOverlay(reader.SourceStream, out origin, out bodyEnd));
        bool embedded = overlay || reader.Length >= 4 && reader.Dword(0) == 0x00666676;
        byte[] index;
        if (embedded)
        {
            int countAtHeader = Count(reader.Dword(origin + 6));
            const int maxRow = 4 + VffMaxNameBytes + 8 + 1;
            long indexLimit = Math.Min(maxIndex, VffHeaderSize + 8L + maxRow * (long)countAtHeader);
            index = reader.Read(origin, (int)Math.Min(bodyEnd - origin, indexLimit));
        }
        else
        {
            var path = Path.ChangeExtension(reader.PathName, ".ext");
            ProjectOrganizer.CheckPath(reader.Root, path);
            using var stream = File.OpenRead(path);
            Check(stream.Length is >= VffHeaderSize and <= maxIndex);
            index = new byte[(int)stream.Length];
            stream.ReadExactly(index);
        }
        var cursor = new SasCursor(index);
        Check(cursor.Bytes(4).SequenceEqual("vff\0"u8));
        _ = cursor.Word();
        int count = Count(cursor.Dword());

        var names = new string[count];
        uint state = 0;
        for (int i = 0; i < count; i++)
        {
            reader.Cancellation.ThrowIfCancellationRequested();
            int size = checked((int)cursor.Dword());
            Check(size is >= 1 and <= VffMaxNameBytes);
            var name = cursor.Bytes(size).ToArray();
            for (int j = 0; j < name.Length; j++) name[j] ^= (byte)NextVffNameMask(ref state);
            names[i] = Japanese.GetString(name);
        }
        state = 0;
        var offsets = new long[count + 1];
        for (int i = 0; i <= count; i++)
            offsets[i] = BinaryPrimitives.ReadInt64LittleEndian(cursor.Bytes(8)) ^ unchecked((int)NextVffNameMask(ref state));
        var flags = cursor.Bytes(count);
        long total = bodyEnd - origin;
        var parts = new List<(string Path, long At, long Size)> { (reader.PathName, 0, total) };
        if (!overlay)
        {
            foreach (var file in LiveMakerVolumeFiles(reader.PathName))
            {
                ProjectOrganizer.CheckPath(reader.Root, file);
                long size = new FileInfo(file).Length;
                parts.Add((file, total, size));
                total = checked(total + size);
            }
        }
        Check(offsets[0] >= (embedded ? index.Length - cursor.Remaining : 0) && offsets[^1] <= total);
        // Without a footer, require the directory to account for the entire overlay.
        if (overlay && bodyEnd == reader.Length) Check(offsets[^1] == total);
        int part = 0;
        for (int i = 0; i < count; i++)
        {
            reader.Cancellation.ThrowIfCancellationRequested();
            long at = offsets[i], end = offsets[i + 1];
            Check(at <= end && end <= total && end - at <= uint.MaxValue && flags[i] <= 3);
            if (at == end)
            {
                reader.Add(names[i], overlay ? origin + at : 0, 0);
                continue;
            }
            var regions = new List<SourceRegion>();
            while (at < end)
            {
                while (at >= parts[part].At + parts[part].Size) part++;
                var bound = parts[part];
                long available = Math.Min(end - at, bound.At + bound.Size - at);
                regions.Add(new(bound.Path, at - bound.At + (part == 0 ? origin : 0), available));
                at += available;
            }
            reader.Add(names[i], origin + offsets[i], end - offsets[i],
                flags[i] == 1 ? Storage.Plain : Storage.LiveMakerVf, key: flags[i], regions: regions);
        }
    }

    private static uint NextVffNameMask(ref uint state) =>
        state = unchecked(state * 5 + 0x75d6ee39u);

    private static byte[] RestoreLiveMakerVf(Entry entry, CancellationToken token, bool verifyZlibTrailer)
    {
        Check(entry.Length <= LegacyCompression.MaxOutput);
        var bytes = new byte[(int)entry.Length];
        int at = 0;
        foreach (var part in entry.Regions!)
        {
            token.ThrowIfCancellationRequested();
            using var stream = File.OpenRead(part.Path);
            stream.Position = part.Offset;
            stream.ReadExactly(bytes.AsSpan(at, (int)part.Length));
            at += (int)part.Length;
        }
        if (entry.Key is 2 or 3)
        {
            if (bytes.Length <= 8) return [];
            bytes = RestoreVffBlockOrder(bytes, token);
        }
        if (entry.Key is not (0 or 3)) return bytes;
        if (verifyZlibTrailer) Check(bytes.Length >= 8);
        byte[] expanded = LegacyCompression.Inflate(bytes, token);
        if (verifyZlibTrailer &&
            BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(bytes.Length - 4)) != MappedPayload.Adler(expanded))
            throw new InvalidDataException("LiveMaker VFF zlib 载荷的校验尾部缺失或损坏。");
        return expanded;
    }

    private static byte[] RestoreVffBlockOrder(byte[] input, CancellationToken token)
    {
        int block = checked((int)U32(input));
        Check(block > 0);
        int length = input.Length - 8, count = 1 + (length - 1) / block;
        Check(count <= 1 << 20);
        var indices = new int[count];
        var active = new int[count + 1];
        for (int i = 1; i < active.Length; i++) active[i] = i & -i;
        int top = 1 << BitOperations.Log2((uint)count);
        var random = new VffBlockRandom(U32(input.AsSpan(4)) ^ 0xf8eau);
        for (int pos = 0; pos < count; pos++)
        {
            if ((pos & 4095) == 0) token.ThrowIfCancellationRequested();
            int remain = count - pos;
            int rank = remain > 1 ? (int)(((ulong)random.Next() * (uint)(remain - 1)) >> 32) : 0;
            int index = 0;
            for (int step = top; step > 0; step >>= 1)
            {
                int next = index + step;
                if (next > count || active[next] > rank) continue;
                rank -= active[next];
                index = next;
            }
            indices[index] = pos;
            for (int i = index + 1; i < active.Length; i += i & -i) active[i]--;
        }
        var result = new byte[length];
        int dst = 0;
        foreach (int slot in indices)
        {
            if ((dst & 65535) < block) token.ThrowIfCancellationRequested();
            int start = slot * block, bytes = Math.Min(block, length - start);
            input.AsSpan(8 + start, bytes).CopyTo(result.AsSpan(dst));
            dst += bytes;
        }
        return result;
    }

    private sealed class VffBlockRandom
    {
        private readonly uint[] _state = new uint[5];

        internal VffBlockRandom(uint seed)
        {
            uint value = seed == 0 ? uint.MaxValue : seed;
            for (int i = 0; i < _state.Length; i++)
            {
                value ^= value << 13;
                value ^= value >> 17;
                value ^= value << 5;
                _state[i] = value;
            }
            for (int i = 0; i < 19; i++) _ = Next();
        }

        internal uint Next()
        {
            ulong result = 2111111111UL * _state[3] + 1492UL * _state[2] +
                1776UL * _state[1] + 5115UL * _state[0] + _state[4];
            _state[3] = _state[2];
            _state[2] = _state[1];
            _state[1] = _state[0];
            _state[4] = (uint)(result >> 32);
            return _state[0] = (uint)result;
        }
    }

    private static void ReadLiveMakerGaleDirectory(DirectoryReader reader)
    {
        Check(reader.Length <= LegacyCompression.MaxOutput);
        var wire = reader.Read(0, (int)reader.Length, LegacyCompression.MaxOutput);
        var frames = LegacyPictures.ReadGaleXFrames(wire, reader.Cancellation);
        Check(frames.Length > 1);
        for (int i = 0; i < frames.Length; i++)
        {
            var frame = frames[i];
            reader.Add(reader.Stem + "#" + i.ToString("D4", CultureInfo.InvariantCulture), frame.Offset, frame.Length);
        }
        reader.GaleXFrames = frames;
    }

    private static IEnumerable<ResourceSlice> ReadLiveMakerGaleMembers(DirectoryReader reader,
        CancellationToken token, Action<string, string, string>? reject)
    {
        for (int i = 0; i < reader.Rows.Count; i++)
        {
            token.ThrowIfCancellationRequested();
            var row = reader.Rows[i];
            var frame = reader.GaleXFrames![i];
            byte[] png;
            try
            {
                var data = reader.Read(row.Offset, (int)row.Length, LegacyCompression.MaxOutput);
                png = PgdPng.Encode(LegacyPictures.DecodeGaleXFrame(data, frame, token), token);
            }
            catch (Exception e) when (e is IOException or InvalidDataException or OverflowException)
            {
                reject?.Invoke(reader.PathName, row.Name, e.Message);
                continue;
            }
            yield return new(reader.PathName, row.Name, row.Offset, row.Length, Decoder: "GAL/X")
            {
                OriginalName = row.Name, ArchiveIndex = i, W = frame.Width, H = frame.Height,
                FrameInfo = "GAL/X", Role = "image", PreviewPng = png
            };
        }
    }
}
