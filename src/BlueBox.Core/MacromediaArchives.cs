using System.Buffers.Binary;
using System.Globalization;
using System.Text;

namespace BlueBox.Core;

internal static partial class LegacyArchives
{
    private static bool IsDirectorStamp(ReadOnlySpan<byte> h)=>At(h,"XFIR"u8) || At(h,"RIFX"u8);
    private static bool IsSwfStamp(ReadOnlySpan<byte> h)=>At(h,"FWS"u8) || At(h,"CWS"u8) || At(h,"ZWS"u8);

    private static long DirectorArchiveBase(DirectoryReader reader)
    {
        if(IsDirectorStamp(reader.Read(0,4)))return 0;
        Check(At(reader.Read(0,2),"MZ"u8));
        var pe=ArchivePeHeaders(reader);
        long start=pe.PEHeader!.SizeOfHeaders;
        foreach(var section in pe.SectionHeaders)
        {
            Check(section.PointerToRawData>=0 && section.SizeOfRawData>=0);
            if(section.SizeOfRawData>0)start=Math.Max(start,(long)section.PointerToRawData+section.SizeOfRawData);
        }
        var target=reader.Read(start,8);
        if(At(target,"10JP"u8) || At(target,"59JP"u8))start=U32(target.AsSpan(4));
        Check(At(reader.Read(start,4),"XFIR"u8));
        return start;
    }

    private static void ReadDirectorArchive(DirectoryReader reader)
    {
        long start=DirectorArchiveBase(reader);
        var header=reader.Read(start,28).AsSpan();
        bool little=At(header,"XFIR"u8);
        Check(little || At(header,"RIFX"u8));
        Check(DirectorFourCc(header[8..],little) is "MV93" or "MC95" && DirectorFourCc(header[12..],little)=="imap");
        long end=start+8+DirectorDword(header[4..],little),map=DirectorDword(header[24..],little);
        Check(end<=reader.Length && map>=start+28 && map<=end-32);
        var mapHead=reader.Read(map,32).AsSpan();
        Check(DirectorFourCc(mapHead,little)=="mmap");
        int metadata=DirectorWord(mapHead[8..],little),rowSize=DirectorWord(mapHead[10..],little);
        int count=Count(DirectorDword(mapHead[16..],little));
        uint mapBytes=DirectorDword(mapHead[4..],little);
        Check(metadata>=24 && rowSize>=20 && count<=DirectorDword(mapHead[12..],little) && mapBytes<=end-map-8 &&
            mapBytes>=metadata+(long)count*rowSize && (long)count*rowSize<=32*1024*1024);
        var table=reader.Read(map+8+metadata,count*rowSize).AsSpan();
        bool keyTable=false,config=false,cast=false;
        for(int i=0;i<count;i++)
        {
            reader.Cancellation.ThrowIfCancellationRequested();
            var row=table.Slice(i*rowSize,rowSize);
            string code=DirectorFourCc(row,little);
            uint length=DirectorDword(row[4..],little),at=DirectorDword(row[8..],little);
            if(at==uint.MaxValue || length==0)continue;
            Check(at>=start+12 && at<=end-8-length);
            switch(code)
            {
                case "KEY*":
                    Check(length>=12);
                    var directory=reader.Read(at+8L,12).AsSpan();
                    uint slots=DirectorDword(directory[4..],little),used=DirectorDword(directory[8..],little);
                    Check(used<=slots && slots<=(length-12)/12);
                    keyTable=true;
                    continue;
                case "VWCF":case "DRCF":
                    Check(length>=0x48);
                    config=true;
                    continue;
                case "CAS*":case "MCsL":
                    cast=true;
                    continue;
            }
            if(code is not ("RTE0" or "RTE1" or "FXmp" or "VWFI" or "VWSC" or "Lscr" or "STXT" or "XMED" or "File"))continue;
            var section=reader.Read(at,8).AsSpan();
            Check(DirectorFourCc(section,little)==code && DirectorDword(section[4..],little)==length);
            string name=i.ToString("D6",CultureInfo.InvariantCulture)+"."+code;
            long payload=at+8L;
            if(code=="STXT")
            {
                Check(length>=8);
                var text=reader.Read(payload,8).AsSpan();
                uint skip=U32Be(text),bytes=U32Be(text[4..]);
                Check(skip>=8 && skip<=length && bytes<=length-skip);
                reader.Add(name,payload+skip,bytes,role:"script");
            }
            else if(code=="File")reader.Add(name,at,length+8L);
            else reader.Add(name,payload,length);
        }
        Check(keyTable && config && cast);
    }

    private static int DirectorWord(ReadOnlySpan<byte> data,bool little)=>little?U16(data):BinaryPrimitives.ReadUInt16BigEndian(data);

    private static uint DirectorDword(ReadOnlySpan<byte> data,bool little)=>little?U32(data):U32Be(data);

    private static string DirectorFourCc(ReadOnlySpan<byte> data,bool little)
    {
        Span<byte> code=stackalloc byte[4];
        data[..4].CopyTo(code);
        if(little)code.Reverse();
        return Encoding.ASCII.GetString(code);
    }

    private sealed class SwfAudioTrack(string name, byte format)
    {
        internal string Name { get; } = name;
        internal byte Format { get; } = format;
        internal int Size { get; set; }
        internal List<ReadOnlyMemory<byte>> Blocks { get; } = [];
    }

    private sealed class SwfOutput(DirectoryReader reader)
    {
        private int _remaining = LegacyCompression.MaxOutput;
        internal DirectoryReader Reader { get; } = reader;

        internal void CheckFits(long length) => SwfCheck(length <= _remaining, "资源累计大小超出预算");

        internal void Add(string name, ReadOnlyMemory<byte> data, int tag, string role, string issue = "")
        {
            CheckFits(data.Length);
            _remaining -= data.Length;
            Reader.Add(name, 0, Math.Min(data.Length, Reader.Length), Storage.Memory, bits: tag, mask: data.ToArray(), role: role, issue: issue);
        }
    }

    private static void ReadSwfArchive(DirectoryReader reader)
    {
        byte[] header = reader.Read(0, 8);
        uint declared = U32(header.AsSpan(4));
        SwfCheck(IsSwfStamp(header) && header[3] > 0 && declared is > 8 and <= LegacyCompression.MaxOutput &&
            reader.Length <= LegacyCompression.MaxOutput, "文件头或声明长度无效");
        int unpacked = (int)declared - 8;
        byte[] body = header[0] switch
        {
            (byte)'F' => reader.Read(8, checked((int)(reader.Length - 8)), LegacyCompression.MaxOutput),
            (byte)'C' when header[3] >= 6 => LegacyCompression.Inflate(reader.Read(8, checked((int)(reader.Length - 8)), LegacyCompression.MaxOutput),
                reader.Cancellation, unpacked),
            (byte)'Z' when header[3] >= 13 => ReadSwfLzma(reader, unpacked),
            _ => throw new InvalidDataException("SWF 版本与压缩类型不匹配。")
        };
        SwfCheck(body.Length == unpacked && body.Length >= 7, "展开长度或帧头无效");
        int bits = body[0] >> 3;
        int start = (5 + bits * 4 + 7) / 8 + 4;
        SwfCheck(bits > 0 && start <= body.Length - 2, "RECT 或帧率字段越界");
        int count = 0;
        ReadSwfTimeline(new SwfOutput(reader), body.AsMemory(start), "", 0, ref count, default);
    }

    private static byte[] ReadSwfLzma(DirectoryReader reader, int unpacked)
    {
        uint packed = reader.Dword(8);
        SwfCheck(packed >= 5 && packed + 17L == reader.Length, "ZWS 压缩长度或属性范围无效");
        byte[] wire = reader.Read(12, checked((int)packed + 5), LegacyCompression.MaxOutput);
        return UnityFsLzma.Decode(wire, unpacked, reader.Cancellation);
    }

    private static void ReadSwfTimeline(SwfOutput output, ReadOnlyMemory<byte> timeline, string scope, int depth,
        ref int count, ReadOnlyMemory<byte> jpegTables)
    {
        var reader = output.Reader;
        SwfCheck(depth <= 16, "嵌套 sprite 层数超限");
        int at = 0, streamIndex = 0;
        SwfAudioTrack? audio = null;
        while (at < timeline.Length)
        {
            reader.Cancellation.ThrowIfCancellationRequested();
            SwfCheck(++count <= 1_000_000 && at <= timeline.Length - 2, "标签数量或头部越界");
            int header = U16(timeline.Span[at..]);
            int tag = header >> 6;
            uint size = (uint)(header & 63);
            at += 2;
            if (size == 63)
            {
                SwfCheck(at <= timeline.Length - 4, "长标签头截断");
                size = U32(timeline.Span[at..]);
                at += 4;
            }
            SwfCheck(size <= timeline.Length - at, $"标签 {tag} 数据越界");
            var data = timeline.Slice(at, (int)size);
            at += (int)size;
            if (tag == 0)
            {
                SwfCheck(size == 0 && timeline.Span[at..].IndexOfAnyExcept((byte)0) < 0, "End 标签或其后字节无效");
                WriteSwfTrack(output, audio);
                return;
            }
            if (tag == 39)
            {
                SwfCheck(data.Length >= 6, "DefineSprite 头或子标签截断");
                ReadSwfTimeline(output, data[4..], scope + $"sprite_{U16(data.Span):D5}/", depth + 1, ref count, jpegTables);
            }
            else if (tag is 18 or 45)
            {
                SwfCheck(size >= 4 && ((data.Span[1] >> 4) != 2 || size >= 6), "SoundStreamHead 截断");
                WriteSwfTrack(output, audio);
                audio = new(scope + $"stream_{++streamIndex:D3}", data.Span[1]);
            }
            else if (tag == 19 && audio != null)
            {
                if ((audio.Format >> 4) == 2)
                {
                    SwfCheck(size >= 4, "MP3 流块头截断");
                    data = data[4..];
                }
                SwfCheck(data.Length <= LegacyCompression.MaxOutput - audio.Size, "音轨大小越界");
                audio.Size += data.Length;
                if (!data.IsEmpty) audio.Blocks.Add(data);
            }
            else if (tag == 8 && size > 0)
            {
                jpegTables = data;
                output.Add(scope + $"jpeg-tables-{count:D5}.bin", data, tag, "");
            }
            else if (tag is 12 or 59 or 72 or 82 && size > 0)
            {
                string ext = tag is 12 or 59 ? ".avm1" : ".abc";
                output.Add(scope + $"script-{count:D5}" + ext, data, tag, "");
            }
            else if (tag is 6 or 14 or 20 or 21 or 35 or 36 or 90)
            {
                SwfCheck(size > 2, $"资源标签 {tag} 缺少载荷");
                string name = scope + AssetOrdinal(reader.Stem, U16(data.Span), 5);
                try { ReadSwfMember(output, tag, name, data, jpegTables); }
                catch (Exception error) when (error is InvalidDataException or IOException or OverflowException or NotSupportedException)
                {
                    output.Add(name + $".tag-{tag}.bin", data, tag, "", error.Message);
                }
            }
        }
        throw new InvalidDataException("SWF 时间线缺少 End 标签。");
    }

    private static void ReadSwfMember(SwfOutput output, int tag, string name, ReadOnlyMemory<byte> data,
        ReadOnlyMemory<byte> jpegTables)
    {
        switch (tag)
        {
            case 6:
            case 21:
                ReadSwfJpeg(output, name, data[2..], tag == 6 ? jpegTables : default, tag);
                break;
            case 14:
                SwfCheck(data.Length >= 7, "DefineSound 头截断");
                byte flags = data.Span[2];
                int header = (flags >> 4) == 2 ? 9 : 7;
                SwfCheck(data.Length > header, "DefineSound 载荷截断");
                WriteSwfSound(output, name, data[header..], flags, U32(data.Span[3..]), tag);
                break;
            default:
                string suffix = tag is 35 or 90 ? ".jpeg-alpha" : ".swf-bitmap";
                output.Add(name + suffix, data, tag, "image");
                break;
        }
    }

    private static void ReadSwfJpeg(SwfOutput output, string name, ReadOnlyMemory<byte> image,
        ReadOnlyMemory<byte> tables, int tag)
    {
        output.CheckFits(image.Length);
        if (image.Span.StartsWith(ArchiveMedia.PngMagic))
        {
            using var png = new MemoryStream(image.ToArray(), false);
            var probe = ArchiveMedia.Png(png, 0, png.Length, output.Reader.Cancellation, checkCrc: true);
            SwfCheck(probe.Length == png.Length, "PNG 标签边界无效");
            output.Add(name + ".png", image, tag, "image");
            return;
        }
        if (image.Span.StartsWith("GIF89a"u8) || image.Span.StartsWith("GIF87a"u8))
        {
            SwfCheck(image.Length >= 14 && image.Span[^1] == 0x3b, "GIF 标签数据截断");
            ArchiveMedia.CheckImageDimensions((uint)U16(image.Span[6..]), (uint)U16(image.Span[8..]), "SWF GIF");
            output.Add(name + ".gif", image, tag, "image");
            return;
        }
        image = TrimSwfJpeg(image);
        if (!tables.IsEmpty)
        {
            tables = TrimSwfJpeg(tables);
            SwfCheck(JpegBoundaries(tables.Span) && JpegBoundaries(image.Span), "JPEG 表或帧范围无效");
            output.CheckFits((long)tables.Length + image.Length - 4);
            var full = new byte[tables.Length + image.Length - 4];
            tables[..^2].CopyTo(full);
            image[2..].CopyTo(full.AsMemory(tables.Length - 2));
            image = full;
        }
        var (width, height) = HgJpeg.Dimensions(image.Span);
        ArchiveMedia.CheckImageDimensions((uint)width, (uint)height, "SWF JPEG");
        output.Add(name + ".jpg", image, tag, "image");
    }

    private static void WriteSwfTrack(SwfOutput output, SwfAudioTrack? track)
    {
        if (track is not { Size: > 0 }) return;
        output.CheckFits(track.Size);
        var joined = new byte[track.Size];
        int cursor = 0;
        foreach (var block in track.Blocks)
        {
            output.Reader.Cancellation.ThrowIfCancellationRequested();
            block.CopyTo(joined.AsMemory(cursor));
            cursor += block.Length;
        }
        try { WriteSwfSound(output, track.Name, joined, track.Format, null, 19); }
        catch (InvalidDataException error) { output.Add(track.Name + ".sound.bin", joined, 19, "", error.Message); }
    }

    private static void WriteSwfSound(SwfOutput output, string name, ReadOnlyMemory<byte> data, byte flags,
        long? sampleCount, int tag)
    {
        int codec = flags >> 4;
        if (codec is 0 or 3)
        {
            int channels = (flags & 1) + 1;
            int width = (flags & 2) == 0 ? 8 : 16;
            int rate = ((flags >> 2) & 3) switch { 0 => 5512, 1 => 11025, 2 => 22050, _ => 44100 };
            int frame = channels * (width / 8);
            SwfCheck(data.Length > 0 && data.Length % frame == 0 &&
                (!sampleCount.HasValue || sampleCount.Value == data.Length / frame), "PCM 声音的采样数或帧长度不符");
            output.CheckFits(44L + data.Length);
            output.Add(name + ".wav", GameAudioPorts.MakeWave(data.Span, channels, rate, width), tag, "audio");
        }
        else if (codec == 2)
        {
            SwfCheck(MpegAudioFrames.Valid(data.Span, output.Reader.Cancellation), "MP3 帧未通过校验");
            output.Add(name + ".mp3", data, tag, "audio");
        }
        else
            output.Add(name + $".sound-{codec}.bin", data, tag, "unsupported-swf-audio");
    }

    private static ReadOnlyMemory<byte> TrimSwfJpeg(ReadOnlyMemory<byte> data)
    {
        ReadOnlySpan<byte> separator = [255, 217, 255, 216];
        if (data.Span.StartsWith(separator))
            data = data.Length >= 6 && data.Span[4] == 255 && data.Span[5] == 216 ? data[4..] : data[2..];
        var bytes = data.Span;
        for (int at = 2; at <= bytes.Length - 4 && bytes[at] == 255;)
        {
            if (bytes[at..].StartsWith(separator))
            {
                byte[] joined = new byte[bytes.Length - 4];
                bytes[..at].CopyTo(joined);
                bytes[(at + 4)..].CopyTo(joined.AsSpan(at));
                return joined;
            }
            if (bytes[at + 1] == 255) { at++; continue; }
            if (bytes[at + 1] is 0xc0 or 0xc1 or 0xc2 or 0xda or 0xd9) break;
            int span = BinaryPrimitives.ReadUInt16BigEndian(bytes[(at + 2)..]);
            if (span < 2 || span > bytes.Length - at - 2) break;
            at += 2 + span;
        }
        return data;
    }

    private static bool JpegBoundaries(ReadOnlySpan<byte> bytes) =>
        bytes.Length >= 4 && bytes[0] == 255 && bytes[1] == 216 && bytes[^2] == 255 && bytes[^1] == 217;

    private static void SwfCheck(bool valid, string issue)
    {
        if (!valid) throw new InvalidDataException("SWF " + issue + "。");
    }
}
