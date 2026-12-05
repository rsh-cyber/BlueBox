using System.Security.Cryptography;
using System.Text;

namespace BlueBox.Core;

public sealed class OrganizeRuleFileChangedException() : IOException("磁盘上的规则文件已变更，请先重新载入文件。");

/// <summary>A portable rule layer, with optimistic conflict detection for an open editor.</summary>
public sealed class OrganizeRuleFile
{
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private sealed record Snapshot(string Revision, string? Text, string? ReadError);
    private Snapshot? opened;
    public string FilePath { get; }
    public bool Exists => opened != null;
    public string? Text => opened?.Text;
    public string? ReadError => opened?.ReadError;
    /// <summary>The revision shown by the editor. An empty value represents an absent file.</summary>
    public string Revision => opened?.Revision ?? "";

    public OrganizeRuleFile(string path)
    {
        FilePath = AgentPaths.Output(path, directory: false);
        Reload();
    }

    public void Reload() => opened = ReadCurrent(FilePath);

    public void Save(string json)
    {
        OrganizeRules.ValidateJson(json);
        byte[] bytes = Utf8.GetBytes(json);
        using var gate = ProjectMutationGate.Enter(FilePath, CancellationToken.None);
        RequireCurrent();
        SafeFiles.WriteReplacement(FilePath, output => output.Write(bytes));
        opened = new(Convert.ToHexString(SHA256.HashData(bytes)), json, null);
    }

    public void Delete()
    {
        using var gate = ProjectMutationGate.Enter(FilePath, CancellationToken.None);
        RequireCurrent();
        if (!Exists) return;
        File.Delete(FilePath);
        opened = null;
    }

    private void RequireCurrent()
    {
        RequireRevision(ReadCurrent(FilePath), Revision);
    }

    internal static string? ReadReviewedText(string path, string revision)
    {
        var snapshot = ReadCurrent(path);
        RequireRevision(snapshot, revision);
        if (snapshot?.ReadError is { } error) throw new InvalidDataException(error);
        return snapshot?.Text;
    }

    private static void RequireRevision(Snapshot? snapshot, string revision)
    {
        if ((snapshot?.Revision ?? "") != revision) throw new OrganizeRuleFileChangedException();
    }

    private static Snapshot? ReadCurrent(string path)
    {
        path = AgentPaths.Output(path, directory: false);
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (stream.Length > OrganizeRules.MaxFileBytes)
                return new($"oversize-{stream.Length}-{File.GetLastWriteTimeUtc(path).Ticks}", null,
                    $"文件超过 {OrganizeRules.MaxFileBytes} 字节。");
            byte[] bytes = new byte[(int)stream.Length];
            stream.ReadExactly(bytes);
            if (stream.ReadByte() >= 0) throw new IOException("读取期间规则文件大小发生变化，请重新载入文件。");
            string revision = Convert.ToHexString(SHA256.HashData(bytes));
            int offset = bytes.AsSpan().StartsWith(Encoding.UTF8.Preamble) ? Encoding.UTF8.Preamble.Length : 0;
            try { return new(revision, Utf8.GetString(bytes, offset, bytes.Length - offset), null); }
            catch (DecoderFallbackException) { return new(revision, null, "规则文件必须使用 UTF-8 编码。"); }
        }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
    }
}
