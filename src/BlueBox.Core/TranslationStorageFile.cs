using System.Buffers.Binary;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace BlueBox.Core;

internal sealed class TranslationStorageFile(string filePath, string? projectRoot = null)
{
    private readonly string _mutexName = MutexName(filePath);
    internal string FilePath { get; } = filePath;

    internal static TranslationStorageFile ForProject(ProjectSession project, string name)
    {
        ArgumentNullException.ThrowIfNull(project);
        if (!Path.IsPathFullyQualified(project.Root))
            throw new ArgumentException("请选择有效的项目目录。", nameof(project));
        string root = AgentPaths.Output(project.Root, directory: true);
        return new(SafeFiles.Child(root, Path.Combine("文本", name)), root);
    }

    internal static void EnsureWritable(ProjectSession project)
    {
        ArgumentNullException.ThrowIfNull(project);
        if (project.Document.Imported)
            throw new InvalidOperationException("只读导入项目无法修改辅助译文或项目术语表。");
    }

    internal static string? LanguageKey(string? language)
    {
        if (language is "zh-Hans" or "zh-Hant" or "en" or "ja") return language;
        string? canonical = EmbeddedMultilingualText.CanonicalLanguageBucket(language);
        return canonical == "other" ? null : canonical;
    }

    internal T Access<T>(Func<T> operation)
    {
        using var mutex = new Mutex(initiallyOwned: false, _mutexName);
        try
        {
            if (!mutex.WaitOne(TimeSpan.FromSeconds(15)))
                throw new IOException("等待翻译数据文件解锁超时。");
        }
        catch (AbandonedMutexException)
        {
            // WaitOne assigns ownership after the previous writer exits.
        }

        try
        {
            ValidatePath();
            return operation();
        }
        finally { mutex.ReleaseMutex(); }
    }

    internal FileStream? OpenRead()
    {
        try { return new(FilePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete); }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
    }

    internal void PrepareParent()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
        ValidatePath();
    }

    internal void Replace(Action<Stream> write)
    {
        PrepareParent();
        string temporary = FilePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        bool owned = false;
        try
        {
            using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                owned = true;
                write(output);
                output.Flush(flushToDisk: true);
            }

            ValidatePath();
            if (!OperatingSystem.IsWindows() || !File.Exists(FilePath) || !TryReplaceWindows(temporary, FilePath))
                File.Move(temporary, FilePath, overwrite: true);
            owned = false;
        }
        finally { if (owned) File.Delete(temporary); }
    }

    private void ValidatePath()
    {
        if (projectRoot == null)
        {
            _ = AgentPaths.Output(FilePath, directory: false);
            return;
        }

        _ = AgentPaths.Output(projectRoot, directory: true);
        ProjectOrganizer.CheckPath(projectRoot, FilePath);
    }

    private static string MutexName(string path)
    {
        bool windows = OperatingSystem.IsWindows();
        string key = windows ? path.ToUpperInvariant() : path;
        string hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key)));
        return (windows ? @"Global\" : "") + "BlueBox.Translation." + hash;
    }

    private static bool TryReplaceWindows(string temporary, string destination)
    {
        const uint deleteAccess = 0x00010000;
        const uint openReparsePoint = 0x00200000;
        const int fileRenameInfoEx = 22;
        const uint replaceIfExists = 1;
        const uint posixSemantics = 2;
        using var handle = CreateFileW(ExtendedPath(temporary), deleteAccess, FileShare.ReadWrite | FileShare.Delete,
            IntPtr.Zero, FileMode.Open, openReparsePoint, IntPtr.Zero);
        if (handle.IsInvalid)
            throw new IOException("无法打开翻译数据临时文件。", new Win32Exception(Marshal.GetLastPInvokeError()));

        // FILE_RENAME_INFO has a zero root handle and a variable-length UTF-16 file name.
        byte[] name = Encoding.Unicode.GetBytes(ExtendedPath(destination));
        int lengthOffset = 2 * IntPtr.Size;
        int nameOffset = lengthOffset + sizeof(uint);
        byte[] info = new byte[nameOffset + name.Length + sizeof(char)];
        BinaryPrimitives.WriteUInt32LittleEndian(info, replaceIfExists | posixSemantics);
        BinaryPrimitives.WriteInt32LittleEndian(info.AsSpan(lengthOffset), name.Length);
        name.CopyTo(info.AsSpan(nameOffset));

        // A single rename keeps old read handles valid and new opens see the replacement without a gap.
        if (SetFileInformationByHandle(handle, fileRenameInfoEx, info, (uint)info.Length)) return true;
        int error = Marshal.GetLastPInvokeError();
        if (error is 1 or 50 or 87 or 120) return false; // The filesystem does not support this rename mode.
        throw new IOException("无法替换翻译数据文件。", new Win32Exception(error));
    }

    private static string ExtendedPath(string path) => path.StartsWith(@"\\", StringComparison.Ordinal)
        ? @"\\?\UNC\" + path[2..] : @"\\?\" + path;

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string path, uint access, FileShare share, IntPtr security, FileMode mode,
        uint flags, IntPtr template);

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetFileInformationByHandle(SafeFileHandle file, int informationClass, byte[] data, uint size);
}
