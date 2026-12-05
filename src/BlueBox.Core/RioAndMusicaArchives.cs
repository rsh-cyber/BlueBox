using System.Text;

namespace BlueBox.Core;

internal static partial class LegacyArchives
{
    internal const string MusicaPakArchive = "PAK/MUSICA";

    private static bool LooksLikeMusicaPak(ReadOnlySpan<byte> header, long length)
    {
        if (header.Length < 10) return false;
        uint count = MusicaPakWord(header), first = MusicaPakWord(header[4..]);
        return count is > 0 and <= 200000 && 4 + 14L * count <= length &&
            first >= 10 && first <= length - 8 && header[8] != 0;
    }

    private static uint MusicaPakWord(ReadOnlySpan<byte> bytes)
    {
        uint value = 0;
        for (int i = 0; i < 4; i++) value |= (uint)unchecked((byte)-bytes[i]) << (8 * i);
        return value;
    }

    private static void ReadMusicaPak(DirectoryReader reader)
    {
        var header = reader.Read(0, 10);
        Check(LooksLikeMusicaPak(header, reader.Length));
        int count = Count(MusicaPakWord(header));
        var rows = new (string Name, uint Offset, uint Size)[count];
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        long at = 4;
        for (int i = 0; i < count; i++)
        {
            reader.Cancellation.ThrowIfCancellationRequested();
            uint size = MusicaPakWord(reader.Read(at, 4));
            at += 4;
            Check(size >= 10 && size <= reader.Length - at);
            var record = reader.Read(at, (int)Math.Min(size, 1033));
            for (int j = 0; j < record.Length; j++) record[j] = unchecked((byte)-record[j]);
            int terminator = record.AsSpan().IndexOf((byte)0);
            Check(terminator is > 0 and <= 1024 && terminator <= record.Length - 9);
            string name = CatalogArchives.SafeName(CString(record.AsSpan(0, terminator + 1), true));
            Check(names.Add(name));
            rows[i] = (name, U32(record.AsSpan(terminator + 5)), U32(record.AsSpan(terminator + 1)));
            at += size;
        }

        string role = reader.Stem switch
        {
            "bg" => "背景",
            "st" => "立绘",
            "bgm" => "音乐",
            "se" => "音效",
            "voice" => "语音",
            _ => "",
        };
        foreach (var row in rows)
        {
            Check(row.Offset <= reader.Length - at && row.Size <= reader.Length - at - row.Offset);
            reader.Add(row.Name, at + row.Offset, row.Size, Storage.NegateBytes, role: role);
        }
    }

    private static void ReadRugpStandaloneRio(DirectoryReader directory)
    {
        var rows = new RugpPlainDirectory(directory.SourceStream, directory.Cancellation).Read();
        long boundary = directory.SourceStream.Position;
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var row in rows)
        {
            string name = CatalogArchives.SafeName(row.Name);
            Check(row.Offset >= boundary && row.Offset <= directory.Length && row.Size <= directory.Length - row.Offset &&
                names.Add(name));
            directory.Add(name, row.Offset, row.Size, role: row.Role);
        }
        Check(directory.Rows.Count > 0);
    }

    private sealed record RugpRioMember(string Name, string Role, uint Offset, uint Size);

    // A standalone unencrypted RIO exposes its resource nodes before the title object fields.
    // The companion ICI path uses a different archive manager and encrypted object index.
    private sealed class RugpPlainDirectory(Stream source, CancellationToken token)
    {
        private readonly BinaryReader input = new(source, Encoding.ASCII, leaveOpen: true);
        private readonly List<string?> slots = [null, null];
        private readonly List<RugpRioMember> rows = [];
        private int nodes;

        internal List<RugpRioMember> Read()
        {
            using (input)
            {
                source.Position = 0;
                Check(input.ReadUInt32() == 0x596e32cd);
                int version = input.ReadUInt16();
                if (version is >= 0x10 and <= 0x3fff)
                {
                    if (version >= 0x11) input.ReadUInt16();
                }
                else source.Position -= 2;

                Check(ReadClass() == "CrelicUnitedGameProject");
                slots.Add(null);
                ReadClassList("", 0);
                return rows;
            }
        }

        private void ReadClassList(string parent, int depth)
        {
            Check(depth < 40);
            int count = input.ReadUInt16();
            if (count == 0xffff) count = input.ReadInt32();
            Check(count >= 0 && count <= 200000 - nodes);
            for (int i = 0; i < count; i++)
            {
                token.ThrowIfCancellationRequested();
                Check(++nodes <= 200000);
                string name = ReadName();
                slots.Add(null);
                int flags = input.ReadUInt16();
                string? type = ReadNodeType(flags);
                string path = type != null && name.Length != 0
                    ? (parent.Length == 0 ? name : parent + "/" + name) : "";
                uint offset = 0, size = 0;
                if ((flags & 8) != 0)
                {
                    offset = input.ReadUInt32();
                    size = input.ReadUInt32();
                }
                string? role = type switch
                {
                    "CRip007" or "CRip" or "CS5i" or "CIcon" => "其他图像",
                    "CRsa" or "CVmFunc" => "脚本与配置",
                    "CWaveAudio" or "CrelicHicompAudio" => "其他音频",
                    _ => null,
                };
                if (role != null)
                {
                    Check(path.Length != 0 && (flags & 8) != 0);
                    rows.Add(new(path, role, offset, size));
                }
                ReadClassList(path, depth + 1);
            }
        }

        private string? ReadNodeType(int flags)
        {
            if ((flags & 7) == 0)
            {
                if ((flags & 0x8000) != 0) input.ReadByte();
                else input.ReadUInt16();
                return ReadClass();
            }
            Check((flags & 7) == 1);
            input.ReadInt32();
            int marker = input.ReadUInt16();
            if (marker == 0x1e57) return ReadClass();
            Check(marker is 0x2d6b or 0x2f1a);
            input.ReadUInt16();
            int length = input.ReadUInt16();
            Check(length < 64);
            string raw = Japanese.GetString(ReadBytes(length));
            return raw switch
            {
                "バイト" => "byte",
                "短正整数" => "short",
                "短整数" => "ushort",
                "正整数" => "int",
                "整数" => "uint",
                "色" => "Color",
                _ => throw new InvalidDataException("未识别的 RIO 基本类型。"),
            };
        }

        private string? ReadClass()
        {
            int tag = input.ReadUInt16();
            uint index = tag == 0x7fff ? input.ReadUInt32() :
                ((uint)(tag & 0x8000) << 16) | (uint)(tag & 0x7fff);
            if ((index & 0x80000000) == 0) return null;
            if (tag == 0xffff)
            {
                input.ReadUInt16();
                int length = input.ReadUInt16();
                Check(length is > 0 and < 64);
                string name = Encoding.ASCII.GetString(ReadBytes(length));
                slots.Add(name);
                return name;
            }
            index &= 0x7fffffffu;
            Check(index > 0 && index < slots.Count && slots[(int)index] != null);
            return slots[(int)index];
        }

        private string ReadName()
        {
            int length = input.ReadByte();
            if (length == 0xff)
            {
                length = input.ReadUInt16();
                Check(length != 0xfffe);
                if (length == 0xffff) length = input.ReadInt32();
            }
            Check(length is >= 0 and <= 1024);
            return Japanese.GetString(ReadBytes(length));
        }

        private byte[] ReadBytes(int count)
        {
            byte[] value = input.ReadBytes(count);
            Check(value.Length == count);
            return value;
        }
    }
}
