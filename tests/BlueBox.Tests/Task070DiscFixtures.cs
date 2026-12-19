using System.Buffers.Binary;
using System.IO;
using System.Text;

namespace BlueBox.Tests;

internal static class Task070DiscFixtures
{
    private const int Block = 2048;
    private const int AudioSector = 2352;
    private const int RootSector = 20;

    internal static byte[] Iso(params (string Path, byte[] Data)[] files)
    {
        var directories = files.Select(file => Parent(file.Path)).Append("")
            .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
        var directorySectors = directories.Select((name, index) => (name, sector: RootSector + index))
            .ToDictionary(item => item.name, item => item.sector, StringComparer.Ordinal);
        int nextSector = RootSector + directories.Length;
        var fileSectors = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var (name, data) in files)
        {
            fileSectors.Add(name, nextSector);
            nextSector += (data.Length + Block - 1) / Block;
        }
        int volumeSectors = Math.Max(32, nextSector);
        byte[] image = new byte[volumeSectors * Block];
        var primary = image.AsSpan(16 * Block, Block);
        primary[0] = 1;
        "CD001\x01"u8.CopyTo(primary[1..]);
        Both32(primary[80..], volumeSectors);
        Both16(primary[120..], 1);
        Both16(primary[124..], 1);
        Both16(primary[128..], Block);
        Record(primary[156..], RootSector, Block, true, [0]);
        primary[881] = 1;
        image[17 * Block] = 255;
        "CD001\x01"u8.CopyTo(image.AsSpan(17 * Block + 1));

        foreach ((string directory, int sector) in directorySectors)
        {
            int parentSector = directorySectors[Parent(directory)];
            var table = image.AsSpan(sector * Block, Block);
            int offset = Record(table, sector, Block, true, [0]);
            offset += Record(table[offset..], parentSector, Block, true, [1]);
            foreach ((string child, int childSector) in directorySectors)
                if (child.Length > 0 && Parent(child) == directory)
                    offset += Record(table[offset..], childSector, Block, true,
                        Encoding.ASCII.GetBytes(Path.GetFileName(child)));
            foreach (var (name, data) in files)
                if (Parent(name) == directory)
                    offset += Record(table[offset..], fileSectors[name], data.Length, false,
                        Encoding.ASCII.GetBytes(Path.GetFileName(name) + ";1"));
        }
        foreach (var (name, data) in files)
            data.CopyTo(image.AsSpan(fileSectors[name] * Block));
        return image;
    }

    internal static string MixedCue(string directory, string name, byte[] iso, params byte[][] audio)
    {
        string bin = name + ".bin";
        using (var image = File.Create(Path.Combine(directory, bin)))
        {
            Span<byte> frame = stackalloc byte[AudioSector];
            frame.Clear();
            frame[1..11].Fill(0xff);
            frame[15] = 1;
            for (int offset = 0; offset < iso.Length; offset += Block)
            {
                iso.AsSpan(offset, Block).CopyTo(frame[16..]);
                image.Write(frame);
            }
            foreach (byte[] pcm in audio) image.Write(pcm);
        }
        string cue = Path.Combine(directory, name + ".cue");
        var tracks = new List<string> { $"FILE \"{bin}\" BINARY", "  TRACK 01 MODE1/2352", "    INDEX 01 00:00:00" };
        int sector = iso.Length / Block;
        for (int index = 0; index < audio.Length; index++)
        {
            tracks.Add($"  TRACK {index + 2:D2} AUDIO");
            tracks.Add($"    INDEX 01 {sector / 4500:D2}:{sector / 75 % 60:D2}:{sector % 75:D2}");
            sector += audio[index].Length / AudioSector;
        }
        File.WriteAllLines(cue, tracks);
        return cue;
    }

    internal static byte[] Pcm(int sectors, byte low, byte high)
    {
        byte[] samples = new byte[sectors * AudioSector];
        for (int i = 0; i < samples.Length; i += 2)
        {
            samples[i] = low;
            samples[i + 1] = high;
        }
        return samples;
    }

    private static string Parent(string path) => Path.GetDirectoryName(path)?.Replace('\\', '/') ?? "";

    private static int Record(Span<byte> destination, int extent, int length, bool directory, ReadOnlySpan<byte> name)
    {
        int size = 33 + name.Length + (name.Length % 2 == 0 ? 1 : 0);
        destination[0] = checked((byte)size);
        Both32(destination[2..], extent);
        Both32(destination[10..], length);
        destination[25] = directory ? (byte)2 : (byte)0;
        Both16(destination[28..], 1);
        destination[32] = checked((byte)name.Length);
        name.CopyTo(destination[33..]);
        return size;
    }

    private static void Both16(Span<byte> destination, ushort value)
    {
        BinaryPrimitives.WriteUInt16LittleEndian(destination, value);
        BinaryPrimitives.WriteUInt16BigEndian(destination[2..], value);
    }

    private static void Both32(Span<byte> destination, int value)
    {
        BinaryPrimitives.WriteInt32LittleEndian(destination, value);
        BinaryPrimitives.WriteInt32BigEndian(destination[4..], value);
    }
}
