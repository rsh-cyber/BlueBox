using System.Buffers.Binary;
using System.Text;

namespace BlueBox.Core;

internal static class ExternalIsoMedia
{
    private const int MaxSamples = 2_000_000;
    private const int MaxChunks = 250_000;
    private sealed record Box(string Name, long Data, long End)
    {
        internal long Size => End - Data;
    }

    internal static bool Verify(FileStream stream, bool audioOnly, CancellationToken token)
    {
        var reader = new Reader(stream, token);
        var top = reader.Boxes(0, stream.Length);
        if (top.Count == 0 || top[0].Name != "ftyp" || top[0].Size < 8 ||
            top.Any(box => box.Name is "moof" or "mfra")) return false;
        var payloads = top.Where(box => box.Name == "mdat" && box.Size > 0).ToArray();
        var movie = One(top, "moov");
        if (payloads.Length is 0 or > 64 || movie == null) return false;
        bool video = false, audio = false;
        foreach (var track in reader.Boxes(movie.Data, movie.End).Where(box => box.Name == "trak"))
        {
            var media = One(reader.Boxes(track.Data, track.End), "mdia");
            if (media == null) return false;
            var mediaBoxes = reader.Boxes(media.Data, media.End);
            var handler = One(mediaBoxes, "hdlr");
            var info = One(mediaBoxes, "minf");
            if (handler is not { Size: >= 12 } || info == null) return false;
            string kind = reader.Type(handler.Data + 8);
            if (kind is not ("soun" or "vide") || !ValidTrack(reader, info, kind, payloads)) return false;
            audio |= kind == "soun";
            video |= kind == "vide";
        }
        return audioOnly ? audio && !video : video;
    }

    private static bool ValidTrack(Reader reader, Box info, string kind, Box[] payloads)
    {
        var children = reader.Boxes(info.Data, info.End);
        var dataInfo = One(children, "dinf");
        var sampleTable = One(children, "stbl");
        if (dataInfo == null || sampleTable == null) return false;
        var reference = One(reader.Boxes(dataInfo.Data, dataInfo.End), "dref");
        if (reference is not { Size: >= 20 } || reader.UInt(reference.Data) != 0 || reader.UInt(reference.Data + 4) != 1)
            return false;
        var references = reader.Boxes(reference.Data + 8, reference.End);
        if (references.Count != 1 || references[0] is not { Name: "url ", Size: 4 } local || reader.UInt(local.Data) != 1)
            return false;

        var boxes = reader.Boxes(sampleTable.Data, sampleTable.End);
        var descriptions = One(boxes, "stsd");
        var sizes = One(boxes, "stsz");
        var groups = One(boxes, "stsc");
        var timing = One(boxes, "stts");
        var offset32 = One(boxes, "stco");
        var offset64 = One(boxes, "co64");
        if (descriptions is not { Size: >= 24 } || sizes is not { Size: >= 12 } || groups is not { Size: >= 8 } ||
            timing is not { Size: >= 16 } ||
            (offset32 == null) == (offset64 == null)) return false;
        var offsets = offset32 ?? offset64!;
        if (offsets.Size < 8 || reader.UInt(descriptions.Data) != 0 || reader.UInt(descriptions.Data + 4) != 1 ||
            reader.UInt(sizes.Data) != 0 || reader.UInt(groups.Data) != 0 || reader.UInt(offsets.Data) != 0) return false;
        var codecs = reader.Boxes(descriptions.Data + 8, descriptions.End);
        if (codecs.Count != 1 || codecs[0].Size < 8 || reader.UShort(codecs[0].Data + 6) != 1) return false;
        var codec = codecs[0];
        if (kind == "vide"
            ? codec.Size < 78 || codec.Name is not ("avc1" or "avc3" or "hvc1" or "hev1" or "mp4v")
            : codec.Size < 28 || codec.Name is not ("mp4a" or "alac")) return false;

        uint sampleCount = reader.UInt(sizes.Data + 8), constantSize = reader.UInt(sizes.Data + 4);
        uint groupCount = reader.UInt(groups.Data + 4), chunkCount = reader.UInt(offsets.Data + 4);
        int offsetBytes = offset64 == null ? 4 : 8;
        if (sampleCount is 0 or > MaxSamples || groupCount is 0 or > MaxChunks || chunkCount is 0 or > MaxChunks ||
            sizes.Size != 12L + (constantSize == 0 ? 4L * sampleCount : 0) ||
            groups.Size != 8L + 12L * groupCount || offsets.Size != 8L + (long)offsetBytes * chunkCount ||
            !ValidTiming(reader, timing, sampleCount))
            return false;

        byte[] sampleSizes = constantSize == 0 ? reader.Table(sizes.Data + 12, checked((int)(4 * sampleCount))) : [];
        byte[] chunkOffsets = reader.Table(offsets.Data + 8, checked((int)(offsetBytes * chunkCount)));
        byte[] chunkMap = reader.Table(groups.Data + 8, checked((int)(12 * groupCount)));
        uint priorFirst = 0;
        for (int i = 0; i < groupCount; i++)
        {
            var group = chunkMap.AsSpan(i * 12, 12);
            uint first = BinaryPrimitives.ReadUInt32BigEndian(group);
            if (i == 0 && first != 1 || first <= priorFirst || first > chunkCount ||
                BinaryPrimitives.ReadUInt32BigEndian(group[4..]) == 0 || BinaryPrimitives.ReadUInt32BigEndian(group[8..]) != 1)
                return false;
            priorFirst = first;
        }

        int current = 0, sample = 0;
        for (int chunk = 1; chunk <= chunkCount; chunk++)
        {
            reader.Token.ThrowIfCancellationRequested();
            if (current + 1 < groupCount && BinaryPrimitives.ReadUInt32BigEndian(chunkMap.AsSpan((current + 1) * 12)) == chunk)
                current++;
            uint inChunk = BinaryPrimitives.ReadUInt32BigEndian(chunkMap.AsSpan(current * 12 + 4));
            if (inChunk > sampleCount - sample) return false;
            long bytes = constantSize * (long)inChunk;
            if (constantSize == 0)
            {
                for (int i = 0; i < inChunk; i++)
                {
                    uint length = BinaryPrimitives.ReadUInt32BigEndian(sampleSizes.AsSpan((sample + i) * 4));
                    if (length == 0) return false;
                    bytes += length;
                }
            }
            sample += (int)inChunk;
            var offset = chunkOffsets.AsSpan((chunk - 1) * offsetBytes);
            long start = offsetBytes == 4 ? BinaryPrimitives.ReadUInt32BigEndian(offset) : BinaryPrimitives.ReadInt64BigEndian(offset);
            if (!payloads.Any(payload => start >= payload.Data && start <= payload.End && bytes <= payload.End - start))
                return false;
        }
        return sample == sampleCount;
    }

    private static bool ValidTiming(Reader reader, Box timing, uint sampleCount)
    {
        if (reader.UInt(timing.Data) != 0) return false;
        uint count = reader.UInt(timing.Data + 4);
        if (count is 0 or > MaxSamples || timing.Size != 8L + 8L * count) return false;
        byte[] table = reader.Table(timing.Data + 8, checked((int)(count * 8)));
        long total = 0;
        for (int i = 0; i < count; i++)
        {
            if ((i & 4095) == 0) reader.Token.ThrowIfCancellationRequested();
            var row = table.AsSpan(i * 8, 8);
            uint runs = BinaryPrimitives.ReadUInt32BigEndian(row);
            if (runs == 0 || BinaryPrimitives.ReadUInt32BigEndian(row[4..]) == 0) return false;
            total += runs;
            if (total > sampleCount) return false;
        }
        return total == sampleCount;
    }

    private static Box? One(List<Box> boxes, string type)
    {
        var found = boxes.Where(box => box.Name == type).Take(2).ToArray();
        return found.Length == 1 ? found[0] : null;
    }

    private sealed class Reader(FileStream stream, CancellationToken token)
    {
        private int boxesRemaining = 8192;
        internal CancellationToken Token => token;

        internal List<Box> Boxes(long start, long end)
        {
            var result = new List<Box>();
            while (start < end)
            {
                token.ThrowIfCancellationRequested();
                if (--boxesRemaining < 0 || end - start < 8) throw InvalidBox();
                long size = UInt(start);
                string type = Type(start + 4);
                int header = 8;
                if (size == 1)
                {
                    if (end - start < 16) throw InvalidBox();
                    size = BinaryPrimitives.ReadInt64BigEndian(Table(start + 8, 8));
                    header = 16;
                }
                else if (size == 0) size = end - start;
                if (size < header || size > end - start) throw InvalidBox();
                result.Add(new(type, start + header, start + size));
                start += size;
            }
            return result;
        }

        internal string Type(long at) => Encoding.ASCII.GetString(Table(at, 4));
        internal uint UInt(long at) => BinaryPrimitives.ReadUInt32BigEndian(Table(at, 4));
        internal ushort UShort(long at) => BinaryPrimitives.ReadUInt16BigEndian(Table(at, 2));
        internal byte[] Table(long at, int size)
        {
            token.ThrowIfCancellationRequested();
            stream.Position = at;
            byte[] bytes = new byte[size];
            stream.ReadExactly(bytes);
            return bytes;
        }

        private static InvalidDataException InvalidBox() => new("ISO 媒体分块长度或数量无效。");
    }
}
