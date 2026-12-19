using System.Buffers.Binary;
using System.Globalization;
using System.Text;

namespace BlueBox.Core;

internal static partial class DiscImageToc
{
    internal static DiscInfo? Read(string path, CancellationToken token, Func<string, bool>? allowCompanion = null)
    {
        token.ThrowIfCancellationRequested();
        string format = Path.GetExtension(path).ToUpperInvariant();
        if (format is not (".MDS" or ".CCD" or ".C2D" or ".CDI" or ".NRG")) return null;

        using var file = DiscPaths.Open(path);
        try
        {
            var tracks = format switch
            {
                ".MDS" => Mds(file, path, token, allowCompanion),
                ".CCD" => Ccd(file, path, token, allowCompanion),
                ".C2D" => C2d(file, path, token),
                ".CDI" => Cdi(file, path, token),
                _ => Nero(file, path, token)
            };
            Require(tracks.Count is > 0 and <= 99);
            var ends = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
            var lengths = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase) { [path] = file.Length };
            int previousNumber = 0, previousSession = 0;
            foreach (TrackInfo track in tracks)
            {
                token.ThrowIfCancellationRequested();
                Require(track.Number > previousNumber && track.Number <= 99 &&
                    track.Session >= previousSession && track.Session is > 0 and <= 99);
                previousNumber = track.Number;
                previousSession = track.Session;
                Require(DiscTrackReader.Supports(track.Mode, track.SectorSize));
                if (!lengths.TryGetValue(track.Path, out long length))
                {
                    using var companion = DiscPaths.Open(track.Path);
                    lengths.Add(track.Path, length = companion.Length);
                }
                Require(track.Offset >= ends.GetValueOrDefault(track.Path) && track.SectorCount > 0 &&
                    track.SectorCount <= (length - track.Offset) / track.SectorSize);
                ends[track.Path] = checked(track.Offset + track.SectorCount * track.SectorSize);
            }
            lengths.Remove(path);
            return new DiscInfo(format[1..], tracks.GroupBy(t => t.Session)
                .Select(group => new SessionInfo(group.Key, group.ToArray())).ToArray(), lengths.Keys.ToArray());
        }
        catch (Exception error) when (error is EndOfStreamException or OverflowException or FormatException)
        {
            throw new InvalidDataException($"Invalid {format} track descriptor.", error);
        }
    }

    private static void Require(bool valid)
    {
        if (!valid) throw new InvalidDataException("Invalid or unsupported disc track table.");
    }

    private static byte[] At(FileStream file, long offset, int count)
    {
        Require(offset >= 0 && count >= 0 && offset <= file.Length - count);
        var bytes = new byte[count];
        file.Position = offset;
        file.ReadExactly(bytes);
        return bytes;
    }

    private static int U16(byte[] bytes, int offset) => BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(offset));
    private static uint U32(byte[] bytes, int offset) => BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(offset));
    private static long I64(byte[] bytes, int offset) => BinaryPrimitives.ReadInt64LittleEndian(bytes.AsSpan(offset));

    // Packed MDS 1.x records. Field reference: cdemu/libMirage images/image-mds/image-mds.h.
    private static List<TrackInfo> Mds(FileStream file, string path, CancellationToken token, Func<string, bool>? allowCompanion)
    {
        byte[] header = At(file, 0, 88);
        Require(header.AsSpan().StartsWith("MEDIA DESCRIPTOR"u8) && header[16] == 1);
        int medium = U16(header, 18);
        Require(medium is 0 or 1 or 2 or 0x10 or 0x12);
        int sessions = U16(header, 20);
        long table = U32(header, 80);
        Require(sessions is > 0 and <= 99 && table >= 88);
        var tracks = new List<TrackInfo>();
        for (int i = 0; i < sessions; i++)
        {
            byte[] session = At(file, table + 24 * i, 24);
            int id = U16(session, 8);
            int blocks = session[10];
            long position = U32(session, 20);
            Require(position >= table + 24 * sessions && blocks > session[11]);
            int first = tracks.Count;
            for (int j = 0; j < blocks; j++)
            {
                token.ThrowIfCancellationRequested();
                byte[] record = At(file, position + j * 80, 80);
                int number = record[4];
                if (number >= 0xa0) continue;
                Require(number is > 0 and <= 99 && tracks.Count < 99 && U32(record, 48) <= 1);
                int size = U16(record, 16);
                Require(record[1] == 0 || (record[1] == 8 && size == 2448));
                TrackMode mode = record[0] switch
                {
                    0xa9 or 0xe9 => TrackMode.Audio,
                    0xaa or 0xea => TrackMode.Mode1,
                    0xab or 0xeb => TrackMode.Mode2,
                    0xac => TrackMode.Mode2Form1,
                    0xad or 0xed => TrackMode.Mode2Form2,
                    0xec when medium >= 0x10 => TrackMode.Mode1,
                    0xec when size == 2448 => TrackMode.Mode2,
                    _ => throw new InvalidDataException("Unknown MDS track mode.")
                };
                long extra = U32(record, 12);
                Require(extra > 0);
                // DVD stores a sector count directly. CD INDEX 00 is a virtual
                // pregap and the MDF offset already identifies INDEX 01.
                long count = medium >= 0x10 ? extra : U32(At(file, extra, 8), 4);
                string image = MdsImage(file, path, U32(record, 52), allowCompanion);
                tracks.Add(new(number, image, I64(record, 40), count, mode, size,
                    Session: id, StartLba: U32(record, 36)));
            }
            Require(tracks.Count > first && tracks.Count - first == blocks - session[11]);
        }
        return tracks;
    }

    private static string MdsImage(FileStream file, string path, long footer, Func<string, bool>? allowCompanion)
    {
        string leaf = Path.GetFileNameWithoutExtension(path) + ".mdf";
        if (footer == 0) return DiscPaths.Companion(path, leaf, allowCompanion);
        byte[] reference = At(file, footer, 16);
        long name = U32(reference, 0);
        if (name == 0) return DiscPaths.Companion(path, leaf, allowCompanion);
        bool wide = U32(reference, 4) != 0;
        int width = wide ? 2 : 1;
        Require(name < file.Length);
        byte[] bytes = At(file, name, (int)Math.Min(512, file.Length - name));
        int end = 0;
        while (end + width <= bytes.Length && (wide ? U16(bytes, end) : bytes[end]) != 0)
            end += width;
        Require(end > 0 && end + width <= bytes.Length);
        string filename = (wide ? Encoding.Unicode : Encoding.Latin1).GetString(bytes, 0, end);
        Require(filename.EndsWith(".mdf", StringComparison.OrdinalIgnoreCase));
        return DiscPaths.Companion(path, filename.Equals("*.mdf", StringComparison.OrdinalIgnoreCase) ? leaf : filename, allowCompanion);
    }

    private static List<TrackInfo> Ccd(FileStream file, string path, CancellationToken token, Func<string, bool>? allowCompanion)
    {
        Require(file.Length is > 0 and <= 1024 * 1024);
        string image = DiscPaths.Companion(path, Path.GetFileNameWithoutExtension(path) + ".img", allowCompanion);
        using var data = DiscPaths.Open(image);
        Require(data.Length % 2352 == 0);
        var sections = new Dictionary<string, Dictionary<string, string>>(StringComparer.OrdinalIgnoreCase);
        Dictionary<string, string>? current = null;
        using var reader = new StreamReader(file, Encoding.Latin1, true, leaveOpen: true);
        while (reader.ReadLine() is { } line)
        {
            token.ThrowIfCancellationRequested();
            line = line.Trim();
            if (line.StartsWith('[') && line.EndsWith(']'))
            {
                current = new(StringComparer.OrdinalIgnoreCase);
                Require(sections.Count < 2048 && sections.TryAdd(line[1..^1].Trim(), current));
            }
            else if (current != null && line.Length > 0 && line[0] is not (';' or '#'))
            {
                int cut = line.IndexOf('=');
                Require(cut > 0 && current.TryAdd(line[..cut].Trim(), line[(cut + 1)..].Trim()));
            }
        }
        Require(sections.ContainsKey("CloneCD"));
        var entries = sections.Where(p => p.Key.StartsWith("Entry ", StringComparison.OrdinalIgnoreCase)).ToArray();
        if (sections.TryGetValue("Disc", out var disc))
        {
            Require(Value(disc, "DataTracksScrambled", 0) == 0);
            Require(Value(disc, "TocEntries", entries.Length) == entries.Length);
        }
        var leadouts = new Dictionary<int, int>();
        var tracks = new List<TrackInfo>();
        foreach (var (_, entry) in entries)
        {
            int number = Value(entry, "Point");
            int session = Value(entry, "Session", 1);
            if (number == 0xa2) Require(leadouts.TryAdd(session, Value(entry, "PLBA")));
            if (number >= 0xa0) continue;
            int start = Value(entry, "PLBA");
            Require(start >= 0 && tracks.Count < 99);
            bool audio = (Value(entry, "Control") & 4) == 0;
            int mode = audio ? 0 : 1;
            if (sections.TryGetValue($"TRACK {number}", out var track))
            {
                mode = Value(track, "MODE", mode);
                start = Value(track, "INDEX 1", start);
                Require(start >= 0 && (mode == 0) == audio);
            }
            TrackMode mapped = mode switch
            {
                0 => TrackMode.Audio,
                1 => TrackMode.Mode1,
                2 => TrackMode.Mode2,
                _ => throw new InvalidDataException("Unknown CloneCD mode.")
            };
            tracks.Add(new(number, image, start * 2352L, 0, mapped, 2352,
                Session: session, StartLba: Value(entry, "PLBA")));
        }
        tracks.Sort((a, b) => a.Number.CompareTo(b.Number));
        for (int i = 0; i < tracks.Count; i++)
        {
            var track = tracks[i];
            long end = data.Length / 2352;
            if (i + 1 < tracks.Count)
            {
                var next = tracks[i + 1];
                end = next.Offset / 2352;
                if (sections.TryGetValue($"TRACK {next.Number}", out var values) && values.ContainsKey("INDEX 0"))
                {
                    int gap = Value(values, "INDEX 0");
                    Require(gap >= 0 && gap <= end);
                    end = gap;
                }
            }
            if (leadouts.TryGetValue(track.Session, out int leadout))
            {
                long limit = track.Offset / 2352 + leadout - track.StartLba;
                Require(limit <= data.Length / 2352);
                end = Math.Min(end, limit);
            }
            tracks[i] = track with { SectorCount = end - track.Offset / 2352 };
        }
        return tracks;

        static int Value(Dictionary<string, string> values, string key, int? fallback = null)
        {
            if (!values.TryGetValue(key, out string? value))
                return fallback ?? throw new InvalidDataException($"Missing CCD {key}.");
            return value.StartsWith("0x", StringComparison.OrdinalIgnoreCase)
                ? int.Parse(value.AsSpan(2), NumberStyles.HexNumber, CultureInfo.InvariantCulture)
                : int.Parse(value, CultureInfo.InvariantCulture);
        }
    }

    // WinOnCD: the last sector is inclusive, and extra index records share
    // INDEX 01's backing extent. Field reference: libMirage image-c2d.h.
    private static List<TrackInfo> C2d(FileStream file, string path, CancellationToken token)
    {
        var header = At(file, 0, 64);
        Require(header.AsSpan().StartsWith("Adaptec CeQuadrat VirtualCD File"u8) ||
            header.AsSpan().StartsWith("Roxio Image File Format 3.0"u8));
        int headerSize = U16(header, 32);
        int blocks = U16(header, 50);
        long table = U32(header, 56);
        Require(headerSize >= 64 && table >= headerSize + (long)U32(header, 52) && blocks is > 0 and <= 9900);
        var tracks = new List<TrackInfo>();
        int lastIndex = 0;
        for (int i = 0; i < blocks; i++)
        {
            token.ThrowIfCancellationRequested();
            byte[] record = At(file, table + i * 44, 44);
            long first = U32(record, 4), last = U32(record, 8);
            int session = record[37], number = record[38], index = record[39];
            Require(U32(record, 0) == 44 && first <= last && record[41] == 0);
            if (index > 1)
            {
                Require(tracks.Count != 0 && index > lastIndex);
                var previous = tracks[^1];
                Require(previous.Number == number && previous.Session == session &&
                    first == previous.StartLba + previous.SectorCount);
                tracks[^1] = previous with { SectorCount = last - previous.StartLba + 1 };
            }
            else
            {
                long offset = I64(record, 12);
                int size = checked((int)U32(record, 20));
                Require(index == 1 && offset >= table + blocks * 44 && tracks.Count < 99);
                tracks.Add(new(number, path, offset, last - first + 1, SimpleMode(record[40], size),
                    size, Session: session, StartLba: first));
            }
            lastIndex = index;
        }
        return tracks;
    }

    private static TrackMode SimpleMode(uint code, int size) => code switch
    {
        0 or 255 => TrackMode.Audio,
        1 => TrackMode.Mode1,
        2 when size == 2048 => TrackMode.Mode2Form1,
        2 when size == 2324 => TrackMode.Mode2Form2,
        2 => TrackMode.Mode2,
        _ => throw new InvalidDataException("Unknown track mode.")
    };
}
