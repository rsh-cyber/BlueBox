using System.Buffers;
using System.Security.Cryptography;

namespace BlueBox.Core;

internal sealed record SourceRegion(string Path,long Offset,long Length)
{
    internal byte[]? PrefixXorMask { get; init; }
    internal SpanAction<byte, CancellationToken>? BlockDecoder { get; init; }
}

public static class SafeFiles
{
    private static readonly SearchValues<char> InvalidFileNameChars = SearchValues.Create(Path.GetInvalidFileNameChars());
    private const int CopyBufferBytes = 128 * 1024;
    [ThreadStatic] private static ProjectWrites? projectWrites;

    public static string Child(string root, string relative)
    {
        if (string.IsNullOrWhiteSpace(relative) || Path.IsPathRooted(relative) || relative.Contains(':'))
            throw new InvalidDataException("资源名称不是安全的相对路径。");
        var parts = relative.Replace('\\', '/').Split('/');
        foreach (var part in parts)
        {
            if (part is "" or "." or ".." || part.EndsWith(' ') || part.EndsWith('.') ||
                part.AsSpan().ContainsAny(InvalidFileNameChars))
                throw new InvalidDataException("资源名称包含非法路径。");
            // Win32 reserves device names even when the component has several extensions.
            int dot = part.IndexOf('.');
            var stem = (dot < 0 ? part : part[..dot]).ToUpperInvariant();
            if (stem is "CON" or "PRN" or "AUX" or "NUL" ||
                (stem.Length == 4 && (stem.StartsWith("COM", StringComparison.Ordinal) || stem.StartsWith("LPT", StringComparison.Ordinal)) &&
                    (char.IsDigit(stem[3]) || stem[3] is '¹' or '²' or '³')))
                throw new InvalidDataException("资源名称使用了系统保留名称。");
        }
        var fullRoot = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        var target = Path.GetFullPath(Path.Combine(root, relative));
        if (!target.StartsWith(fullRoot, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("资源路径超出项目。");
        return target;
    }

    public static bool Within(string candidate, string root)
    {
        var a = Path.GetFullPath(candidate);
        var b = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        return a.StartsWith(b, StringComparison.OrdinalIgnoreCase);
    }

    internal static string CheckProjectPath(string root, string path)
    {
        root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        path = Path.GetFullPath(path);
        string relative = Path.GetRelativePath(root, path);
        if (Path.IsPathRooted(relative) || relative == ".." ||
            relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal))
            throw new InvalidDataException("路径超出项目范围。");

        string component = root;
        CheckReparsePoint(component);
        if (relative != ".")
            foreach (string name in relative.Split(Path.DirectorySeparatorChar))
            {
                component = Path.Combine(component, name);
                CheckReparsePoint(component);
            }
        return path;
    }

    private static void CheckReparsePoint(string path)
    {
        try
        {
            if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException("跳过重解析点：" + path);
        }
        catch (FileNotFoundException) { }
        catch (DirectoryNotFoundException) { }
    }

    // The synchronous extraction and text stages call shared writers through their format readers.
    internal static IDisposable ProtectProjectWrites(string root)
    {
        if (projectWrites is { } outer) CheckProjectPath(outer.Root, root);
        var scope = new ProjectWrites(CheckProjectPath(root, root), projectWrites);
        projectWrites = scope;
        return scope;
    }

    internal static string CheckWritePath(string path) =>
        projectWrites is { } scope ? CheckProjectPath(scope.Root, path) : path;

    private sealed class ProjectWrites(string root, ProjectWrites? outer) : IDisposable
    {
        internal string Root { get; } = root;
        public void Dispose() => projectWrites = outer;
    }

    public static IEnumerable<string> EnumerateFiles(string root, int maximum = 200000)
    {
        var pending = new Stack<(string Path, int Depth)>(); pending.Push((root, 0)); var count = 0;
        while (pending.Count > 0)
        {
            var current = pending.Pop(); string[] entries;
            try { entries = Directory.GetFileSystemEntries(current.Path); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { continue; }
            foreach (var entry in entries)
            {
                FileAttributes flags;
                try { flags = File.GetAttributes(entry); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { continue; }
                if ((flags & FileAttributes.ReparsePoint) != 0) continue;
                if ((flags & FileAttributes.Directory) != 0)
                {
                    if (current.Depth >= 24) throw new InvalidDataException("目录嵌套超过上限。");
                    pending.Push((entry, current.Depth + 1));
                }
                else
                {
                    if (++count > maximum) throw new InvalidDataException("文件数量超过上限，请选择具体项目。");
                    yield return entry;
                }
            }
        }
    }

    public static string Slug(string value)
    {
        string text = ReplaceInvalidFileNameChars(value).Trim(' ', '.');
        return text.Length == 0 ? "未命名项目" : TruncateFileName(text, 70);
    }

    internal static string ReplaceInvalidFileNameChars(string value)
    {
        int first = value.AsSpan().IndexOfAny(InvalidFileNameChars);
        if (first < 0) return value;
        return string.Create(value.Length, (value, first), static (destination, state) =>
        {
            state.value.AsSpan().CopyTo(destination);
            for (int i = state.first; i < destination.Length; i++)
                if (InvalidFileNameChars.Contains(destination[i])) destination[i] = '_';
        });
    }

    internal static string TruncateFileName(string name, int maxLength)
    {
        if (name.Length <= maxLength) return name;
        if (char.IsHighSurrogate(name[maxLength - 1]) && char.IsLowSurrogate(name[maxLength])) maxLength--;
        return name[..maxLength];
    }

    public static string HashFile(string path)
    {
        using var input = File.OpenRead(path);
        return HashStream(input, CancellationToken.None);
    }

    internal static string HashStream(Stream input, CancellationToken token)
    {
        if (!token.CanBeCanceled) return Convert.ToHexString(SHA256.HashData(input));
        token.ThrowIfCancellationRequested();
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        byte[] buffer = ArrayPool<byte>.Shared.Rent(64 * 1024);
        try
        {
            while (true)
            {
                token.ThrowIfCancellationRequested();
                int read = input.Read(buffer, 0, buffer.Length);
                if (read == 0) break;
                hash.AppendData(buffer, 0, read);
            }
            token.ThrowIfCancellationRequested();
            return Convert.ToHexString(hash.GetHashAndReset());
        }
        finally { ArrayPool<byte>.Shared.Return(buffer); }
    }

    internal static void WriteReplacement(string target, Action<Stream> write)
    {
        target = CheckWritePath(Path.GetFullPath(target));
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        string temporary = target + "." + Guid.NewGuid().ToString("N") + ".tmp";
        bool owned = false;
        try
        {
            using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                owned = true;
                write(output);
            }
            CheckWritePath(target);
            File.Move(temporary, target, overwrite: true);
            owned = false;
        }
        finally { if (owned) File.Delete(temporary); }
    }

    public static string CopyRange(string input, long offset, long length, string target, CancellationToken token, byte xorKey = 0)
        => CopyRanges([new(input,offset,length)],target,token,xorKey);

    // The caller holds the exact read handle used by the executable filter. Write
    // into a fresh, private project tree; never reuse a pre-existing destination.
    internal static string CopyNewIntakeFile(FileStream source, string target, CoCommitIo io,
        ProjectAssetAliases? aliases, CancellationToken token)
    {
        target = CheckWritePath(target);
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        using var output = new FileStream(target, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        byte[] buffer = ArrayPool<byte>.Shared.Rent(CopyBufferBytes);
        try
        {
            source.Position = 0;
            long left = source.Length;
            while (left > 0)
            {
                token.ThrowIfCancellationRequested();
                int count = (int)Math.Min(left, CopyBufferBytes);
                source.ReadExactly(buffer.AsSpan(0, count));
                io.Check(count);
                output.Write(buffer, 0, count);
                io.Copied(count);
                hash.AppendData(buffer, 0, count);
                left -= count;
            }
            output.Flush();
            aliases?.Created(output);
            return Convert.ToHexString(hash.GetHashAndReset());
        }
        finally { ArrayPool<byte>.Shared.Return(buffer); }
    }

    internal static bool FatalIntakeIo(Exception error)
    {
        for (Exception? ex = error; ex != null; ex = ex.InnerException)
        {
            if (ex.HResult is unchecked((int)0x80070070) or unchecked((int)0x80070027)) return true;
            if (CoCommitIo.Current != null && ex is IOException or UnauthorizedAccessException) return true;
        }
        return false;
    }

    internal static string CopyRanges(IReadOnlyList<SourceRegion> regions,string target,CancellationToken token,byte xorKey=0)
    {
        target=CheckWritePath(target);
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        var temp=target+"."+Guid.NewGuid().ToString("N")+".part";
        long length=0;
        try
        {
            using var hash=IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            using (var dst=new FileStream(temp,FileMode.CreateNew,FileAccess.Write,FileShare.None))
            {
                byte[] buffer=ArrayPool<byte>.Shared.Rent(CopyBufferBytes);
                try
                {
                    foreach(var region in regions)
                    {
                        token.ThrowIfCancellationRequested();
                        using var src=new FileStream(region.Path,FileMode.Open,FileAccess.Read,FileShare.Read);
                        if(region.Offset<0 || region.Length<0 || region.Offset>src.Length || region.Length>src.Length-region.Offset)
                            throw new InvalidDataException("条目边界超出来源文件。");
                        length=checked(length+region.Length);
                        src.Position=region.Offset;
                        long left=region.Length;
                        while(left>0)
                        {
                            token.ThrowIfCancellationRequested();
                            int n=(int)Math.Min(left,CopyBufferBytes);
                            if (region.BlockDecoder != null)
                                src.ReadExactly(buffer.AsSpan(0, n)); // Keep successive decode chunks aligned.
                            else
                                n=src.Read(buffer,0,n);
                            if(n==0)throw new EndOfStreamException();
                            if(xorKey!=0)for(int i=0;i<n;i++)buffer[i]^=xorKey;
                            if(region.PrefixXorMask is {} mask && region.Length-left < mask.Length)
                            {
                                int at=(int)(region.Length-left);
                                for(int i=0;i<Math.Min(n,mask.Length-at);i++)buffer[i]^=mask[at+i];
                            }
                            region.BlockDecoder?.Invoke(buffer.AsSpan(0, n), token);
                            CoCommitIo.Current?.Check(n);
                            dst.Write(buffer,0,n);
                            hash.AppendData(buffer,0,n);
                            left-=n;
                        }
                    }
                }
                finally { ArrayPool<byte>.Shared.Return(buffer); }
                dst.Flush();
            }
            return CompleteCopy(temp, target, length, hash, token);
        }
        finally { if (File.Exists(temp)) File.Delete(temp); }
    }

    internal static string CopyPayload(Func<Stream> open, long length, string target, CancellationToken token)
    {
        if (length < 0) throw new InvalidDataException("条目长度无效。");
        token.ThrowIfCancellationRequested();
        target = CheckWritePath(target);
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        string temp = target + "." + Guid.NewGuid().ToString("N") + ".part";
        bool created = false;
        try
        {
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            using (var input = open())
            using (var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                created = true;
                byte[] buffer = ArrayPool<byte>.Shared.Rent(CopyBufferBytes);
                try
                {
                    for (long left = length; left > 0;)
                    {
                        token.ThrowIfCancellationRequested();
                        int count = (int)Math.Min(left, CopyBufferBytes);
                        input.ReadExactly(buffer.AsSpan(0, count));
                        output.Write(buffer, 0, count);
                        hash.AppendData(buffer, 0, count);
                        left -= count;
                    }
                    if (input.ReadByte() != -1) throw new InvalidDataException("条目载荷长于目录声明值。");
                }
                finally { ArrayPool<byte>.Shared.Return(buffer); }
            }
            return CompleteCopy(temp, target, length, hash, token);
        }
        finally { if (created && File.Exists(temp)) File.Delete(temp); }
    }

    private static string CompleteCopy(string temporary, string target, long length, IncrementalHash hash, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        CheckWritePath(target);
        string digest = Convert.ToHexString(hash.GetHashAndReset());
        if (File.Exists(target))
        {
            if (new FileInfo(target).Length != length || HashFile(target) != digest)
                throw new IOException("目标已有不同内容，已保留原文件：" + target);
        }
        else File.Move(temporary, target);
        return digest;
    }

    public static string WriteNew(string target, byte[] bytes)
    {
        target = CheckWritePath(target);
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        var digest = Convert.ToHexString(SHA256.HashData(bytes));
        if (File.Exists(target))
        {
            if (HashFile(target) != digest) throw new IOException("目标已有不同内容：" + target);
            return digest;
        }
        var temp = target + "." + Guid.NewGuid().ToString("N") + ".part";
        try {
            using (var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None)) output.Write(bytes);
            CheckWritePath(target);
            File.Move(temp, target);
        } finally { if (File.Exists(temp)) File.Delete(temp); }
        return digest;
    }
}
