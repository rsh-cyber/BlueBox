using System.Buffers.Binary;

namespace BlueBox.Core;

internal static class IndexedAudioAndPack
{
    private const int MaxRows = 200_000;
    private const int MaxAudio = 64 * 1024 * 1024;
    internal const int OvkPrefix = 35, NwkPrefix = 44;
    private sealed record Row(string Name, long Offset, int Index, long Size);
    private sealed record DirectoryInfo(List<Row> Rows, byte Key);

    private static uint Number(ReadOnlySpan<byte> bytes) => BinaryPrimitives.ReadUInt32LittleEndian(bytes);

    private static (int Count, int Width, int Header) Layout(ReadOnlySpan<byte> head, long length, bool voice, bool nwk)
    {
        int header = voice ? 4 : 8;
        int width = nwk ? 12 : voice ? 16 : 136;
        if (head.Length < header || (!voice && !head.StartsWith("PACK"u8)))
            throw new InvalidDataException("包头与读取器不匹配。");
        uint count = Number(head[(header - 4)..]);
        if (count is 0 or > MaxRows || header + (long)count * width > length)
            throw new InvalidDataException("目录数量或长度越界。");
        return ((int)count, width, header);
    }

    private static DirectoryInfo Parse(string path, long length, bool voice, byte[] table, int count, int width, int header,
        CancellationToken token, bool distinctVoiceSlots = false)
    {
        long dataStart = header + table.Length;
        byte key = voice ? (byte)0 : table[127];
        if (key != 0)
            for (int j = 0; j < table.Length; j++) table[j] ^= key;
        var rows = new List<Row>(count);
        HashSet<uint>? slots = distinctVoiceSlots ? [] : null;
        string root = Path.GetDirectoryName(path)!;
        for (int i = 0; i < count; i++)
        {
            token.ThrowIfCancellationRequested();
            var rec = table.AsSpan(i * width, width);
            string name;
            int fields = 0;
            if (voice)
            {
                uint slot = Number(rec[8..]);
                if (slots != null && (slot >= 100_000 || !slots.Add(slot)))
                    throw new InvalidDataException("OVK 语音槽超出组范围或重复。");
                name = $"{Path.GetFileNameWithoutExtension(path)}#{slot:D5}.{(width == 12 ? "nwa" : "ogg")}";
            }
            else
            {
                fields = 128;
                int end = rec[..fields].IndexOf((byte)0);
                name = DataJson.Japanese.GetString(rec[..(end < 0 ? fields : end)]).Replace('\\','/');
                SafeFiles.Child(root,name);
            }
            long size = Number(rec[fields..]), offset = Number(rec[(fields+4)..]);
            if (offset < dataStart || offset > length || size > length-offset)
                throw new InvalidDataException($"条目 {i} 的范围越界。");
            rows.Add(new(name,offset,i,size));
        }
        return new(rows,key);
    }

    internal static FormatFinding Probe(ScanInventory scan, ScanFile file, byte[] head, string reader,
        string? engine = null, string? format = null, string? recognitionRoot = null, bool allowSparseBank = false)
    {
        bool voice=reader is "ovk" or "nwk";
        bool nwk=reader=="nwk";
        var layout = Layout(head,file.Length,voice,nwk);
        int bytes = checked(layout.Count * layout.Width);
        byte[] table = scan.Read(file,layout.Header,bytes);
        if (table.Length != bytes) throw new InvalidDataException("目录读取预算不足。");
        var index = Parse(file.Path,file.Length,voice,table,layout.Count,layout.Width,layout.Header,scan.Token, engine == SiglusGame.Id);
        if (voice)
        {
            bool sparse = allowSparseBank || file.Extension == (nwk ? ".nwk" : ".ovk");
            int prefixBytes = nwk ? NwkPrefix : OvkPrefix;
            var rows = sparse ? index.Rows.FindAll(row => row.Size >= prefixBytes && row.Size <= MaxAudio) : index.Rows;
            int samples = Math.Min(rows.Count, nwk || sparse ? 16 : 1);
            bool recognized = false;
            for (int sample = 0; sample < samples; sample++)
            {
                var row = rows[(int)((long)sample * (rows.Count - 1) / Math.Max(1, samples - 1))];
                if (row.Size < prefixBytes) continue;
                var prefix = scan.Read(file, row.Offset, prefixBytes);
                recognized = nwk ? RealLiveNwa.AcceptsHeader(prefix, row.Size) :
                    prefix.Length == OvkPrefix && prefix.AsSpan().StartsWith("OggS"u8) &&
                    prefix.AsSpan(28, 7).SequenceEqual("\x01vorbis"u8);
                if (recognized) break;
            }
            if (!recognized) throw new InvalidDataException(nwk ? "NWK 目录内抽验未找到有效的 NWA 音轨头。" :
                sparse ? "OVK 目录内抽验未找到有效的 Vorbis 识别包。" : "首条载荷的 Vorbis 识别包不匹配。");
        }
        return new(){File=file,RecognitionRoot=recognitionRoot,EngineId=engine??(voice?"reallive-voice":"advdx"),Format=format??(nwk?"NWK":voice?"OVK":"PKD/AdvDX"),
            Role="archive",Strong=true,NativeReadable=true,Entries=index.Rows.Count,Description="全部目录范围通过，导出时按条目复核"};
    }

    internal static IEnumerable<ResourceSlice> Read(string path, bool voice, CancellationToken token, Action<string,string,string>? rejected,
        string? verifiedFormat=null, bool distinctVoiceSlots=false)
    {
        using var stream=File.OpenRead(path);
        var header = new byte[voice?4:8];
        stream.ReadExactly(header);
        bool nwk = voice && (verifiedFormat=="NWK" || (verifiedFormat==null && Path.GetExtension(path).Equals(".nwk",StringComparison.OrdinalIgnoreCase)));
        var layout=Layout(header,stream.Length,voice,nwk);
        var table=new byte[layout.Count*layout.Width];
        stream.ReadExactly(table);
        var index=Parse(path,stream.Length,voice,table,layout.Count,layout.Width,layout.Header,token,distinctVoiceSlots);
        foreach (var row in index.Rows)
        {
            token.ThrowIfCancellationRequested();
            byte[]? verified = null;
            if (voice)
            {
                if (row.Size > MaxAudio) { rejected?.Invoke(path,row.Name,"音轨超过 64 MiB 校验预算"); continue; }
                stream.Position=row.Offset;
                var data=new byte[(int)row.Size];
                stream.ReadExactly(data);
                if (nwk)
                {
                    try
                    {
                        if (!RealLiveNwa.AcceptsHeader(data,row.Size)) throw new InvalidDataException("NWA 音轨头与目录长度不符。");
                        verified=RealLiveNwa.Wave(data,token);
                    }
                    catch (Exception ex) when (ex is InvalidDataException or OverflowException)
                    { rejected?.Invoke(path,row.Name,ex.Message); continue; }
                }
                else
                {
                    if (!BurikoArchive.VorbisPages(data,token)) { rejected?.Invoke(path,row.Name,"音轨未通过 Vorbis 页序、末页或 CRC 校验"); continue; }
                    verified=data;
                }
            }
            yield return new(path,nwk ? Path.ChangeExtension(row.Name,".wav") : row.Name,row.Offset,row.Size,verified,Decoder:nwk?"NWK-NWA-PCM":voice?"OVK-Vorbis":"AdvDX-PKD")
                {ArchiveIndex=row.Index,OriginalName=row.Name,XorKey=index.Key};
        }
    }
}
