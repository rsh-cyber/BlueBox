using System.Buffers.Binary;
using System.Text;

namespace BlueBox.Core;

internal static class Xp3VirtualBoxPackage
{
    // The external, files-only package uses the legacy inline file tree.
    // Each record declares its metadata length, followed by any file payload.
    private const int DescriptorOffset = 56;
    private const int DescriptorLength = 64;
    private const int TreeOffset = DescriptorOffset + DescriptorLength;
    private const int MaxNodes = 4096;
    private const int MaxDepth = 24;
    private const byte Root = 0, File = 2, Folder = 3;
    private static readonly Encoding NameEncoding = new UnicodeEncoding(false, false, true);

    internal sealed record Member(string Name, long Origin, long Length);
    private readonly record struct Node(string Name, byte Kind, uint Children, long Plain, long Stored);

    internal static bool MatchesHeader(ReadOnlySpan<byte> header, long length) =>
        header.Length >= 96 && length >= TreeOffset + 19 &&
        I64(header, 48) == length - DescriptorOffset && U32(header, 60) == DescriptorLength &&
        U32(header, 72) == 1 && U32(header, 76) == 1 &&
        I64(header, 80) == TreeOffset && I64(header, 88) == length - TreeOffset;

    internal static Member? Read(FileStream input, string path, CancellationToken token)
    {
        long length = input.Length;
        if (length < TreeOffset) return null;
        input.Position = 0;
        Span<byte> header = stackalloc byte[TreeOffset];
        input.ReadExactly(header);
        if (!MatchesHeader(header, length)) return null;
        Check(I64(header, 104) == length && I64(header, 96) == 0 && I64(header, 112) == 0,
            "外置包的文件区域边界异常或包含未支持的区域");

        var tree = ReadNode(input, length);
        Check(tree.Kind == Root && tree.Children > 0, "外置包主目录无效");
        string directory = Path.GetDirectoryName(Path.GetFullPath(path))!;
        int nodes = 0;
        Member? member = null;

        void Walk(uint children, int depth, bool defaultRoot)
        {
            Check(depth <= MaxDepth && children <= MaxNodes - nodes, "外置包目录超过读取范围");
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < children; i++)
            {
                token.ThrowIfCancellationRequested();
                Check(++nodes <= MaxNodes, "外置包目录条目过多");
                var node = ReadNode(input, length);
                Check(node.Kind != Root && (depth != 0 || node.Kind == Folder) &&
                    node.Name.Length != 0 && node.Name.IndexOfAny(['/', '\\']) < 0, "外置包路径或目录层级无效");
                SafeFiles.Child(directory, node.Name);
                Check(names.Add(node.Name), "外置包虚拟路径冲突");
                if (node.Kind == Folder)
                {
                    Walk(node.Children, depth + 1, depth == 0 &&
                        node.Name.Equals("%DEFAULT FOLDER%", StringComparison.OrdinalIgnoreCase));
                    continue;
                }

                Check(node.Plain >= 0 && node.Stored >= 0 && node.Stored <= length - input.Position,
                    "外置包成员长度超出文件范围");
                if (defaultRoot && Path.GetExtension(node.Name).Equals(".xp3", StringComparison.OrdinalIgnoreCase))
                {
                    Check(member == null, "外置包存在多个根目录 XP3 成员");
                    Check(node.Stored == node.Plain && node.Stored >= 19,
                        "外置包 XP3 成员的长度异常或使用了外层压缩");
                    member = new(node.Name, input.Position, node.Stored);
                }
                input.Position += node.Stored;
            }
        }

        Walk(tree.Children, 0, false);
        Check(input.Position == length, "外置包成员总长度与文件边界不符");
        return member ?? throw new InvalidDataException("Enigma Virtual Box 外置包缺少根目录 XP3 成员");
    }

    private static Node ReadNode(FileStream input, long end)
    {
        Check(input.Position <= end - 4, "外置包目录记录截断");
        Span<byte> length = stackalloc byte[4];
        input.ReadExactly(length);
        uint size = U32(length, 0);
        Check(size is >= 15 and <= 1024 && size <= end - input.Position, "外置包目录记录长度无效");
        var body = new byte[(int)size];
        input.ReadExactly(body);
        int nameEnd = 12;
        while (nameEnd + 2 < body.Length && (body[nameEnd] != 0 || body[nameEnd + 1] != 0))
            nameEnd += 2;
        Check(nameEnd + 2 < body.Length, "外置包文件名截断");
        string name = NameEncoding.GetString(body, 12, nameEnd - 12);
        Check(name.Length <= 255, "外置包文件名过长");
        uint children = U32(body, 8);
        byte kind = body[nameEnd + 2];
        var fields = body.AsSpan(nameEnd + 3);
        return kind switch
        {
            Root when name.Length == 0 && fields.Length == 0 => new(name, kind, children, 0, 0),
            Folder when fields.Length == 29 => new(name, kind, children, 0, 0),
            File when fields.Length == 49 && children == 0 => new(name, kind, 0, I64(fields, 2), I64(fields, 41)),
            _ => throw new InvalidDataException("Enigma Virtual Box 外置包目录记录类型或长度异常")
        };
    }

    private static long I64(ReadOnlySpan<byte> bytes, int offset) => BinaryPrimitives.ReadInt64LittleEndian(bytes[offset..]);
    private static uint U32(ReadOnlySpan<byte> bytes, int offset) => BinaryPrimitives.ReadUInt32LittleEndian(bytes[offset..]);
    private static void Check(bool condition, string reason)
    {
        if (!condition) throw new InvalidDataException("Enigma Virtual Box " + reason);
    }
}
