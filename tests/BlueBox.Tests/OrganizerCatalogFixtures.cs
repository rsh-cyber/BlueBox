using System.IO;
using System.IO.Compression;
using System.Text;
using BlueBox.Core;
using BlueBox.Desktop;
using Expected = OrganizerCrossEngineTests.Expected;

internal static class OrganizerCatalogFixtures
{
    private sealed record Entry(string Name, byte[] Data, string Category, bool PathEvidence = true,
        string? OutputExtension = null, (int Width, int Height)? PreviewSize = null);

    private static readonly byte[] Png = PgdPng.Encode(new() { Width = 1, Height = 1, Bgra = [16, 64, 192, 255] });
    private static readonly byte[] Wave = DemoData.Tone();
    private static readonly byte[] Script = "[scene sunrise]\nA train crosses the river.\n"u8.ToArray();
    private static readonly byte[] LossyWebp = Convert.FromBase64String(
        "UklGRjwAAABXRUJQVlA4IDAAAADQAQCdASoEAAQAAQAcJaACdLoB+AADsAD+7ylH/nYNiXa8c//voB70A96Af4IAAAA=");
    private static readonly byte[] LosslessWebp = Convert.FromBase64String(
        "UklGRm4AAABXRUJQVlA4TGEAAAAvA4AAEFegpI0kaOHAlXPwpJ+QV5aaSFIYpLwohCIHCZQ5lGoCAE2wkxBE4CSATPtn4TQQwcxHI5mTzJotREDB/t8bLJf2R4etI2SDa4yhPw2yAJNrEiPoDC6W2CP6H8F3AA==");

    internal static Expected[] Write(string input, string key)
    {
        Directory.CreateDirectory(input);
        Entry[] entries;
        switch (key)
        {
            case "PFS":
                entries = [
                    new("images/BG/courtyard.png", Png, "背景"),
                    new("images/chr/actor.png", Png, "立绘"),
                    new("images/bg_backup/ordinary.png", Png, "其他图像", PathEvidence: false),
                    new("audio/bgm/theme.wav", Wave, "音乐"),
                    new("scenario/opening.txt", Script, "剧情脚本")
                ];
                WritePfs(Path.Combine(input, "assets.pfs"), entries);
                break;
            case "NPA":
                entries = [
                    new("images/cg/illustration.png", Png, "CG"),
                    new("audio/se/click.wav", Wave, "音效"),
                    new("scenario/nitro.txt", Script, "剧情脚本")
                ];
                WriteNpa(Path.Combine(input, "assets.npa"), entries);
                break;
            case "ZIP":
                entries = [
                    new("images/bg/chapter-one/shared.webp", LossyWebp, "背景", OutputExtension: ".png", PreviewSize: (4, 4)),
                    new("images/bg/broken.webp", LossyWebp[..28], "待解码资源", PathEvidence: false),
                    new("images/bg/chapter-two/shared.webp", LosslessWebp, "背景", OutputExtension: ".png", PreviewSize: (4, 3)),
                    new("audio/BGM/score.wav", Wave, "音乐"),
                    new("scenario/intro.txt", Script, "剧情脚本")
                ];
                WriteZip(Path.Combine(input, "voice.zip"), entries);
                break;
            case "PACK/QLIE":
                entries = [
                    new("images/ui/panel.png", Png, "界面"),
                    new("audio/voice/line.wav", Wave, "语音"),
                    new("images/ui/cue.wav", Wave, "其他音频", PathEvidence: false),
                    new("scenario/pack.txt", Script, "剧情脚本")
                ];
                WriteQlie(Path.Combine(input, "assets.pack"), entries);
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(key), key, "未知的测试封包格式。");
        }

        return entries.Select(entry => new Expected(entry.Name, entry.Category, entry.PathEvidence, entry.OutputExtension)
        {
            SourceBytes = entry.Data,
            OutputBytes = entry.OutputExtension == null ? entry.Data : null,
            PreviewSize = entry.PreviewSize
        }).ToArray();
    }

    private static void WritePfs(string path, Entry[] entries)
    {
        const int headerSize = 7;
        const int fieldsPerEntry = 16;
        int indexSize = sizeof(int) + entries.Sum(entry => Encoding.ASCII.GetByteCount(entry.Name) + fieldsPerEntry);
        int offset = headerSize + indexSize;
        using var writer = new BinaryWriter(File.Create(path));
        writer.Write("pf6"u8);
        writer.Write(indexSize);
        writer.Write(entries.Length);
        foreach (var entry in entries)
        {
            var name = Encoding.ASCII.GetBytes(entry.Name);
            writer.Write(name.Length);
            writer.Write(name);
            writer.Write(0);
            writer.Write(offset);
            writer.Write(entry.Data.Length);
            offset += entry.Data.Length;
        }
        foreach (var entry in entries)
            writer.Write(entry.Data);
    }

    private static void WriteNpa(string path, Entry[] entries)
    {
        const int key1 = 3, key2 = 7;
        const int nameKey = key1 * key2;
        const int fieldsPerEntry = 21;
        int indexSize = entries.Sum(entry => Encoding.ASCII.GetByteCount(entry.Name) + fieldsPerEntry);
        int offset = 0;
        using var writer = new BinaryWriter(File.Create(path));
        writer.Write("NPA\x01\0\0\0"u8);
        writer.Write(key1);
        writer.Write(key2);
        writer.Write((ushort)0); // Compression and encryption flags.
        writer.Write(entries.Length);
        writer.Write(0); // Folder records.
        writer.Write(entries.Length);
        writer.Write(0L);
        writer.Write(indexSize);
        for (int item = 0; item < entries.Length; item++)
        {
            var entry = entries[item];
            var name = Encoding.ASCII.GetBytes(entry.Name.Replace('/', '\\'));
            for (int i = 0; i < name.Length; i++)
                name[i] = unchecked((byte)(name[i] + nameKey + item - 252 * i));
            writer.Write(name.Length);
            writer.Write(name);
            writer.Write((byte)2); // File record.
            writer.Write(0); // Parent folder index.
            writer.Write(offset);
            writer.Write(entry.Data.Length);
            writer.Write(entry.Data.Length);
            offset += entry.Data.Length;
        }
        foreach (var entry in entries)
            writer.Write(entry.Data);
    }

    private static void WriteZip(string path, Entry[] entries)
    {
        using var zip = ZipFile.Open(path, ZipArchiveMode.Create);
        foreach (var entry in entries)
        {
            using var stream = zip.CreateEntry(entry.Name).Open();
            stream.Write(entry.Data);
        }
    }

    private static void WriteQlie(string path, Entry[] entries)
    {
        const int leadIn = 16;
        const int nameKey = 0xc4 ^ 0x3e;
        using var writer = new BinaryWriter(File.Create(path));
        writer.Write(new byte[leadIn]); // Keep member signatures away from the archive header probe.
        foreach (var entry in entries)
            writer.Write(entry.Data);
        long indexOffset = writer.BaseStream.Position;
        long offset = leadIn;
        foreach (var entry in entries)
        {
            var name = Encoding.ASCII.GetBytes(entry.Name.Replace('/', '\\'));
            for (int i = 0; i < name.Length; i++)
            {
                int position = i + 1;
                name[i] ^= unchecked((byte)((position ^ nameKey) + position));
            }
            writer.Write((ushort)name.Length);
            writer.Write(name);
            writer.Write(offset);
            writer.Write(entry.Data.Length);
            writer.Write(entry.Data.Length);
            writer.Write(0); // Compression flag.
            writer.Write(0); // Storage method.
            offset += entry.Data.Length;
        }
        writer.Write("FilePackVer1.0\0\0"u8);
        writer.Write(entries.Length);
        writer.Write(indexOffset);
    }
}
