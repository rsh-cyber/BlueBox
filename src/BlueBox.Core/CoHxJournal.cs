using System.Text.Json;

namespace BlueBox.Core;

/// <summary>A single task writer maintains a checkpoint separate from the project and its manifest.</summary>
internal sealed class CoHxJournal : IDisposable
{
    private readonly string root, extract;
    private readonly FileStream journal;
    private readonly CoHxExtractSummary summary;
    private readonly Dictionary<CoHxMemberIdentity, CoHxReceipt> existing = [];
    private readonly Dictionary<string, CoHxMemberIdentity> owners = new(StringComparer.OrdinalIgnoreCase);
    private const int MaxLine = 256 * 1024;

    internal CoHxJournal(string root, CoHxExtractSummary summary, CancellationToken token)
    {
        this.root = root;
        this.summary = summary;
        Directory.CreateDirectory(SafeFiles.CheckProjectPath(root, root));
        extract = Checked("extract");
        Directory.CreateDirectory(extract);
        string path = Checked(summary.Manifest);
        // Never append through an existing hard link. Compact a torn final record before resuming.
        if (File.Exists(path))
        {
            Replace(path, destination =>
            {
                using var input = File.OpenRead(Checked(summary.Manifest));
                byte[] line = new byte[MaxLine];
                int size = 0;
                while (input.ReadByte() is int b and >= 0)
                {
                    if (size == MaxLine) throw new InvalidDataException();
                    line[size++] = (byte)b;
                    if (b != '\n') continue;
                    token.ThrowIfCancellationRequested();
                    var row = JsonSerializer.Deserialize<CoHxReceipt>(line.AsSpan(0, size), CoTaskWire.Json)
                        ?? throw new InvalidDataException();
                    Track(row);
                    destination.Write(line, 0, size);
                    size = 0;
                }
            });
        }
        journal = new FileStream(Checked(summary.Manifest), FileMode.Append, FileAccess.Write, FileShare.Read);
    }

    private void Track(CoHxReceipt row)
    {
        if (row.Status is not ("verified" or "skipped-existing")) return;
        if (row.Identity is null || row.Sha256 is not { Length: 64 } || !row.Sha256.All(char.IsAsciiHexDigit) ||
            row.ActualAdler32 != row.Identity.ExpectedAdler32 || row.Bytes < 0 ||
            !Xp3HxNameResolver.IsSafePath(row.RelativePath) || row.RelativePath.Contains('\\') ||
            row.NameSource is not ("outer-plain" or "hx-names" or "candidate-hash" or "anonymous") ||
            (owners.TryGetValue(row.RelativePath, out var other) && other != row.Identity) ||
            (existing.TryGetValue(row.Identity, out var prior) && prior.RelativePath != row.RelativePath))
            throw new InvalidDataException("invalid-checkpoint");
        owners[row.RelativePath] = row.Identity;
        existing[row.Identity] = row;
        if (row.Status == "verified")
        {
            summary.TaskFilesWritten++;
            summary.TaskBytesWritten = checked(summary.TaskBytesWritten + row.Bytes);
        }
    }

    internal void Append(CoHxReceipt row)
    {
        Track(row);
        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(row, CoTaskWire.Json);
        if (bytes.Length >= MaxLine) throw new InvalidDataException();
        journal.Write(bytes);
        journal.WriteByte((byte)'\n');
        journal.Flush();
    }

    internal CoHxReceipt? Find(CoHxMemberIdentity id) => existing.GetValueOrDefault(id);
    internal string FilePath(string relative) => SafeFiles.CheckProjectPath(root, SafeFiles.Child(extract, relative));
    private string Checked(string relative) => SafeFiles.CheckProjectPath(root, SafeFiles.Child(root, relative));
    internal string Part() => Checked($"{Guid.NewGuid():N}.part");

    internal bool Occupied(string relative)
    {
        // An unaccounted file may belong to another identity. Never adopt or replace it on name alone.
        if (owners.ContainsKey(relative)) return true;
        string path = FilePath(relative);
        return File.Exists(path) || Directory.Exists(path);
    }

    internal void Publish(string part, string relative, bool repair)
    {
        string path = FilePath(relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.Move(part, FilePath(relative), overwrite: repair);
    }

    private void Replace(string destination, Action<FileStream> write)
    {
        string part = Part();
        bool created = false;
        try
        {
            using (var file = new FileStream(part, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                created = true;
                write(file);
            }
            File.Move(part, SafeFiles.CheckProjectPath(root, destination), overwrite: true);
            created = false;
        }
        finally { if (created) File.Delete(part); }
    }

    internal void SaveSummary() => Replace(Checked(summary.Summary),
        file => JsonSerializer.Serialize(file, summary, CoTaskWire.Json));
    public void Dispose() => journal.Dispose();
}
