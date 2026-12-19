namespace BlueBox.Core;

internal static class AgentPaths
{
    private static readonly StringComparison Comparison = OperatingSystem.IsWindows()
        ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    internal static string Input(string path, bool? directory = null)
    {
        string full = Validate(path);
        if (directory != false && Directory.Exists(full)) return Path.TrimEndingDirectorySeparator(full);
        if (directory != true && File.Exists(full)) return full;
        throw new ArgumentException("输入路径不存在或类型错误：" + path);
    }

    internal static (string Path, string Root) GameInput(string path)
    {
        string full = Validate(path);
        if (Directory.Exists(full))
        {
            string root = Path.TrimEndingDirectorySeparator(full);
            return (root, root);
        }
        if (DiscImages.IsImagePath(full) && File.Exists(full)) return (full, Path.GetDirectoryName(full)!);
        throw new ArgumentException("输入路径须为现有的游戏文件夹或受支持的光盘镜像：" + path);
    }

    internal static string Output(string path, bool? directory = null)
    {
        string full = Validate(path);
        if ((directory == true && File.Exists(full)) || (directory == false && Directory.Exists(full)))
            throw new ArgumentException("输出路径的文件或目录类型不匹配：" + path);
        return full;
    }

    internal static string SourceMember(string root, string name, bool allowAbsolute)
    {
        string path;
        if (allowAbsolute && Path.IsPathFullyQualified(name)) path = Validate(name);
        else
        {
            try { path = Validate(SafeFiles.Child(root, name)); }
            catch (InvalidDataException error) { throw new ArgumentException("输入清单必须使用目录内的相对路径：" + name, error); }
        }
        if (!SafeFiles.Within(path, root)) throw new ArgumentException("输入清单的路径超过所选目录：" + name);
        return Path.TrimEndingDirectorySeparator(path);
    }

    internal static void KeepReadOnly(string source, string target)
    {
        if (Path.TrimEndingDirectorySeparator(source).Equals(Path.TrimEndingDirectorySeparator(target), Comparison) ||
            (Directory.Exists(source) && SafeFiles.Within(target, source)))
            throw new ArgumentException("输出位置与只读输入路径重叠。");
    }

    internal static void KeepDisjoint(string first, string second)
    {
        if (Path.TrimEndingDirectorySeparator(first).Equals(Path.TrimEndingDirectorySeparator(second), Comparison) ||
            SafeFiles.Within(first, second) || SafeFiles.Within(second, first))
            throw new ArgumentException("命令产物与 JSON 报告的路径重叠。");
    }

    internal static void CheckProjectTree(string root, CancellationToken token)
    {
        if (!Directory.Exists(root)) return;
        var pending = new Stack<string>();
        pending.Push(root);
        while (pending.TryPop(out string? directory))
        {
            token.ThrowIfCancellationRequested();
            foreach (var entry in new DirectoryInfo(directory).EnumerateFileSystemInfos())
            {
                token.ThrowIfCancellationRequested();
                var attributes = entry.Attributes;
                if ((attributes & FileAttributes.ReparsePoint) != 0)
                    throw new ArgumentException("项目内存在重解析点：" + entry.FullName);
                if ((attributes & FileAttributes.Directory) != 0) pending.Push(entry.FullName);
            }
        }
    }

    private static string Validate(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || path.IndexOf('\0') >= 0 ||
            (Path.IsPathRooted(path) && !Path.IsPathFullyQualified(path)))
            throw new ArgumentException("路径为空或格式无效。");
        string separated = path.Replace('\\', '/');
        if (separated.StartsWith("//?/", StringComparison.Ordinal) || separated.StartsWith("//./", StringComparison.Ordinal) ||
            separated.Split('/').Any(part => part == ".." || part != "." && part.Length != part.TrimEnd('.', ' ').Length))
            throw new ArgumentException("路径包含设备命名空间或上级目录跳转。");
        string full = Path.GetFullPath(path);
        string volume = Path.GetPathRoot(full)!;
        string relative = Path.TrimEndingDirectorySeparator(full)[volume.Length..];
        if (relative.Length > 0)
        {
            try { _ = SafeFiles.Child(volume, relative); }
            catch (InvalidDataException error) { throw new ArgumentException("路径包含不安全的名称：" + path, error); }
        }
        string leaf = Path.TrimEndingDirectorySeparator(full);
        for (string? cursor = leaf; cursor != null; cursor = Path.GetDirectoryName(cursor))
        {
            FileAttributes attributes;
            try { attributes = File.GetAttributes(cursor); }
            catch (FileNotFoundException) { continue; }
            catch (DirectoryNotFoundException) { continue; }
            if ((attributes & FileAttributes.ReparsePoint) != 0)
                throw new ArgumentException("输入或输出路径经过重解析点：" + cursor);
            if (!cursor.Equals(leaf, Comparison) && (attributes & FileAttributes.Directory) == 0)
                throw new ArgumentException("路径的上级条目不是目录：" + cursor);
        }
        return full;
    }
}
