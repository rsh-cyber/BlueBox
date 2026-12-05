using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace BlueBox.Core;

internal static class BurikoArchive
{
    internal const string Engine = "BGI / Ethornell";
    internal const string Format = "BURIKO ARC20";
    internal const string LegacyFormat = "BGI PackFile";
    private sealed record Layout(string Format, int Width, int NameBytes);
    private static Layout Identify(ReadOnlySpan<byte> head) =>
        head.StartsWith("BURIKO ARC20"u8) ? new(Format, 128, 96) :
        head.StartsWith("PackFile    "u8) ? new(LegacyFormat, 32, 16) :
        throw new InvalidDataException("BGI 魔数不匹配。");
    private const int MaxRecords = 200_000;
    private const int MaxDecodedInput = 64 * 1024 * 1024;
    private sealed record Row(string Name, long Offset, long Length, int Index);
    internal sealed record IndexedAudio(string Name, int Index, string Extension);

    private static uint U32(ReadOnlySpan<byte> bytes, int offset) =>
        BinaryPrimitives.ReadUInt32LittleEndian(bytes[offset..]);

    private static int Count(ReadOnlySpan<byte> header, long fileSize, Layout layout)
    {
        if (header.Length < 16)
            throw new InvalidDataException("BGI 文件头不完整。");
        uint count = U32(header, 12);
        if (count is 0 or > MaxRecords || 16L + count * layout.Width > fileSize)
            throw new InvalidDataException("BGI 目录大小越界。");
        return (int)count;
    }

    private static List<Row> DirectoryRows(byte[] table, string root, long size, Layout layout, CancellationToken token)
    {
        var result = new List<Row>(table.Length / layout.Width);
        long dataStart = 16L + table.Length;
        for (int i = 0; i < table.Length; i += layout.Width)
        {
            token.ThrowIfCancellationRequested();
            var r = table.AsSpan(i, layout.Width);
            int end = r[..layout.NameBytes].IndexOf((byte)0);
            string name = DataJson.Japanese.GetString(r[..(end < 0 ? layout.NameBytes : end)]).Replace('\\', '/');
            SafeFiles.Child(root, name);
            long offset = dataStart + U32(r, layout.NameBytes), length = U32(r, layout.NameBytes + 4);
            if (offset > size || length > size - offset)
                throw new InvalidDataException($"BGI 条目 {i / layout.Width} 的数据范围越界。");
            result.Add(new(name, offset, length, i / layout.Width));
        }
        return result;
    }

    internal static void Inspect(ScanInventory scan, ScanFile file, byte[] head)
    {
        var layout = Identify(head);
        int count = 0;
        string warning = "";
        try
        {
            int declared = Count(head, file.Length, layout);
            byte[] table = scan.Read(file, 16, declared * layout.Width);
            if (table.Length != declared * layout.Width) throw new InvalidDataException("扫描预算或读取条件不足，目录待复核。");
            count = DirectoryRows(table, file.Directory, file.Length, layout, scan.Token).Count;
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or ArgumentException)
        { warning = ex.Message; }
        scan.Findings.Add(new() { File = file, EngineId = "bgi", Format = layout.Format, Role = "archive",
            Entries = count, Strong = count > 0, NativeReadable = count > 0, Warning = warning,
            Description = count > 0 ? "BGI 目录名称及全部条目边界已核验" : "BGI 文件头命中，目录待核验" });
    }

    internal static IEnumerable<ResourceSlice> Read(string path, List<string> warnings, CancellationToken token)
    {
        using var input = File.OpenRead(path);
        var rows = ReadDirectory(input, token, out _);
        var prefix = new byte[144];
        foreach (var row in rows)
        {
            token.ThrowIfCancellationRequested();
            input.Position = row.Offset;
            int n = (int)Math.Min(prefix.Length, row.Length);
            input.ReadExactly(prefix.AsSpan(0, n));
            ResourceSlice slice;
            try { slice = OpenEntry(input, row, prefix.AsSpan(0, n), token); }
            catch (Exception ex) when (ex is InvalidDataException or OverflowException)
            {
                string issue = "保留未还原原件：" + ex.Message;
                warnings.Add($"{Path.GetFileName(path)} #{row.Index} {row.Name}：{issue}");
                slice = new(path, row.Name + ".raw", row.Offset, row.Length, Decoder: "BGI-raw") { Issue = issue };
            }
            yield return slice with { ArchiveIndex = row.Index, OriginalName = row.Name };
        }
    }

    private static List<Row> ReadDirectory(FileStream input, CancellationToken token, out string format)
    {
        var head = new byte[16];
        input.ReadExactly(head);
        var layout = Identify(head);
        format = layout.Format;
        int count = Count(head, input.Length, layout);
        var table = new byte[count * layout.Width];
        input.ReadExactly(table);
        return DirectoryRows(table, Path.GetDirectoryName(input.Name)!, input.Length, layout, token);
    }

    internal static IReadOnlyList<IndexedAudio> FindAudioEntries(string path, string format, long count, string fingerprint,
        Func<string, int, bool> relevant, CancellationToken token)
    {
        using var input = File.OpenRead(path);
        var rows = ReadDirectory(input, token, out var actualFormat);
        if (actualFormat != format || rows.Count != count) return [];
        var candidates = rows.Where(row => row.Length is >= 12 and <= MaxDecodedInput && relevant(row.Name, row.Index)).ToArray();
        if (candidates.Length == 0) return [];

        input.Position = 0;
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[128 * 1024];
        int read;
        while ((read = input.Read(buffer)) > 0)
        {
            token.ThrowIfCancellationRequested();
            hash.AppendData(buffer, 0, read);
        }
        if (!StringComparer.OrdinalIgnoreCase.Equals(fingerprint, Convert.ToHexString(hash.GetHashAndReset()))) return [];

        var result = new List<IndexedAudio>();
        var head = new byte[12];
        foreach (var row in candidates)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                input.Position = row.Offset;
                input.ReadExactly(head);
                long offset = row.Offset;
                int length = checked((int)row.Length);
                if (head.AsSpan(4, 4).SequenceEqual("bw  "u8))
                {
                    (offset, length) = BwPayload(row, head);
                    if (length < head.Length) continue;
                    input.Position = offset;
                    input.ReadExactly(head);
                }
                string? extension = head.AsSpan(0, 4).SequenceEqual("OggS"u8) ? ".ogg" :
                    head.AsSpan(0, 4).SequenceEqual("RIFF"u8) && head.AsSpan(8, 4).SequenceEqual("WAVE"u8) ? ".wav" : null;
                if (extension == null) continue;
                var bytes = new byte[length];
                input.Position = offset;
                input.ReadExactly(bytes);
                using var clip = new MemoryStream(bytes, writable: false);
                if (ScriptAudioProof.VerifiedDigest(clip, token) != null)
                    result.Add(new(row.Name, row.Index, extension));
            }
            catch (Exception ex) when (ex is EndOfStreamException or InvalidDataException) { }
        }
        return result;
    }

    private static (long Offset, int Length) BwPayload(Row row, ReadOnlySpan<byte> prefix)
    {
        uint header = U32(prefix, 0);
        if (prefix.Length < 12 || header < 12 || header > row.Length ||
            U32(prefix, 8) != row.Length - header || row.Length - header > MaxDecodedInput)
            throw new InvalidDataException("BW 音频长度不符或超出当前上限。");
        return (row.Offset + header, (int)(row.Length - header));
    }

    private static ResourceSlice OpenEntry(FileStream input, Row row, ReadOnlySpan<byte> prefix, CancellationToken token)
    {
        string name = row.Name;
        ResourceSlice Slice(string ext, string decoder, byte[]? decoded = null)
        {
            string output = name.EndsWith(ext, StringComparison.OrdinalIgnoreCase) ? name : name + ext;
            return new(input.Name, output, row.Offset, row.Length, decoded, decoder);
        }
        if (prefix.Length >= 8 && prefix.Slice(4,4).SequenceEqual("bw  "u8))
        {
            var (offset, length) = BwPayload(row, prefix);
            input.Position = offset;
            byte[] ogg = new byte[length];
            input.ReadExactly(ogg);
            if (!VorbisPages(ogg, token)) throw new InvalidDataException("BW 内层未通过 Vorbis 包头、页序或 CRC 检查。");
            return Slice(".ogg", "BW-Vorbis", ogg);
        }
        if (prefix.StartsWith("CompressedBG___\0"u8)) return Slice(".cbg", "CompressedBG-raw");
        if (prefix.StartsWith("BF_Movie"u8)) return Slice(".bm", "BF-Movie-raw");
        if (prefix.StartsWith("DSC FORMAT 1.00\0"u8))
        {
            if (row.Length > MaxDecodedInput) throw new InvalidDataException("DSC 载荷超过单项上限。");
            input.Position = row.Offset;
            var packed = new byte[(int)row.Length];
            input.ReadExactly(packed);
            byte[] plain = BurikoDsc.Decode(packed, token);
            if (plain.AsSpan().StartsWith("BurikoCompiledScriptVer1.00\0"u8)) return Slice(".bsc", "DSC-scenario", plain);
            if (plain.AsSpan().StartsWith("CompressedBG___\0"u8)) return Slice(".cbg", "DSC-CompressedBG", plain);
            if (plain.Length>=16 && plain.AsSpan(8,8).IndexOfAnyExcept((byte)0)<0)
            {
                int w=BitConverter.ToUInt16(plain),h=BitConverter.ToUInt16(plain,2),depth=BitConverter.ToInt32(plain,4);
                if (depth is 8 or 24 or 32 && w>0 && h>0 && (long)w*h<=PgdDecoder.MaxPixels && 16L+(long)w*h*(depth/8)==plain.Length)
                {
                    var pixels=new byte[w*h*4];
                    int stride=depth/8;
                    for (int i=0;i<w*h;i++)
                    {
                        int src=16+i*stride, dst=i*4;
                        pixels[dst]=plain[src]; pixels[dst+1]=plain[src+(stride>1?1:0)];
                        pixels[dst+2]=plain[src+(stride>1?2:0)]; pixels[dst+3]=stride==4?plain[src+3]:(byte)255;
                    }
                    return Slice(".png","DSC-bitmap",PgdPng.Encode(new(){Width=w,Height=h,Bgra=pixels},token));
                }
            }
            return Slice(".bin", "DSC", plain);
        }
        if (prefix.StartsWith(new byte[]{0,0,1,0xba}))
            return AssetKinds.IsVideo(name) ? new(input.Name,name,row.Offset,row.Length,Decoder:"MPEG-PS") : Slice(".mpg","MPEG-PS");
        return new(input.Name, name, row.Offset, row.Length);
    }

    internal static bool VorbisPages(ReadOnlySpan<byte> data, CancellationToken token)
    {
        if (data.Length < 58 || !data.StartsWith("OggS"u8) || data[5] != 2 || data[26] != 1 || data[27] != 30 ||
            !data.Slice(28,7).SequenceEqual("\x01vorbis"u8)) return false;
        return SingleOggStream(data,token);
    }

    internal static bool OpusPages(byte[] bytes,CancellationToken token)
    {
        ReadOnlySpan<byte> data=bytes;
        return data.Length>=47 && data.StartsWith("OggS\0\x02"u8) && data[26]==1 && data[27]>=19 &&
            data[28..].StartsWith("OpusHead"u8) && data[36] is >=1 and <=15 &&
            data[37] is 1 or 2 && data[46]==0 && SingleOggStream(data,token);
    }

    private static bool SingleOggStream(ReadOnlySpan<byte> data,CancellationToken token)
    {
        if (!MappedOggRepair.Validate(data,token)) return false;
        uint serial = U32(data,14), seq = 0;
        while (!data.IsEmpty)
        {
            if (U32(data,14) != serial || U32(data,18) != seq++) return false;
            int size = 27 + data[26];
            foreach (byte n in data[27..size]) size += n;
            bool end = (data[5] & 4) != 0;
            data = data[size..];
            if (end != data.IsEmpty) return false;
        }
        return true;
    }
}
