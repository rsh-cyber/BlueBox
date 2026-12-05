using System.IO;
using System.Text;
using BlueBox.Core;
using BlueBox.Desktop;

internal static class QlieScenarioFixture
{
    internal const string Archive = "data0.pack";
    internal const string Main = "scenario/chapter/open.s";
    internal const string Loose = "scenario/loose.s";
    internal const string Background = "Image/回廊.png";
    internal const string Composite = "Image/灯火.argb";
    internal const string Sequence = "Image/moving.b";
    internal const string Voice = "Voice/ck_0101.ogg";
    internal const string Sound = "Sound/扉.wav";
    internal const string Music = "Music/theme.wav";
    internal const string Spoken = "「声が聞こえる。\nここにいる。」";
    internal const string LooseLine = "「風を待つ。」";

    internal static Encoding Japanese => Encoding.GetEncoding(DataJson.Japanese.CodePage,
        EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback);

    internal static readonly byte[] Pixel = PgdPng.Encode(new() { Width = 1, Height = 1, Bgra = [24, 56, 88, 255] });
    internal static readonly byte[] Wave = DemoData.Tone();
    internal static readonly byte[] Vorbis = ValkyriaEvidenceTests.CopyVorbisTone();

    internal static void CreateGame(string folder)
    {
        Directory.CreateDirectory(folder);
        byte[] main = Japanese.GetBytes(string.Join("\r\n",
            """
            @@@Library\Avg\header.s
            @@Main
            @コメント
            ^iload,BG1,回廊.png
            ^iload,BG2,"灯火.argb"
            ^iload,BG1,moving.b
            ^sload,SE1,扉,0
            ^mload,BGM1,"Music\theme.wav"
            【千景】
            ％ck_0101％
            「声が聞こえる。[n]ここにいる。」
            森が静かだ。
            """.Split('\n').Select(line => line.TrimEnd('\r'))) + "\r\n");
        Pack(folder, Archive, (Main, main), (Background, Dpng()), (Composite, Argb()), (Sequence, Abmp()),
            (Voice, Vorbis), (Sound, Wave), (Music, Wave), ("Images/BG/unused.png", Pixel),
            ("Audio/Voice/ck_0101.ogg", Vorbis));
        Write(folder, Loose, Encoded("@@@Avg2\\header.s\r@@Loose\r〖皐月〗" + LooseLine +
            "\r^iload,BG1,散装.png\r", new UnicodeEncoding(false, true, true)));
        Write(folder, "Image/散装.png", Pixel);
    }

    internal static byte[] Encoded(string text, Encoding encoding) => [.. encoding.GetPreamble(), .. encoding.GetBytes(text)];

    internal static void Write(string folder, string relative, byte[] data)
    {
        string path = Path.Combine(folder, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, data);
    }

    internal static void Pack(string folder, string name, params (string Path, byte[] Data)[] entries)
    {
        using var writer = new BinaryWriter(File.Create(Path.Combine(folder, name)));
        const int leadIn = 16;
        const int nameKey = 0xc4 ^ 0x3e;
        writer.Write(new byte[leadIn]);
        foreach (var entry in entries) writer.Write(entry.Data);
        long index = writer.BaseStream.Position;
        long offset = leadIn;
        foreach (var (path, data) in entries)
        {
            byte[] encoded = Japanese.GetBytes(path.Replace('/', '\\'));
            for (int i = 0; i < encoded.Length; i++)
                encoded[i] ^= unchecked((byte)(((i + 1) ^ nameKey) + i + 1));
            writer.Write((ushort)encoded.Length);
            writer.Write(encoded);
            writer.Write(offset);
            writer.Write(data.Length);
            writer.Write(data.Length);
            writer.Write(0); // Compression flag.
            writer.Write(0); // Encryption flag.
            offset += data.Length;
        }
        writer.Write("FilePackVer1.0\0\0"u8);
        writer.Write(entries.Length);
        writer.Write(index);
    }

    internal static byte[] Dpng()
    {
        using var data = new MemoryStream();
        using var writer = new BinaryWriter(data);
        writer.Write("DPNG"u8);
        writer.Write(0);
        writer.Write(2);
        writer.Write(2);
        writer.Write(1);
        for (int x = 0; x < 2; x++)
        {
            writer.Write(x);
            writer.Write(0);
            writer.Write(1);
            writer.Write(1);
            writer.Write(Pixel.Length);
            writer.Write(0L);
            writer.Write(Pixel);
        }
        return data.ToArray();
    }

    internal static byte[] Argb()
    {
        // Independently encoded 1 × 1 grayscale JPEG (128) and Gray8 PNG (190).
        byte[] jpeg = Convert.FromBase64String(
            "/9j/4AAQSkZJRgABAQAAAQABAAD/2wBDAAgGBgcGBQgHBwcJCQgKDBQNDAsLDBkSEw8UHRofHh0aHBwgJC4nICIsIxwcKDcpLDAxNDQ0Hyc5PTgyPC4zNDL/wAALCAABAAEBAREA/8QAFAABAAAAAAAAAAAAAAAAAAAAAP/EABQQAQAAAAAAAAAAAAAAAAAAAAD/2gAIAQEAAD8AP//Z");
        byte[] mask = Convert.FromHexString(
            "89504E470D0A1A0A0000000D49484452000000010000000108000000003A7E9B550000000A49444154789C63D8070000C000BFF8C249AB0000000049454E44AE426082");
        using var data = new MemoryStream();
        using var writer = new BinaryWriter(data);
        writer.Write("ARGBSaveData1\0\0\0"u8);
        writer.Write((byte)3);
        writer.Write(jpeg.Length);
        writer.Write(mask.Length);
        writer.Write(jpeg);
        writer.Write(mask);
        return data.ToArray();
    }

    internal static byte[] Abmp()
    {
        using var data = new MemoryStream();
        using var writer = new BinaryWriter(data);
        Marker("abmp12"u8);
        Entry("abimage10"u8, "abimgdat10"u8, "frame.png"u8, Pixel);
        Entry("absound10"u8, "absnddat10"u8, "cue.wav"u8, Wave);
        return data.ToArray();

        void Marker(ReadOnlySpan<byte> tag)
        {
            writer.Write(tag);
            writer.Write(new byte[16 - tag.Length]);
        }

        void Entry(ReadOnlySpan<byte> group, ReadOnlySpan<byte> tag, ReadOnlySpan<byte> name, byte[] body)
        {
            Marker(group);
            writer.Write((byte)1);
            Marker(tag);
            writer.Write((ushort)name.Length);
            writer.Write(name);
            writer.Write((byte)0);
            writer.Write(body.Length);
            writer.Write(body);
        }
    }
}
