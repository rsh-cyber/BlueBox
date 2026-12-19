using System.Buffers;
using System.Buffers.Binary;

namespace BlueBox.Core;

internal static class DiscPayloads
{
    private const int WaveHeaderSize = 44;

    internal static Stream OpenFile(TrackInfo track, DiscFile file, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (file.InlineData is { } data)
        {
            if (file.Length != data.LongLength || file.Extents.Count != 0) throw InvalidFile();
            return new MemoryStream(data, writable: false);
        }

        var reader = new DiscSectorReader(track);
        try
        {
            var ends = new long[file.Extents.Count];
            long end = 0;
            for (int i = 0; i < ends.Length; i++)
            {
                token.ThrowIfCancellationRequested();
                var extent = file.Extents[i];
                if (extent.Length <= 0 || extent.Length > file.Length - end ||
                    (!extent.Zero && (extent.Offset < 0 || extent.Offset > reader.Length - extent.Length)))
                    throw InvalidFile();
                ends[i] = end += extent.Length;
            }
            if (end != file.Length) throw InvalidFile();
            return new DiscPayloadStream(file.Length, reader, Read);

            void Read(Span<byte> destination, long offset)
            {
                int index = Array.BinarySearch(ends, offset + 1);
                if (index < 0) index = ~index;
                while (!destination.IsEmpty)
                {
                    token.ThrowIfCancellationRequested();
                    var extent = file.Extents[index];
                    long start = index == 0 ? 0 : ends[index - 1];
                    int length = (int)Math.Min(destination.Length, ends[index] - offset);
                    if (extent.Zero) destination[..length].Clear();
                    else reader.ReadExactly(extent.Offset + (offset - start), destination[..length], token);
                    offset += length;
                    destination = destination[length..];
                    index++;
                }
            }
        }
        catch
        {
            reader.Dispose();
            throw;
        }
    }

    internal static long WaveLength(TrackInfo track)
    {
        if (track.Mode != TrackMode.Audio || track.SectorCount <= 0 ||
            track.SectorCount > (uint.MaxValue - 36L) / DiscTrackReader.AudioSectorSize)
            throw new InvalidDataException("音轨大小超出 PCM RIFF/WAVE 范围。");
        return WaveHeaderSize + track.SectorCount * DiscTrackReader.AudioSectorSize;
    }

    internal static Stream OpenWave(TrackInfo track, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        long length = WaveLength(track);
        byte[] header = CreateWaveHeader((uint)(length - WaveHeaderSize));
        var reader = new DiscTrackReader(track);
        return new DiscPayloadStream(length, reader, Read);

        void Read(Span<byte> destination, long offset)
        {
            token.ThrowIfCancellationRequested();
            if (offset < WaveHeaderSize)
            {
                int count = Math.Min(destination.Length, WaveHeaderSize - (int)offset);
                header.AsSpan((int)offset, count).CopyTo(destination);
                offset += count;
                destination = destination[count..];
            }
            if (destination.IsEmpty) return;

            offset -= WaveHeaderSize;
            if (track.SectorSize == DiscTrackReader.AudioSectorSize && !track.SwapAudio)
            {
                reader.ReadExactly(offset, destination, token);
                return;
            }

            while (!destination.IsEmpty)
            {
                const int frameSize = DiscTrackReader.AudioSectorSize;
                int at = (int)(offset % frameSize);
                var sector = reader.ReadSector(offset / frameSize, token, ((long)destination.Length + at + frameSize - 1) / frameSize);
                int count = Math.Min(destination.Length, frameSize - at);
                if (track.SwapAudio)
                    for (int i = 0; i < count; i++) destination[i] = sector[(at + i) ^ 1];
                else sector.Slice(at, count).CopyTo(destination);
                offset += count;
                destination = destination[count..];
            }
        }
    }

    private static InvalidDataException InvalidFile() => new("盘内文件的区段与目录长度不一致。");

    private static byte[] CreateWaveHeader(uint size)
    {
        // One PCM fmt chunk and one data chunk, in the standard RIFF byte order.
        var header = new byte[WaveHeaderSize];
        "RIFF"u8.CopyTo(header);
        "WAVEfmt "u8.CopyTo(header.AsSpan(8));
        "data"u8.CopyTo(header.AsSpan(36));
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(4), size + 36);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(16), 16);
        BinaryPrimitives.WriteUInt16LittleEndian(header.AsSpan(20), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(header.AsSpan(22), 2);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(24), 44100);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(28), 176400);
        BinaryPrimitives.WriteUInt16LittleEndian(header.AsSpan(32), 4);
        BinaryPrimitives.WriteUInt16LittleEndian(header.AsSpan(34), 16);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(40), size);
        return header;
    }

    private sealed class DiscPayloadStream(long length, IDisposable owner, SpanAction<byte, long> read) : Stream
    {
        private long position;
        private bool disposed;

        public override bool CanRead => !disposed;
        public override bool CanSeek => !disposed;
        public override bool CanWrite => false;
        public override long Length { get { CheckOpen(); return length; } }
        public override long Position
        {
            get { CheckOpen(); return position; }
            set
            {
                CheckOpen();
                ArgumentOutOfRangeException.ThrowIfNegative(value);
                position = value;
            }
        }

        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

        public override int Read(Span<byte> buffer)
        {
            CheckOpen();
            if (position >= length || buffer.IsEmpty) return 0;
            int count = (int)Math.Min(length - position, buffer.Length);
            read(buffer[..count], position);
            position += count;
            return count;
        }

        public override long Seek(long offset, SeekOrigin origin)
        {
            CheckOpen();
            Position = origin switch
            {
                SeekOrigin.Begin => offset,
                SeekOrigin.Current => checked(position + offset),
                SeekOrigin.End => checked(length + offset),
                _ => throw new ArgumentOutOfRangeException(nameof(origin))
            };
            return position;
        }

        public override void Flush() => CheckOpen();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing && !disposed)
            {
                disposed = true;
                owner.Dispose();
            }
            base.Dispose(disposing);
        }

        private void CheckOpen() => ObjectDisposedException.ThrowIf(disposed, this);
    }
}
