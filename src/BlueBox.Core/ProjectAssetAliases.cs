using System.Runtime.InteropServices;

namespace BlueBox.Core;

// One transaction, one project. Only the identities of files created with CreateNew
// by this intake can back a classified binary or a preview with a corrected suffix.
// No stage files, pre-existing assets, editable text views or index files are linked.
internal sealed class ProjectAssetAliases(CoCommitIo io)
{
    private readonly Dictionary<string, uint> owned = new(StringComparer.Ordinal);

    internal void Created(FileStream output)
    {
        if (!OperatingSystem.IsWindows()) return;
        if (ProbeSource.WindowsLinkCount(output.SafeFileHandle) != 1)
            throw new IOException("新写入的项目文件存在未授权链接。");
        owned.Add(ProbeSource.WindowsIdentity(output.SafeFileHandle), 1);
    }

    internal bool TryCreate(string project, string source, string target, string digest, CancellationToken token,
        Action? beforeCreate = null)
    {
        token.ThrowIfCancellationRequested();
        ProjectOrganizer.CheckPath(project, source);
        ProjectOrganizer.CheckPath(project, target);
        if (ExternalMediaProbe.IsEditableTextPath(source) || ExternalMediaProbe.IsEditableTextPath(target)) return false;
        if (!SafeFiles.Within(source, SafeFiles.Child(project, "资源")) &&
            !SafeFiles.Within(source, SafeFiles.Child(project, "PNG"))) return false;
        using var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        if (OperatingSystem.IsWindows())
        {
            var identity = ProbeSource.WindowsIdentity(input.SafeFileHandle);
            if (!owned.TryGetValue(identity, out var links)) return false;
            if (ProbeSource.WindowsLinkCount(input.SafeFileHandle) != links ||
                !StringComparer.OrdinalIgnoreCase.Equals(SafeFiles.HashStream(input, token), digest))
                throw new IOException("项目原件链接或 SHA-256 已变化。");
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            ProjectOrganizer.CheckPath(project, target);
            beforeCreate?.Invoke();
            if (CreateHardLink(target, source, IntPtr.Zero))
            {
                using var alias = File.OpenRead(target);
                if (ProbeSource.WindowsIdentity(alias.SafeFileHandle) != identity ||
                    ProbeSource.WindowsLinkCount(alias.SafeFileHandle) != links + 1)
                    throw new IOException("项目内分类文件身份不符。");
                owned[identity] = links + 1;
                return true;
            }
            int error = Marshal.GetLastWin32Error();
            if (error is not (1 or 50 or 1142)) // unsupported filesystem or link limit
                throw new IOException("创建项目内分类文件失败。", unchecked((int)0x80070000) | error);
        }
        io.ReserveExtra(input.Length);
        return false;
    }

    [DllImport("kernel32.dll", EntryPoint = "CreateHardLinkW", CharSet = CharSet.Unicode,
        ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateHardLink(string link, string existing, IntPtr securityAttributes);
}
