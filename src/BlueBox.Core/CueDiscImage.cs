using System.Buffers.Binary;
using System.Globalization;
using System.Text;

namespace BlueBox.Core;

internal static class CueDiscImage
{
    private const int AudioSectorBytes = 2352;
    private const int MaxCueBytes = 1024 * 1024;
    private static readonly UTF8Encoding Utf8 = new(false, true);

    // CDRWIN cue commands and binary file byte order are documented in the GNU ccd2cue manual, Appendix C.
    internal static DiscInfo Read(string path, CancellationToken token, Func<string, bool>? allowCompanion = null)
    {
        using var descriptor = DiscPaths.Open(path);
        if (descriptor.Length is <= 0 or > MaxCueBytes)
            throw new InvalidDataException("CUE 描述文件大小无效。");
        byte[] bytes = new byte[(int)descriptor.Length];
        descriptor.ReadExactly(bytes);
        string text = Decode(bytes);
        var files = Parse(text, token);

        var tracks = new List<TrackInfo>();
        var companions = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        long discFrame = 0;
        foreach (var file in files)
        {
            token.ThrowIfCancellationRequested();
            string companion = DiscPaths.Companion(path, file.Leaf, allowCompanion);
            if (!companions.Add(companion))
                throw new InvalidDataException("CUE 重复声明同一伴随文件。");
            using var source = DiscPaths.Open(companion);
            var (dataOffset, dataLength) = file.Type == CueFileType.Wave
                ? ReadWave(source, token) : (0L, source.Length);
            long bytesUsed = 0;
            long fileFrame = 0;

            for (int i = 0; i < file.Tracks.Count; i++)
            {
                token.ThrowIfCancellationRequested();
                var track = file.Tracks[i];
                long storedStart = track.IndexZero ?? track.IndexOne!.Value;
                long start = track.IndexOne!.Value;
                // Any prefix before the first stored track has the first track's physical sector layout.
                if (i == 0)
                {
                    bytesUsed = storedStart * track.SectorSize;
                    fileFrame = storedStart;
                }
                if (storedStart != fileFrame || bytesUsed > dataLength)
                    throw new InvalidDataException("CUE 轨道索引超出伴随文件。");

                long endFrame;
                if (i + 1 < file.Tracks.Count)
                {
                    var next = file.Tracks[i + 1];
                    endFrame = next.IndexZero ?? next.IndexOne!.Value;
                }
                else
                {
                    long remaining = dataLength - bytesUsed;
                    if (remaining % track.SectorSize != 0)
                        throw new InvalidDataException("CUE 轨道文件的末尾不是完整扇区。");
                    endFrame = storedStart + remaining / track.SectorSize;
                }

                long storedFrames = endFrame - storedStart;
                if (endFrame <= track.LastIndexFrame || storedFrames > (dataLength - bytesUsed) / track.SectorSize)
                    throw new InvalidDataException("CUE 轨道索引重叠或超出伴随文件。");
                long offset = dataOffset + bytesUsed + (start - storedStart) * track.SectorSize;
                // Synthetic gaps occupy disc addresses. Stored gaps consume bytes, but are outside INDEX 01 audio/data.
                long startLba = checked(discFrame + start + track.Pregap);
                tracks.Add(new TrackInfo(track.Number, companion, offset, endFrame - start, track.Mode,
                    track.SectorSize, track.Mode == TrackMode.Audio && file.Type == CueFileType.Motorola,
                    track.Session, startLba));
                discFrame = checked(discFrame + track.Pregap + track.Postgap);
                bytesUsed += storedFrames * track.SectorSize;
                fileFrame = endFrame;
            }
            discFrame = checked(discFrame + fileFrame);
        }

        var sessions = tracks.GroupBy(track => track.Session)
            .Select(group => new SessionInfo(group.Key, group.ToArray())).ToArray();
        string format = tracks.All(track => track.Mode == TrackMode.Audio) ? "CueAudio" : "BIN/CUE";
        return new DiscInfo(format, sessions, companions.ToArray());
    }

    private static List<CueFile> Parse(string text, CancellationToken token)
    {
        var files = new List<CueFile>();
        CueFile? file = null;
        CueTrack? track = null;
        int session = 1;
        int lastSession = 0;
        int lastTrackNumber = 0;
        using var lines = new StringReader(text);
        while (lines.ReadLine() is { } line)
        {
            token.ThrowIfCancellationRequested();
            ReadOnlySpan<char> rest = line.AsSpan().TrimStart();
            if (rest.IsEmpty || rest[0] == ';') continue;
            ReadOnlySpan<char> command = Word(ref rest);
            if (command.Equals("REM", StringComparison.OrdinalIgnoreCase))
            {
                if (!Word(ref rest).Equals("SESSION", StringComparison.OrdinalIgnoreCase)) continue;
                int number = Number(Word(ref rest));
                EndOfCommand(rest);
                if (number < 1 || number > 99 || (lastTrackNumber == 0 ? number != 1 : number <= session) ||
                    lastSession != session && lastTrackNumber != 0)
                    throw new InvalidDataException("CUE 会话编号无效或缺少轨道。");
                session = number;
                continue;
            }

            switch (command.ToString().ToUpperInvariant())
            {
                case "FILE":
                    if (file is { Tracks.Count: 0 }) throw new InvalidDataException("CUE FILE 缺少轨道。");
                    string leaf = FileName(ref rest);
                    var type = Word(ref rest).ToString().ToUpperInvariant() switch
                    {
                        "BINARY" => CueFileType.Binary,
                        "MOTOROLA" => CueFileType.Motorola,
                        "WAVE" => CueFileType.Wave,
                        _ => throw new InvalidDataException("CUE 伴随文件编码不受支持。")
                    };
                    EndOfCommand(rest);
                    file = new CueFile(leaf, type);
                    files.Add(file);
                    track = null;
                    break;

                case "TRACK":
                    int trackNumber = Number(Word(ref rest));
                    if (file == null || trackNumber <= lastTrackNumber || trackNumber > 99)
                        throw new InvalidDataException("CUE 轨道编号无效或缺少 FILE。");
                    var (mode, stride) = ReadMode(Word(ref rest));
                    if (file.Type == CueFileType.Wave && mode != TrackMode.Audio)
                        throw new InvalidDataException("CUE WAVE 仅可声明音频轨道。");
                    EndOfCommand(rest);
                    track = new CueTrack(trackNumber, session, mode, stride);
                    file.Tracks.Add(track);
                    lastTrackNumber = trackNumber;
                    lastSession = session;
                    break;

                case "INDEX":
                    if (track == null || track.Session != session)
                        throw new InvalidDataException("CUE INDEX 缺少轨道。");
                    int index = Number(Word(ref rest));
                    long frame = Frames(Word(ref rest));
                    EndOfCommand(rest);
                    if (index <= track.LastIndexNumber || index > 99 || frame < track.LastIndexFrame ||
                        (index > 1 && track.IndexOne == null) || track.HasPostgap)
                        throw new InvalidDataException("CUE INDEX 顺序或位置无效。");
                    if (index == 0) track.IndexZero = frame;
                    if (index == 1) track.IndexOne = frame;
                    track.LastIndexNumber = index;
                    track.LastIndexFrame = frame;
                    break;

                case "PREGAP":
                    if (track == null || track.Session != session || track.LastIndexNumber >= 0 || track.HasPregap)
                        throw new InvalidDataException("CUE PREGAP 位置无效。");
                    track.Pregap = Frames(Word(ref rest));
                    track.HasPregap = true;
                    EndOfCommand(rest);
                    break;

                case "POSTGAP":
                    if (track == null || track.Session != session || track.IndexOne == null || track.HasPostgap)
                        throw new InvalidDataException("CUE POSTGAP 位置无效。");
                    track.Postgap = Frames(Word(ref rest));
                    track.HasPostgap = true;
                    EndOfCommand(rest);
                    break;

                case "CATALOG": case "CDTEXTFILE": case "FLAGS": case "ISRC":
                case "PERFORMER": case "SONGWRITER": case "TITLE":
                    break;

                default:
                    throw new InvalidDataException("CUE 包含无法识别的命令。");
            }
        }

        if (file is not { Tracks.Count: > 0 } || lastSession != session ||
            files.SelectMany(item => item.Tracks).Any(item => item.IndexOne == null))
            throw new InvalidDataException("CUE 缺少有效轨道或 INDEX 01。");
        return files;
    }

    private static (long Offset, long Length) ReadWave(Stream stream, CancellationToken token)
    {
        Span<byte> riff = stackalloc byte[12];
        if (stream.Length < riff.Length) throw new InvalidDataException("CUE WAVE 文件头被截断。");
        stream.ReadExactly(riff);
        long end = 8L + BinaryPrimitives.ReadUInt32LittleEndian(riff[4..]);
        if (!riff[..4].SequenceEqual("RIFF"u8) || !riff[8..].SequenceEqual("WAVE"u8) ||
            end < riff.Length || end > stream.Length)
            throw new InvalidDataException("CUE WAVE 文件头或长度无效。");

        long dataOffset = -1;
        long dataLength = 0;
        bool format = false;
        int chunks = 0;
        Span<byte> header = stackalloc byte[8];
        Span<byte> fmt = stackalloc byte[40];
        while (stream.Position < end)
        {
            token.ThrowIfCancellationRequested();
            if (++chunks > 65_536 || end - stream.Position < header.Length)
                throw new InvalidDataException("CUE WAVE 块数量或大小无效。");
            stream.ReadExactly(header);
            long size = BinaryPrimitives.ReadUInt32LittleEndian(header[4..]);
            long next = stream.Position + size + (size & 1);
            if (next > end) throw new InvalidDataException("CUE WAVE 块超出文件。");
            if (header[..4].SequenceEqual("fmt "u8))
            {
                if (format || size < 16) throw new InvalidDataException("CUE WAVE 的 fmt 块无效。");
                var fields = fmt[..(int)Math.Min(size, fmt.Length)];
                stream.ReadExactly(fields);
                ValidateWaveFormat(fields, size);
                format = true;
            }
            else if (header[..4].SequenceEqual("data"u8))
            {
                if (dataOffset >= 0) throw new InvalidDataException("CUE WAVE 包含重复的 data 块。");
                dataOffset = stream.Position;
                dataLength = size;
            }
            stream.Position = next;
        }
        if (!format || dataOffset < 0 || dataLength <= 0 || dataLength % AudioSectorBytes != 0)
            throw new InvalidDataException("CUE WAVE 缺少完整的 CD-DA PCM 扇区。");
        return (dataOffset, dataLength);
    }

    private static void ValidateWaveFormat(ReadOnlySpan<byte> fields, long size)
    {
        int tag = BinaryPrimitives.ReadUInt16LittleEndian(fields);
        bool pcm = tag == 1 || (tag == 0xFFFE && fields.Length >= 40 &&
            BinaryPrimitives.ReadUInt16LittleEndian(fields[16..]) is >= 22 and var extension &&
            extension <= size - 18 && BinaryPrimitives.ReadUInt16LittleEndian(fields[18..]) == 16 &&
            new Guid(fields[24..40]) == new Guid("00000001-0000-0010-8000-00aa00389b71"));
        if (!pcm || BinaryPrimitives.ReadUInt16LittleEndian(fields[2..]) != 2 ||
            BinaryPrimitives.ReadUInt32LittleEndian(fields[4..]) != 44_100 ||
            BinaryPrimitives.ReadUInt32LittleEndian(fields[8..]) != 176_400 ||
            BinaryPrimitives.ReadUInt16LittleEndian(fields[12..]) != 4 ||
            BinaryPrimitives.ReadUInt16LittleEndian(fields[14..]) != 16)
            throw new InvalidDataException("CUE WAVE 需要 44.1 kHz、16-bit 双声道 PCM。");
    }

    private static (TrackMode Mode, int Stride) ReadMode(ReadOnlySpan<char> name) => name.ToString().ToUpperInvariant() switch
    {
        "AUDIO" => (TrackMode.Audio, AudioSectorBytes),
        "MODE1/2048" => (TrackMode.Mode1, 2048),
        "MODE1/2352" => (TrackMode.Mode1, 2352),
        "MODE2/2048" => (TrackMode.Mode2Form1, 2048),
        "MODE2/2324" => (TrackMode.Mode2Form2, 2324),
        "MODE2/2336" => (TrackMode.Mode2, 2336),
        "MODE2/2352" => (TrackMode.Mode2, 2352),
        _ => throw new InvalidDataException("CUE 轨道扇区格式不受支持。")
    };

    private static string Decode(ReadOnlySpan<byte> bytes)
    {
        try
        {
            if (bytes.StartsWith(Encoding.UTF8.Preamble)) return Utf8.GetString(bytes[3..]);
            if (bytes.StartsWith(Encoding.Unicode.Preamble)) return new UnicodeEncoding(false, false, true).GetString(bytes[2..]);
            if (bytes.StartsWith(Encoding.BigEndianUnicode.Preamble)) return new UnicodeEncoding(true, false, true).GetString(bytes[2..]);
            try { return Utf8.GetString(bytes); }
            catch (DecoderFallbackException) { return DataJson.Japanese.GetString(bytes); }
        }
        catch (DecoderFallbackException ex) { throw new InvalidDataException("CUE 文本编码无效。", ex); }
    }

    private static string FileName(ref ReadOnlySpan<char> rest)
    {
        if (rest.IsEmpty || rest[0] != '"') return Word(ref rest).ToString();
        int end = rest[1..].IndexOf('"') + 1;
        if (end <= 1 || end + 1 >= rest.Length || !char.IsWhiteSpace(rest[end + 1]))
            throw new InvalidDataException("CUE FILE 名称引号无效。");
        string leaf = rest[1..end].ToString();
        rest = rest[(end + 1)..].TrimStart();
        return leaf;
    }

    private static ReadOnlySpan<char> Word(ref ReadOnlySpan<char> rest)
    {
        int length = 0;
        while (length < rest.Length && !char.IsWhiteSpace(rest[length])) length++;
        var word = rest[..length];
        rest = rest[length..].TrimStart();
        return word;
    }

    private static void EndOfCommand(ReadOnlySpan<char> rest)
    {
        if (!rest.IsEmpty && rest[0] != ';') throw new InvalidDataException("CUE 命令含多余字段。");
    }

    private static int Number(ReadOnlySpan<char> text) =>
        int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out int value) && value >= 0
            ? value : throw new InvalidDataException("CUE 数值格式无效。");

    private static long Frames(ReadOnlySpan<char> text)
    {
        int first = text.IndexOf(':');
        int last = text.LastIndexOf(':');
        if (first < 2 || first > 5 || last - first != 3 || text.Length - last != 3)
            throw new InvalidDataException("CUE 时间戳需要 MM:SS:FF 格式。");
        int minutes = Number(text[..first]);
        int seconds = Number(text[(first + 1)..last]);
        int frames = Number(text[(last + 1)..]);
        if (seconds >= 60 || frames >= 75) throw new InvalidDataException("CUE 时间戳超过秒或扇区上限。");
        return (60L * minutes + seconds) * 75 + frames;
    }

    private enum CueFileType { Binary, Motorola, Wave }

    private sealed record CueFile(string Leaf, CueFileType Type)
    {
        internal List<CueTrack> Tracks { get; } = [];
    }

    private sealed record CueTrack(int Number, int Session, TrackMode Mode, int SectorSize)
    {
        internal long? IndexZero;
        internal long? IndexOne;
        internal int LastIndexNumber = -1;
        internal long LastIndexFrame;
        internal long Pregap;
        internal long Postgap;
        internal bool HasPregap;
        internal bool HasPostgap;
    }
}
