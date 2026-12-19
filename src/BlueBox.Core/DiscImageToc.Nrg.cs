using System.Buffers.Binary;
using System.Text;

namespace BlueBox.Core;

internal static partial class DiscImageToc
{
    // Nero uses big-endian chunk headers. The chunk name, independently of
    // the footer, selects the width of each byte offset. Layout references:
    // libMirage images/image-nrg/image-nrg.h and PSX-SPX, CDROM Disk Images NRG.
    private static List<TrackInfo> Nero(FileStream file, string path, CancellationToken token)
    {
        byte[] tail = At(file, file.Length - 12, 12);
        bool wide = tail.AsSpan().StartsWith("NER5"u8);
        Require(wide || tail.AsSpan(4, 4).SequenceEqual("NERO"u8));
        long toc = Address(tail, wide ? 4 : 8, wide);
        long end = file.Length - (wide ? 12 : 8);
        Require(toc > 0 && toc <= end - 8);

        var tracks = new List<TrackInfo>();
        var cues = new Dictionary<int, int>();
        int session = 0;
        long position = toc;
        for (int chunks = 0; chunks < 4096 && position <= end - 8; chunks++)
        {
            token.ThrowIfCancellationRequested();
            var header = At(file, position, 8);
            string tag = Encoding.ASCII.GetString(header, 0, 4);
            long length = BinaryPrimitives.ReadUInt32BigEndian(header.AsSpan(4));
            position += 8;
            Require(length <= end - position);
            switch (tag)
            {
                case "END!":
                    Require(length == 0 && position == end && cues.Count == 0);
                    return tracks;
                case "CUES":
                case "CUEX":
                    Require(length is > 0 and <= 8 * 10000 && length % 8 == 0 && cues.Count == 0);
                    ReadCues(At(file, position, (int)length), tag == "CUEX", cues, token);
                    break;
                case "DAOI":
                case "DAOX":
                case "ETNF":
                case "ETN2":
                    Require(length is > 0 and <= 22 + 42 * 99);
                    ReadNeroTracks(At(file, position, (int)length), tag, path, ++session, toc, tracks, cues, token);
                    cues.Clear();
                    break;
            }
            position += length;
        }
        throw new InvalidDataException("Missing NRG END! chunk.");
    }

    private static void ReadCues(byte[] bytes, bool lbaFormat, Dictionary<int, int> cues, CancellationToken token)
    {
        for (int offset = 0; offset < bytes.Length; offset += 8)
        {
            token.ThrowIfCancellationRequested();
            if (bytes[offset + 1] is 0 or 0xaa || bytes[offset + 2] != 1) continue;
            int track = FromBcd(bytes[offset + 1]);
            int lba;
            if (lbaFormat)
                lba = BinaryPrimitives.ReadInt32BigEndian(bytes.AsSpan(offset + 4));
            else
            {
                int minute = FromBcd(bytes[offset + 5]);
                int second = FromBcd(bytes[offset + 6]);
                int frame = FromBcd(bytes[offset + 7]);
                Require(second < 60 && frame < 75);
                lba = (minute * 60 + second) * 75 + frame - 150;
            }
            Require(cues.TryAdd(track, lba));
        }

        static int FromBcd(byte value)
        {
            Require((value & 15) < 10 && value <= 0x99);
            return (value >> 4) * 10 + (value & 15);
        }
    }

    private static void ReadNeroTracks(byte[] bytes, string tag, string path, int session, long toc,
        List<TrackInfo> tracks, Dictionary<int, int> cues, CancellationToken token)
    {
        bool dao = tag is "DAOI" or "DAOX";
        bool wide = tag is "DAOX" or "ETN2";
        int width = wide ? 8 : 4;
        int stride = dao ? 18 + 3 * width : wide ? 32 : 20;
        int header = dao ? 22 : 0;
        Require(bytes.Length > header && (bytes.Length - header) % stride == 0);
        int count = (bytes.Length - header) / stride;
        Require(count + tracks.Count <= 99);
        int first = dao ? bytes[20] : tracks.Count + 1;
        if (dao) Require(first > 0 && bytes[21] == first + count - 1);
        for (int i = 0; i < count; i++)
        {
            token.ThrowIfCancellationRequested();
            int at = header + i * stride;
            int number = first + i;
            int mode = bytes[at + (dao ? 14 : 2 * width + 3)];
            var (kind, size) = mode switch
            {
                0x00 => (TrackMode.Mode1, 2048),
                0x02 => (TrackMode.Mode2Form1, 2048),
                0x03 => (TrackMode.Mode2, 2336),
                0x05 => (TrackMode.Mode1, 2352),
                0x06 => (TrackMode.Mode2, 2352),
                0x07 => (TrackMode.Audio, 2352),
                0x0f => (TrackMode.Mode1, 2448),
                0x10 => (TrackMode.Audio, 2448),
                0x11 => (TrackMode.Mode2, 2448),
                _ => throw new InvalidDataException("Unknown NRG sector mode.")
            };
            long start, length, lba;
            if (dao)
            {
                int storedSize = BinaryPrimitives.ReadUInt16BigEndian(bytes.AsSpan(at + 12));
                Require(size == storedSize);
                long pregap = Address(bytes, at + 18, wide);
                start = Address(bytes, at + 18 + width, wide);
                Require(start >= pregap && (start - pregap) % size == 0);
                length = Address(bytes, at + 18 + 2 * width, wide) - start;
                lba = cues.GetValueOrDefault(number);
            }
            else
            {
                start = Address(bytes, at, wide);
                length = Address(bytes, at + width, wide);
                lba = BinaryPrimitives.ReadInt32BigEndian(bytes.AsSpan(at + 2 * width + 4));
            }
            Require(length > 0 && length % size == 0 && start <= toc - length);
            tracks.Add(new(number, path, start, length / size, kind, size, Session: session, StartLba: lba));
        }
    }

    private static long Address(byte[] bytes, int offset, bool wide) => wide
        ? checked((long)BinaryPrimitives.ReadUInt64BigEndian(bytes.AsSpan(offset)))
        : BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(offset));
}
