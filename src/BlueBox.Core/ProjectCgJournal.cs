using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace BlueBox.Core;

// A sealed, root-bound list describes exactly one page. No project-supplied path is a grant.
// All staged files are flushed before the first rename. The header is the final commit point.
internal static class ProjectCgJournal
{
    private const string Marker = "诊断/cg-pending.bin";
    private const int MaxBytes = 1 << 20;
    internal sealed record Change(string Path, string? Before, string After);
    private sealed record Page(string Nonce, Change[] Changes);
    internal sealed class SimulatedStop : Exception { }
    internal static readonly AsyncLocal<int> InterruptAfter = new();

    internal static bool Pending(string root) => File.Exists(Path.Combine(root, Marker));

    private static byte[] Entropy(string root) => SHA256.HashData(Encoding.UTF8.GetBytes(
        "BlueBox.CgPage.v1/" + Path.TrimEndingDirectorySeparator(Path.GetFullPath(root)).ToUpperInvariant()));

    internal static void Start(string root, string nonce, Change[] changes, CoCommitIo io, CancellationToken token)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        var page = new Page(nonce, changes);
        Validate(page);
        var bytes = ProtectedData.Protect(JsonSerializer.SerializeToUtf8Bytes(page, DataJson.LineOptions),
            Entropy(root), DataProtectionScope.CurrentUser);
        if (bytes.Length > MaxBytes) throw Invalid();
        io.ReserveExtra(bytes.Length);
        io.Check(bytes.Length);
        string staged = Local(root, Marker + "." + nonce + ".part");
        bool owned = false;
        try
        {
            using (var stream = new FileStream(staged, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                owned = true;
                stream.Write(bytes);
                stream.Flush(true);
            }
            token.ThrowIfCancellationRequested();
            File.Move(Local(root, Marker + "." + nonce + ".part"), Local(root, Marker));
            owned = false;
        }
        finally { if (owned) File.Delete(Local(root, Marker + "." + nonce + ".part")); }
    }

    private static string Local(string root, string path) => ProjectCgResumeService.Local(root, path);
    private static InvalidDataException Invalid() => new("CG 续合事务或相关文件已变更，已保留现场，请核对原项目。");

    private static void Validate(Page page)
    {
        if (page.Changes is not { Length: >= 2 and <= 145 } ||
            !Guid.TryParseExact(page.Nonce, "N", out _) ||
            page.Changes[^1]?.Path != CoExtractionPatchSnapshots.ProjectIndex ||
            page.Changes[^1].Before == null || page.Changes[^1].Before == page.Changes[^1].After) throw Invalid();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var row in page.Changes)
        {
            if (row == null || !seen.Add(row.Path) || !CoExtractionPatchSnapshots.IsDigest(row.After)
                || row.Before != null && !CoExtractionPatchSnapshots.IsDigest(row.Before)) throw Invalid();
        }
        if (!seen.Contains(ProjectCgResumeService.CatalogFile) || !seen.Contains("assets.jsonl")) throw Invalid();
    }

    // Caller holds the project mutation gate. Verify all paths and hashes before changing anything.
    // Recovery is repeatable even if the process is lost during rollback or backup retirement.
    internal static void Recover(string root)
    {
        if (!Pending(root)) return;
        if (!OperatingSystem.IsWindows() || new CoExtractionPatchSnapshots(root).HasPending()) throw Invalid();
        string marker = Local(root, Marker);
        Page page;
        try
        {
            using var input = File.OpenRead(marker);
            if (input.Length is <= 0 or > MaxBytes) throw Invalid();
            var bytes = new byte[(int)input.Length];
            input.ReadExactly(bytes);
            page = JsonSerializer.Deserialize<Page>(ProtectedData.Unprotect(bytes, Entropy(root),
                DataProtectionScope.CurrentUser), DataJson.LineOptions) ?? throw Invalid();
        }
        catch (Exception e) when (e is CryptographicException or JsonException) { throw Invalid(); }
        Validate(page);

        string? Hash(string relative)
        {
            string file = Local(root, relative);
            if (Directory.Exists(file)) throw Invalid();
            return File.Exists(file) ? SafeFiles.HashFile(file) : null;
        }
        var header = page.Changes[^1];
        bool committed = Hash(header.Path) == header.After;
        var cleanup = new List<Action>();
        foreach (var row in page.Changes.Reverse())
        {
            string temp = row.Path + "." + page.Nonce + ".part";
            string backup = row.Path + "." + page.Nonce + ".bak";
            string? current = Hash(row.Path), old = Hash(backup), pending = Hash(temp);
            if (old != null && old != row.Before || pending != null && pending != row.After) throw Invalid();
            if (committed)
            {
                if (current != row.After || pending != null) throw Invalid();
                if (old != null) cleanup.Add(() => File.Delete(Local(root, backup)));
            }
            else if (old != null)
            {
                if (current != row.After || pending != null) throw Invalid();
                cleanup.Add(() => File.Replace(Local(root, backup), Local(root, row.Path), null));
            }
            else if (pending != null)
            {
                // A create-only move can lose a race with an unrelated file. Never remove that file.
                if (row.Before != null && current != row.Before) throw Invalid();
                cleanup.Add(() => File.Delete(Local(root, temp)));
            }
            else if (row.Before == null && current == row.After)
                cleanup.Add(() => File.Delete(Local(root, row.Path)));
            else if (current != row.Before) throw Invalid();
        }
        foreach (var action in cleanup) action();
        File.Delete(Local(root, Marker));
    }
}
