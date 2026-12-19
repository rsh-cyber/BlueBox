using System.Buffers;

namespace BlueBox.Core;

internal enum TrackMode { Mode1, Mode2, Mode2Form1, Mode2Form2, Audio }

internal sealed record TrackInfo(int Number, string Path, long Offset, long SectorCount,
    TrackMode Mode, int SectorSize, bool SwapAudio = false, int Session = 1, long StartLba = 0);

internal sealed record SessionInfo(int Number, IReadOnlyList<TrackInfo> Tracks);
internal sealed record DiscInfo(string Format, IReadOnlyList<SessionInfo> Sessions, IReadOnlyList<string> Companions);
internal readonly record struct DiscExtent(long Offset, long Length, bool Zero = false);
internal sealed record DiscFile(string Name, long Length, IReadOnlyList<DiscExtent> Extents, byte[]? InlineData = null);
internal sealed record DiscDirectory(string Format, IReadOnlyList<DiscFile> Files);

internal static class DiscPaths
{
    internal static string Companion(string descriptorPath, string leaf, Func<string, bool>? allow = null)
    {
        if (leaf.Length > 255 || leaf.Contains('/') || leaf.Contains('\\'))
            throw new InvalidDataException("光盘镜像伴随文件必须是同目录文件名。");
        string directory = Path.GetDirectoryName(Path.GetFullPath(descriptorPath))!;
        string path = SafeFiles.Child(directory, leaf);
        if (allow?.Invoke(path) == false) throw new InvalidDataException("光盘镜像伴随文件未纳入本次来源清单。");
        path = Check(path);
        if (!File.Exists(path)) throw new InvalidDataException("缺少光盘镜像伴随文件：" + leaf);
        return path;
    }

    internal static FileStream Open(string path)
    {
        path = Check(path);
        var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 4096, FileOptions.RandomAccess);
        try
        {
            Check(path);
            return stream;
        }
        catch
        {
            stream.Dispose();
            throw;
        }
    }

    private static string Check(string path)
    {
        path = Path.GetFullPath(path);
        return SafeFiles.CheckProjectPath(Path.GetPathRoot(path)!, path);
    }
}

internal sealed class DiscSectorReader : IDisposable
{
    internal const int BlockSize = 2048;
    private readonly DiscTrackReader source;

    internal DiscSectorReader(TrackInfo track)
    {
        if (track.Mode == TrackMode.Audio) throw new InvalidDataException("CD-DA 音轨没有数据扇区。");
        source = new DiscTrackReader(track);
    }

    internal TrackInfo Track => source.Track;
    internal long SectorCount => Track.SectorCount;
    internal long Length => SectorCount * BlockSize;

    internal static int RawMode(ReadOnlySpan<byte> header)
    {
        ReadOnlySpan<byte> sync = [0, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 0];
        return header[..12].SequenceEqual(sync) && header[15] is 1 or 2 ? header[15] : 0;
    }

    internal void ReadSector(long sector, Span<byte> destination, CancellationToken token = default)
    {
        if ((ulong)sector >= (ulong)SectorCount || destination.Length != BlockSize)
            throw new InvalidDataException("逻辑光盘扇区范围无效。");
        ReadExactly(sector * BlockSize, destination, token);
    }

    internal void ReadExactly(long logicalOffset, Span<byte> destination, CancellationToken token = default)
    {
        if (logicalOffset < 0 || logicalOffset > Length - destination.Length)
            throw new InvalidDataException("光盘文件范围超出数据轨。");
        if (Track.SectorSize == BlockSize)
        {
            source.ReadExactly(logicalOffset, destination, token);
            return;
        }

        while (!destination.IsEmpty)
        {
            long sector = logicalOffset / BlockSize;
            int offset = (int)(logicalOffset % BlockSize);
            int length = Math.Min(destination.Length, BlockSize - offset);
            var raw = source.ReadSector(sector, token, ((long)destination.Length + offset + BlockSize - 1) / BlockSize);
            raw.Slice(PayloadOffset(raw) + offset, length).CopyTo(destination);
            logicalOffset += length;
            destination = destination[length..];
        }
    }

    private int PayloadOffset(ReadOnlySpan<byte> raw)
    {
        if (Track.SectorSize == 2324) return 0;

        int xa = 0;
        if (Track.SectorSize >= 2352)
        {
            int mode = Track.Mode == TrackMode.Mode1 ? 1 : 2;
            if (RawMode(raw) != mode)
                throw new InvalidDataException("原始 CD 扇区同步标记或模式不匹配。");
            if (mode == 1) return 16;
            xa = 16;
        }

        bool form2 = (raw[xa + 2] & 0x20) != 0;
        if (!raw.Slice(xa, 4).SequenceEqual(raw.Slice(xa + 4, 4)) ||
            (Track.Mode == TrackMode.Mode2Form1 && form2) || (Track.Mode == TrackMode.Mode2Form2 && !form2))
            throw new InvalidDataException("CD-XA 子头不一致或表单类型与轨道声明不符。");
        return xa + 8;
    }

    public void Dispose() => source.Dispose();
}

internal sealed class DiscTrackReader : IDisposable
{
    internal const int AudioSectorSize = 2352;
    private const int SectorsPerRead = 32;
    private readonly FileStream stream;
    private byte[]? buffer;
    private long firstSector = -1;
    private int bufferedSectors;

    internal DiscTrackReader(TrackInfo track)
    {
        Track = track;
        if (track.Number is < 1 or > 99 || track.Session < 1 || track.Offset < 0 || track.SectorCount <= 0 ||
            !Supports(track.Mode, track.SectorSize))
            throw new InvalidDataException("光盘轨道参数无效。");
        stream = DiscPaths.Open(track.Path);
        if (track.Offset > stream.Length || track.SectorCount > (stream.Length - track.Offset) / track.SectorSize)
        {
            stream.Dispose();
            throw new InvalidDataException("光盘轨道范围超出镜像文件。");
        }
    }

    internal TrackInfo Track { get; }

    internal static bool Supports(TrackMode mode, int size) => mode switch
    {
        TrackMode.Mode1 => size is 2048 or 2352 or 2368 or 2448,
        TrackMode.Mode2 => size is 2336 or 2352 or 2368 or 2448,
        TrackMode.Mode2Form1 => size is 2048 or 2336 or 2352 or 2368 or 2448,
        TrackMode.Mode2Form2 => size is 2324 or 2336 or 2352 or 2368 or 2448,
        TrackMode.Audio => size is 2352 or 2368 or 2448,
        _ => false
    };

    internal void ReadExactly(long offset, Span<byte> destination, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (offset < 0 || offset > Track.SectorCount * Track.SectorSize - destination.Length)
            throw new InvalidDataException("读取请求超出光盘轨道范围。");
        stream.Position = Track.Offset + offset;
        stream.ReadExactly(destination);
    }

    internal ReadOnlySpan<byte> ReadSector(long sector, CancellationToken token, long readAhead)
    {
        token.ThrowIfCancellationRequested();
        if ((ulong)sector >= (ulong)Track.SectorCount) throw new InvalidDataException("物理光盘扇区范围无效。");
        if (sector < firstSector || sector - firstSector >= bufferedSectors)
        {
            buffer ??= ArrayPool<byte>.Shared.Rent(Track.SectorSize * SectorsPerRead);
            int sectors = (int)Math.Min(Math.Min(SectorsPerRead, readAhead), Track.SectorCount - sector);
            bufferedSectors = 0;
            ReadExactly(sector * Track.SectorSize, buffer.AsSpan(0, sectors * Track.SectorSize), token);
            firstSector = sector;
            bufferedSectors = sectors;
        }
        return buffer.AsSpan((int)(sector - firstSector) * Track.SectorSize, Track.SectorSize);
    }

    public void Dispose()
    {
        if (buffer is { } rented)
        {
            buffer = null;
            bufferedSectors = 0;
            ArrayPool<byte>.Shared.Return(rented);
        }
        stream.Dispose();
    }
}
