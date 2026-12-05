using System.Buffers.Binary;
using System.Globalization;
using System.Reflection.PortableExecutable;
using System.Text;
using System.Text.Json;

namespace BlueBox.Core;

internal static partial class LegacyArchives
{
    private static void ReadSasGar(DirectoryReader reader)
    {
        Check(reader.Dword(4) == 1);
        long index = reader.Dword(8);
        int baseBlock = Signed(reader.Dword(20));
        Check(index >= 32);
        int count = Count((long)reader.Dword(index) - 1);
        const int rowLength = 20;
        byte[] rows = reader.Read(index + 32, count * rowLength);
        long indexEnd = index + 32 + rows.Length;
        var names = SasEntryNames(reader, "file-gar");
        for (int i = 0; i < count; i++)
        {
            var row = rows.AsSpan(i * rowLength, rowLength);
            int block = Signed(U32(row));
            if (block == baseBlock) break;
            long position = U32(row[4..]), length = U32(row[12..]);
            Check(position >= 32 && (position >= indexEnd || position + length <= index));
            long slot = (long)block - baseBlock - 1;
            string? name = slot is >= 0 and <= int.MaxValue ? names.GetValueOrDefault((int)slot) : null;
            name ??= reader.Stem + "#" + i.ToString("D5", CultureInfo.InvariantCulture);
            reader.Add(name, position, length, role: block > baseBlock ? "video" : "");
        }
    }

    private static string GarMemberName(DirectoryReader reader, Entry member)
    {
        if (Path.GetExtension(member.Name).Length > 0) return member.Name;
        if (member.Role == "video" && member.Length >= 12)
        {
            var header = reader.Read(member.Offset, 12);
            string? extension = header.AsSpan().StartsWith(new byte[] { 0, 0, 1, 0xba }) ? ".mpg" :
                At(header, "RIFF"u8) && At(header.AsSpan(8), "AVI "u8) ? ".avi" :
                At(header.AsSpan(4), "ftyp"u8) ? ".mp4" :
                At(header, "OggS"u8) ? ".ogv" : null;
            if (extension != null) return member.Name + extension;
        }
        return reader.Auto(member.Name, member.Offset, member.Length);
    }

    private static readonly Lazy<Dictionary<string, uint[]>> MinoriMipLayouts = new(() =>
    {
        using var resource = typeof(LegacyArchives).Assembly.GetManifestResourceStream("BlueBox.MinoriBsfMips")
            ?? throw new InvalidDataException("已知 MIP 目录表缺失。");
        return JsonSerializer.Deserialize<Dictionary<string, uint[]>>(resource, DataJson.Options)
            ?? throw new InvalidDataException("已知 MIP 目录表不可用。");
    });

    private static string? FindMipProgram(string path, string? root)
    {
        string folder = Path.GetDirectoryName(path)!;
        string sibling = Path.Combine(folder, "BSF.exe");
        foreach (string candidate in root == null ? new[] { sibling } : new[] { sibling, Path.Combine(root, "BSF.exe") })
        {
            if (!File.Exists(candidate)) continue;
            ProjectOrganizer.CheckPath(root ?? folder, candidate);
            return candidate;
        }
        return null;
    }

    private static void ReadMinoriMip(DirectoryReader reader)
    {
        string archiveName = reader.FileName.ToLowerInvariant();
        Check(archiveName is "res.mip" or "sc.mip");
        bool image = archiveName == "res.mip";
        uint[] sizes = MinoriMipLayouts.Value[archiveName];
        if (sizes.Sum(size => (long)size) != reader.Length || !ValidMipMembers(reader, sizes, image))
        {
            string? program = FindMipProgram(reader.PathName, reader.Root);
            if (program == null) throw new InvalidDataException("MIP 封包长度不符合已知目录，且缺少同作 BSF.exe。");
            sizes = ReadMipProgramSizes(program, image, reader.Cancellation);
            Check(ValidMipMembers(reader, sizes, image));
        }

        long start = 0;
        for (int i = 0; i < sizes.Length; i++)
        {
            string name = i.ToString("D4", CultureInfo.InvariantCulture) + (image ? ".png" : "");
            reader.Add(name, start, sizes[i], image ? Storage.MipPicture : Storage.Xor, key: 255,
                role: image ? "" : "script");
            start += sizes[i];
        }
    }

    private static bool ValidMipMembers(DirectoryReader reader, uint[] sizes, bool image)
    {
        long offset = 0;
        foreach (uint size in sizes)
        {
            reader.Cancellation.ThrowIfCancellationRequested();
            if (size == 0 || size > reader.Length - offset) return false;
            if (image)
            {
                if (size < 8) return false;
                byte[] intro = reader.Read(offset, 8);
                for (int i = 0; i < intro.Length; i++) intro[i] ^= 255;
                if (!intro.AsSpan().SequenceEqual("\0\0\0\rIHDR"u8)) return false;
            }
            offset += size;
        }
        return offset == reader.Length;
    }

    private static uint[] ReadMipProgramSizes(string program, bool image, CancellationToken token)
    {
        try
        {
            using var file = File.OpenRead(program);
            using var pe = new PEReader(file, PEStreamOptions.LeaveOpen);
            var header = pe.PEHeaders.PEHeader;
            uint address = image ? 0x42e100u : 0x42f1d0u;
            Check(header is { Magic: PEMagic.PE32 } && header.ImageBase <= address);
            long relative = address - (long)header!.ImageBase;
            foreach (var section in pe.PEHeaders.SectionHeaders)
            {
                long within = relative - section.VirtualAddress;
                if (within < 0 || within >= section.SizeOfRawData) continue;
                long end = (long)section.PointerToRawData + section.SizeOfRawData;
                Check(section.PointerToRawData >= 0 && end <= file.Length);
                file.Position = section.PointerToRawData + within;
                Span<byte> row = stackalloc byte[8];
                var sizes = new List<uint>();
                while (file.Position <= end - row.Length)
                {
                    token.ThrowIfCancellationRequested();
                    file.ReadExactly(row);
                    uint size = U32(row[4..]);
                    if (size == 0)
                    {
                        _ = Count(sizes.Count);
                        return sizes.ToArray();
                    }
                    Check(sizes.Count < 200000);
                    sizes.Add(size);
                }
                break;
            }
            throw new InvalidDataException("BSF.exe 缺少完整的 MIP 成员长度表。");
        }
        catch (BadImageFormatException exception)
        {
            throw new InvalidDataException("BSF.exe 的 PE 头无效。", exception);
        }
    }

    private static byte[] RestoreMipPicture(byte[] bytes, CancellationToken token)
    {
        byte[] result = new byte[checked(8 + bytes.Length)];
        new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }.CopyTo(result, 0);
        for (int i = 0; i < bytes.Length; i++)
        {
            if ((i & 65535) == 0) token.ThrowIfCancellationRequested();
            result[8 + i] = (byte)(bytes[i] ^ 255);
        }
        return result;
    }

    private static void ReadSasSep5(DirectoryReader reader)
    {
        var sections = SasSections(reader, patched: true);
        var references = sections.Where(section => section.Name == "OLDF").ToArray();
        Check(references.Length == 1 && references[0].Length > 24);
        var marker = references[0];
        string fileName = CString(reader.Read(marker.Offset + 24, marker.Length - 24, 4096), encoding: Encoding.ASCII);
        string sourcePath = SafeFiles.Child(Path.GetDirectoryName(reader.PathName)!, fileName);
        ProjectOrganizer.CheckPath(reader.Root, sourcePath);
        if (!File.Exists(sourcePath)) throw new InvalidDataException("与 SEP5 配套的原始 SEC5 文件不存在。");
        using var source = File.OpenRead(sourcePath);
        var basis = SasSections(new DirectoryReader(source, reader.Cancellation, reader.Root));
        foreach (var edit in sections)
        {
            if (edit.Name == "OLDF") continue;
            var reference = basis.FirstOrDefault(section => section.Name == edit.Name);
            if (reference == null) throw new InvalidDataException("原始 SEC5 缺少补丁所指向的分段。");
            Check(edit.Length >= 1);
            int type = reader.Byte(edit.Offset);
            bool code = edit.Name == "CODE";
            long offset = edit.Offset + 1;
            int size = edit.Length - 1;
            string role = edit.Name is "CODE" or "RESR" or "RES2" ? "script" : "";
            var dependency = new SourceRegion(sourcePath, reference.Offset, reference.Length);
            switch (type)
            {
                case 0:
                    Check(size == 0);
                    reader.Add(edit.Name, offset, reference.Length, code ? Storage.SasSepPatch : Storage.Plain,
                        regions: [dependency], role: role);
                    break;
                case 1:
                    reader.Add(edit.Name, offset, size, code ? Storage.SasCode : Storage.Plain, role: role);
                    break;
                case 2:
                    Check(size >= 29);
                    byte[] header = reader.Read(offset, 29);
                    if (code) RestoreSasCode(header, reader.Cancellation);
                    int expanded = checked((int)U32(header.AsSpan(25)));
                    Check(expanded <= LegacyCompression.MaxOutput);
                    reader.Add(edit.Name, offset, size, Storage.SasSepPatch, expanded, bits: type,
                        regions: [dependency], role: role);
                    break;
                default:
                    throw new InvalidDataException("SEP5 分段补丁类型无效。");
            }
        }
    }

    private static byte[] RestoreSasSepPatch(DirectoryReader reader, Entry entry, CancellationToken token)
    {
        var region = entry.Regions![0];
        Check(region.Length <= LegacyCompression.MaxOutput);
        byte[] original = new byte[(int)region.Length];
        using (var source = File.OpenRead(region.Path))
        {
            source.Position = region.Offset;
            source.ReadExactly(original);
        }
        bool code = entry.Name == "CODE";
        if (code) RestoreSasCode(original, token);
        if (entry.Bits == 0) return original;

        byte[] patch = reader.Read(entry.Offset, checked((int)entry.Length), LegacyCompression.MaxOutput);
        if (code) RestoreSasCode(patch, token);
        int flags = patch[0];
        Check(flags <= 7);
        var buffers = new byte[3][];
        int position = 29, budget = LegacyCompression.MaxOutput;
        for (int i = 0; i < buffers.Length; i++)
        {
            int stored = checked((int)U32(patch.AsSpan(1 + i * 4)));
            int expanded = checked((int)U32(patch.AsSpan(13 + i * 4)));
            bool compressed = (flags & (1 << i)) != 0;
            Check(stored <= patch.Length - position && (compressed ? expanded : stored) <= budget);
            var data = patch.AsSpan(position, stored);
            buffers[i] = compressed ? new byte[expanded] : data.ToArray();
            if (compressed) ExpandSasIar(data, buffers[i], token);
            budget -= buffers[i].Length;
            position += stored;
        }

        byte[] output = new byte[entry.Expanded];
        byte[] control = buffers[0], changes = buffers[1], extra = buffers[2];
        Check(control.Length % 12 == 0);
        long sourceAt = 0;
        int target = 0, changeAt = 0, extraAt = 0;
        for (int command = 0; command < control.Length; command += 12)
        {
            token.ThrowIfCancellationRequested();
            var row = control.AsSpan(command, 12);
            int replace = Signed(U32(row)), append = Signed(U32(row[4..])), skip = Signed(U32(row[8..]));
            Check(replace >= 0 && append >= 0 && sourceAt >= 0 && sourceAt <= original.Length - replace &&
                replace <= changes.Length - changeAt && append <= extra.Length - extraAt &&
                replace <= output.Length - target && append <= output.Length - target - replace);
            for (int i = 0; i < replace; i++)
            {
                if ((i & 65535) == 0) token.ThrowIfCancellationRequested();
                output[target + i] = (byte)(original[(int)sourceAt + i] + changes[changeAt + i]);
            }
            target += replace;
            extra.AsSpan(extraAt, append).CopyTo(output.AsSpan(target));
            target += append;
            sourceAt += (long)replace + skip;
            changeAt += replace;
            extraAt += append;
        }
        Check(target == output.Length);
        return output;
    }
}
