using System.Buffers.Binary;
using System.Numerics;
using System.Text;
using System.Text.Json;

namespace BlueBox.Core;

internal static partial class MusicSequenceFormats
{
    private const long MaxInputBytes = 128 * 1024 * 1024;
    private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    private sealed record MusicInfo(string Format, string Name, int Channels, int Tracks = 0, int Orders = 0,
        int Patterns = 0, int Instruments = 0, int Samples = 0, int? MidiFormat = null, int? TicksPerQuarter = null,
        int? SmpteFramesPerSecond = null, int? SmpteTicksPerFrame = null, int Events = 0, int TempoChanges = 0,
        int? InitialTempoUsPerBeat = null, int TimeSignatureChanges = 0, int? FirstTimeSignatureNumerator = null,
        int? FirstTimeSignatureDenominator = null, long LongestTrackTicks = 0, string? Detail = null);

    private sealed class MidiStats
    {
        internal int Events;
        internal int Tempos;
        internal int Meters;
        internal int? InitialTempo;
        internal int? FirstNumerator;
        internal int? FirstDenominator;
        internal uint Channels;
    }

    internal static bool Handles(string tag) => tag is "MIDI" or "MOD" or "S3M" or "XM" or "IT";

    internal static string? Candidate(ScanInventory scan, ScanFile file, byte[] head)
    {
        ReadOnlySpan<byte> header = head;
        if (header.StartsWith("MThd"u8)) return "MIDI";
        if (header.StartsWith("Extended Module: "u8)) return "XM";
        if (file.Extension == ".it" && header.StartsWith("IMPM"u8)) return "IT";
        if (file.Extension == ".s3m" && header.Length >= 48 && header[44..48].SequenceEqual("SCRM"u8)) return "S3M";
        if (file.Extension == ".mod" && ModChannels(scan.Read(file, 1080, 4)) != 0) return "MOD";
        return null;
    }

    internal static (int Count, string? Detail) Inspect(Stream input, string path, string tag, CancellationToken token)
    {
        var info = Parse(input, tag, token);
        string summary = tag == "MIDI"
            ? $"MIDI format {info.MidiFormat}，{info.Tracks} 轨，{info.Events} 个事件，{info.TempoChanges} 个速度事件，{info.TimeSignatureChanges} 个节拍事件"
            : $"{tag}，{info.Channels} 声道，{info.Patterns} 个模式，{info.Samples} 个样本槽";
        return (2, summary + (info.Detail is { } detail ? "。" + detail : "。"));
    }

    internal static IEnumerable<ResourceSlice> Read(string path, string tag, CancellationToken token,
        Action<string, string, string>? reject)
    {
        using var input = File.OpenRead(path);
        var info = Parse(input, tag, token);
        string ext = tag == "MIDI" ? ".mid" : "." + tag.ToLowerInvariant();
        string name = Path.GetFileName(path);
        string output = tag == "MIDI" && Path.GetExtension(name).Equals(".midi", StringComparison.OrdinalIgnoreCase)
            ? name : Path.ChangeExtension(name, ext);
        yield return new(path, output, 0, input.Length, Decoder: tag)
        { OriginalName = name, ArchiveIndex = 0, Role = "music", ArchiveLayout = tag };
        yield return new(path, output + ".metadata.json", 0, 0, JsonSerializer.SerializeToUtf8Bytes(info, Json), tag)
        { OriginalName = name + ".metadata.json", ArchiveIndex = 1, ArchiveLayout = tag, Role = "music-metadata" };
    }

    private static MusicInfo Parse(Stream input, string tag, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (input.Length > MaxInputBytes) throw new InvalidDataException($"{tag} 超出音乐资源读取上限。");
        return tag switch
        {
            "MIDI" => Midi(input, token), "MOD" => Mod(input, token), "S3M" => S3m(input, token),
            "XM" => Xm(input, token), "IT" => It(input, token), _ => throw new NotSupportedException(tag)
        };
    }

    private static MusicInfo Midi(Stream input, CancellationToken token)
    {
        Span<byte> header = stackalloc byte[14];
        ReadAt(input, 0, header, "MIDI 文件头");
        uint headerLength = Big32(header[4..]);
        Require(header.StartsWith("MThd"u8) && headerLength >= 6 && 8 + (long)headerLength <= input.Length, "MIDI 文件头");
        int format = Big16(header[8..]);
        int count = Big16(header[10..]);
        ushort division = Big16(header[12..]);
        Require(format <= 2 && count is >= 1 and <= 1024 && (format != 0 || count == 1), "MIDI 格式或轨数");
        int? ticks = null, fps = null, ticksPerFrame = null;
        if ((division & 0x8000) == 0)
        {
            Require(division != 0, "MIDI 时间分辨率");
            ticks = division;
        }
        else
        {
            fps = -unchecked((sbyte)(division >> 8));
            ticksPerFrame = division & 255;
            Require(fps is 24 or 25 or 29 or 30 && ticksPerFrame > 0, "MIDI SMPTE 时间分辨率");
        }

        int tracks = 0;
        var stats = new MidiStats();
        long longest = 0, position = 8 + headerLength;
        for (int chunks = 0; position < input.Length; chunks++)
        {
            token.ThrowIfCancellationRequested();
            Require(chunks < 8192, "MIDI 分块计数");
            ReadAt(input, position, header[..8], "MIDI 分块头");
            uint length = Big32(header[4..]);
            position += 8;
            Require(length <= input.Length - position, "MIDI 音轨分块");
            if (header.StartsWith("MTrk"u8))
            {
                Require(++tracks <= count && length is >= 4 and <= 16 * 1024 * 1024, "MIDI 音轨大小或计数");
                byte[] data = new byte[length];
                ReadAt(input, position, data, "MIDI 音轨");
                var track = MidiTrack(data, token, stats);
                longest = Math.Max(longest, track);
            }
            position += length;
        }
        Require(tracks == count, "MIDI 音轨总数");
        return new("MIDI", "", BitOperations.PopCount(stats.Channels), Tracks: tracks, MidiFormat: format, TicksPerQuarter: ticks,
            SmpteFramesPerSecond: fps, SmpteTicksPerFrame: ticksPerFrame, Events: stats.Events, TempoChanges: stats.Tempos,
            InitialTempoUsPerBeat: format == 2 || fps.HasValue ? null : stats.InitialTempo ?? 500000,
            TimeSignatureChanges: stats.Meters,
            FirstTimeSignatureNumerator: format == 2 ? null : stats.FirstNumerator,
            FirstTimeSignatureDenominator: format == 2 ? null : stats.FirstDenominator, LongestTrackTicks: longest,
            Detail: fps == 29 ? "SMPTE 29 表示 29.97 drop-frame。" : null);
    }

    private static long MidiTrack(ReadOnlySpan<byte> data, CancellationToken token, MidiStats stats)
    {
        long ticks = 0;
        int cursor = 0, running = 0;
        while (cursor < data.Length)
        {
            if ((stats.Events & 1023) == 0) token.ThrowIfCancellationRequested();
            Require(++stats.Events <= 2_000_000, "MIDI 事件数量");
            ticks += Variable(data, ref cursor);
            Require(cursor < data.Length, "MIDI 事件");
            int status = data[cursor];
            if (status >= 128) cursor++;
            else if (running != 0) status = running;
            else throw new InvalidDataException("MIDI 运行状态缺少先前的通道事件。");

            if (status < 0xf0)
            {
                running = status;
                stats.Channels |= 1u << (status & 15);
                int length = (status >> 4) is 0xc or 0xd ? 1 : 2;
                Require(length <= data.Length - cursor, "MIDI 通道事件");
                for (int field = 0; field < length; field++)
                    if (data[cursor++] >= 128) throw new InvalidDataException("MIDI 通道状态或参数无效。");
                continue;
            }

            running = 0;
            int meta = -1;
            if (status == 0xff)
            {
                Require(cursor < data.Length, "MIDI 元事件头");
                meta = data[cursor++];
                if (meta >= 128) throw new InvalidDataException("MIDI 元事件类型无效。");
            }
            else if (status is not (0xf0 or 0xf7))
                throw new InvalidDataException("MIDI 音轨包含不适用的系统状态。");
            int size = Variable(data, ref cursor);
            Require(size <= data.Length - cursor, "MIDI 元事件或 SysEx");
            if (meta == 0x2f)
            {
                Require(size == 0 && cursor == data.Length, "MIDI EndOfTrack");
                return ticks;
            }
            if (meta == 0x51)
            {
                Require(size >= 3, "MIDI 速度事件");
                int tempo = data[cursor] << 16 | data[cursor + 1] << 8 | data[cursor + 2];
                Require(tempo > 0, "MIDI 速度值");
                if (ticks == 0) stats.InitialTempo ??= tempo;
                stats.Tempos++;
            }
            if (meta == 0x58)
            {
                Require(size >= 4 && data[cursor] > 0 && data[cursor + 1] <= 15, "MIDI 节拍事件");
                stats.FirstNumerator ??= data[cursor];
                stats.FirstDenominator ??= 1 << data[cursor + 1];
                stats.Meters++;
            }
            cursor += size;
        }
        throw new InvalidDataException("MIDI 音轨边界缺少 EndOfTrack。");
    }

    private static int Variable(ReadOnlySpan<byte> data, ref int cursor)
    {
        int number = 0;
        for (int i = 0; i < 4; i++)
        {
            if (cursor == data.Length) throw new InvalidDataException("MIDI 变长整数截断。");
            byte next = data[cursor++];
            number = number << 7 | next & 127;
            if (next < 128) return number;
        }
        throw new InvalidDataException("MIDI 变长整数超过四字节。");
    }

    private static ushort Big16(ReadOnlySpan<byte> bytes) => BinaryPrimitives.ReadUInt16BigEndian(bytes);
    private static uint Big32(ReadOnlySpan<byte> bytes) => BinaryPrimitives.ReadUInt32BigEndian(bytes);
    private static ushort U16(ReadOnlySpan<byte> bytes) => BinaryPrimitives.ReadUInt16LittleEndian(bytes);
    private static uint U32(ReadOnlySpan<byte> bytes) => BinaryPrimitives.ReadUInt32LittleEndian(bytes);
    private static string Title(ReadOnlySpan<byte> field) => Encoding.Latin1.GetString(field.TrimEnd((byte)0)).Trim();

    private static void ReadAt(Stream input, long offset, Span<byte> data, string area)
    {
        Require(offset >= 0 && offset <= input.Length - data.Length, area);
        input.Position = offset;
        input.ReadExactly(data);
    }

    private static void Require(bool valid, string context)
    {
        if (!valid) throw new InvalidDataException($"{context} 的边界或字段无效。");
    }
}
