using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using static BlueBox.Core.ProjectCgResumeService;

namespace BlueBox.Core;

// New images are create-only. Replace index files last, keeping the old versions by rename
// until the project header is committed. Cancellation is honored up to that short boundary.
internal sealed class ProjectCgWriteBatch(ProjectSession project, CoCommitIo io, CancellationToken token) : IDisposable
{
    private const string Folder = ProjectOrganizer.Folder + "/";
    private const string Marker = Folder + ".bluebox-organizer";
    private const string Manifest = Folder + "资源清单.jsonl";
    private const string Report = Folder + "整理报告.json";
    private const string Generated = Folder + ".generated.json";
    private const string Intake = "诊断/外部共解入库.json";
    private const string Groups = "分类索引.json";
    private const string Assets = "assets.jsonl";
    private const string Header = CoExtractionPatchSnapshots.ProjectIndex;
    private readonly List<(AssetRecord Asset, string Output)> added = [];
    private readonly List<(string File, string Temp, string? Backup)> writes = [];
    private readonly Dictionary<string, (long Length, DateTime Modified, string Sha256)> indexes = new();
    private readonly HashSet<string> names = new(StringComparer.OrdinalIgnoreCase);
    private readonly string root = project.Root;
    private readonly string nonce = Guid.NewGuid().ToString("N");
    private long estimate;

    private string PathOf(string relative) => Local(root, relative);

    internal void Plan(ProjectCgResumePlan[] page)
    {
        CoIntakeLimits.CheckAssets(checked(project.Assets.Count + page.Length));
        long metadata = 0;
        foreach (string relative in new[] { Header, Assets, CatalogFile, Intake, Groups, Manifest, Report, Generated, Marker })
        {
            var file = new FileInfo(PathOf(relative));
            if (file.Exists)
            {
                using var handle = File.OpenRead(file.FullName);
                indexes.Add(relative, (file.Length, file.LastWriteTimeUtc, SafeFiles.HashStream(handle, token)));
                metadata = checked(metadata + file.Length);
            }
        }
        if (indexes.ContainsKey(Marker))
        {
            if (indexes[Marker].Length > 512 || File.ReadAllText(PathOf(Marker)) != project.Document.ProjectId ||
                !indexes.ContainsKey(Generated) || !indexes.ContainsKey(Manifest) || !indexes.ContainsKey(Report))
                throw new InvalidDataException("整理目录缺少完整的项目归属和清单。");
        }
        else if (Directory.Exists(PathOf(ProjectOrganizer.Folder)) &&
            Directory.EnumerateFileSystemEntries(PathOf(ProjectOrganizer.Folder)).Any())
            throw new InvalidDataException("整理目录已有其他内容。");
        if (File.Exists(PathOf(Folder + ".generated.pending.json")) ||
            File.Exists(PathOf(Folder + ".generated.assets.pending.jsonl")))
            throw new InvalidDataException("项目整理尚未结束，请稍后重试。");
        if (indexes.ContainsKey(Groups) && SafeFiles.HashFile(PathOf(Groups)) != project.Document.CategoryIndexHash)
            throw new InvalidDataException("分类索引已有编辑，已保留原文件。");

        // Both raw and organized copies occupy space. Charge the actual size before each write as well.
        estimate = page.Sum(p => p.EstimatedBytes);
        io.Plan(page.SelectMany(p => new[] { p.EstimatedBytes, p.EstimatedBytes }), [], metadata);
    }

    internal void Image(AssetRecord asset, byte[] data)
    {
        string output = Path.Combine("CG", Path.GetFileName(asset.Name));
        if (File.Exists(PathOf(Folder + output)) || !names.Add(output))
        {
            output = Path.Combine("CG", Path.GetFileNameWithoutExtension(asset.Name) + "_" +
                Path.GetFileName(Path.GetDirectoryName(asset.Id)) + ".png");
            if (!names.Add(output)) throw new IOException("整理文件名冲突。");
        }
        if (data.Length > estimate) io.ReserveExtra(checked((data.Length - estimate) * 2L));
        estimate = Math.Max(0, estimate - data.Length);
        Stage("资源/" + asset.Id, data, create: true);
        Stage(Folder + output, data, create: true);
        added.Add((asset, output));
    }

    private void Stage(string relative, byte[] data, bool create = false) =>
        Stage(relative, stream => Write(stream, data), create);

    private void Stage(string relative, Action<FileStream> write, bool create = false)
    {
        token.ThrowIfCancellationRequested();
        string file = PathOf(relative);
        bool replace = !create && indexes.ContainsKey(relative);
        if (!replace && File.Exists(file)) throw new IOException("目标文件已存在，拒绝覆盖。");
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        string temp = PathOf(relative + "." + nonce + ".part");
        using var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        writes.Add((file, temp, replace ? PathOf(relative + "." + nonce + ".bak") : null));
        write(output);
        output.Flush(true);
    }

    private void Write(Stream stream, ReadOnlySpan<byte> data)
    {
        while (data.Length != 0)
        {
            token.ThrowIfCancellationRequested();
            int size = Math.Min(1 << 20, data.Length);
            io.Check(size);
            stream.Write(data[..size]);
            io.Copied(size);
            data = data[size..];
        }
    }

    // Keep existing JSONL bytes verbatim, including fields unknown to this build.
    private string Append<T>(string relative, IEnumerable<T> entries)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        Stage(relative, output =>
        {
            void AppendBytes(ReadOnlySpan<byte> data)
            {
                Write(output, data);
                hash.AppendData(data);
            }
            if (indexes.ContainsKey(relative))
            {
                using var source = File.OpenRead(PathOf(relative));
                byte[] buffer = new byte[128 * 1024];
                int n;
                byte last = 10;
                while ((n = source.Read(buffer)) != 0)
                {
                    AppendBytes(buffer.AsSpan(0, n));
                    last = buffer[n - 1];
                }
                if (last != 10) AppendBytes("\n"u8);
            }
            foreach (var entry in entries)
            {
                AppendBytes(JsonSerializer.SerializeToUtf8Bytes(entry, DataJson.LineOptions));
                AppendBytes("\r\n"u8);
            }
        });
        return Convert.ToHexString(hash.GetHashAndReset());
    }

    private static byte[] Json<T>(T value) => JsonSerializer.SerializeToUtf8Bytes(value, DataJson.Options);

    private void Organize()
    {
        if (!indexes.ContainsKey(Marker)) Stage(Marker, Encoding.UTF8.GetBytes(project.Document.ProjectId));
        var records = indexes.ContainsKey(Generated)
            ? DataJson.Load<Dictionary<string, string>>(PathOf(Generated)) : new();
        foreach (string file in new[] { Manifest, Report })
            if (indexes.ContainsKey(file) && records.GetValueOrDefault(Path.GetFileName(file)) != SafeFiles.HashFile(PathOf(file)))
                throw new InvalidDataException("整理清单或报告已有编辑，已保留原文件。");

        foreach (var (asset, output) in added)
            records.Add("asset:" + output, asset.Sha256);
        records[Path.GetFileName(Manifest)] = Append(Manifest, added.Select(pair =>
        {
            var a = pair.Asset;
            return new { a.Id, a.Package, a.ArchiveIndex, a.OriginalName, a.Offset, category = "CG",
                group = "", a.CategoryEvidence, source = Path.GetRelativePath(root, a.RawPath), output = pair.Output };
        }));
        var report = indexes.ContainsKey(Report) ? DataJson.Load<OrganizationReport>(PathOf(Report)) : new();
        report.Assets += added.Count;
        report.Categories["CG"] = report.Categories.GetValueOrDefault("CG") + added.Count;
        byte[] data = Json(report);
        records[Path.GetFileName(Report)] = Digest(data);
        Stage(Report, data);
        Stage(Generated, Json(records));
        project.Document.OrganizationStatus = $"分类文件 {report.Assets:N0} 个，文案 {report.Dialogue:N0} 段" +
            (report.Issues.Count > 0 ? $"，{report.Issues.Count} 项需核对整理报告" : "");
    }

    private void IndexGroups()
    {
        // Existing category decisions may reflect personal rules. Do not reclassify old rows.
        using var prior = indexes.ContainsKey(Groups) ? JsonDocument.Parse(File.ReadAllBytes(PathOf(Groups))) : null;
        using var stream = new MemoryStream();
        using (var json = new Utf8JsonWriter(stream, new() { Indented = true, Encoder = DataJson.Options.Encoder }))
        {
            json.WriteStartObject();
            if (prior != null)
                foreach (var property in prior.RootElement.EnumerateObject())
                    if (property.Name != "CG") property.WriteTo(json);
            json.WriteStartArray("CG");
            if (prior != null && prior.RootElement.TryGetProperty("CG", out var list))
                foreach (var row in list.EnumerateArray()) row.WriteTo(json);
            foreach (var (a, _) in added)
                JsonSerializer.Serialize(json, new { a.Name, a.Package, a.RawPath, a.PreviewPath, a.State,
                    a.Dependency, a.DependencyAssetId, a.CategoryEvidence }, DataJson.Options);
            json.WriteEndArray();
            json.WriteEndObject();
        }
        var data = stream.ToArray();
        project.Document.CategoryIndexHash = Digest(data);
        Stage(Groups, data);
    }

    internal void Publish(byte[] catalog)
    {
        token.ThrowIfCancellationRequested();
        Append(Assets, added.Select(pair => pair.Asset));
        Organize();
        if (indexes.ContainsKey(Groups)) IndexGroups();
        else
        {
            var groups = project.Assets.Concat(added.Select(p => p.Asset)).GroupBy(a => a.Category);
            byte[] data = Json(groups.ToDictionary(g => g.Key, g => g.Select(a => new { a.Name, a.Package, a.RawPath,
                a.PreviewPath, a.State, a.Dependency, a.DependencyAssetId, a.CategoryEvidence })));
            project.Document.CategoryIndexHash = Digest(data);
            Stage(Groups, data);
        }
        Stage(CatalogFile, catalog);
        var doc = project.Document;
        doc.AssetCount = checked(project.Assets.Count + added.Count);
        var header = DataJson.Load<JsonObject>(PathOf(Header));
        header["assetCount"] = doc.AssetCount;
        header["categoryIndexHash"] = doc.CategoryIndexHash;
        header["organizationStatus"] = doc.OrganizationStatus;
        var cg = JsonSerializer.SerializeToNode(doc.CoExtraction!.HostEvidence!.CgCoverage, DataJson.Options);
        header["coExtraction"]!["hostEvidence"]!["cgCoverage"] = cg;
        if (indexes.ContainsKey(Intake))
        {
            var report = DataJson.Load<JsonObject>(PathOf(Intake));
            if (report["hostEvidence"] is JsonObject evidence)
            {
                evidence["cgCoverage"] = cg!.DeepClone();
                Stage(Intake, Json(report));
            }
        }
        Stage(Header, Json(header));
        foreach (var (relative, stamp) in indexes)
        {
            var info = new FileInfo(PathOf(relative));
            if (!info.Exists || stamp.Length != info.Length || stamp.Modified != info.LastWriteTimeUtc)
                throw new IOException("项目在合成期间发生了变更，本批未写入。");
            using var input = File.OpenRead(info.FullName);
            if (stamp.Sha256 != SafeFiles.HashStream(input, token))
                throw new IOException("项目在合成期间发生了变更，本批未写入。");
        }
        token.ThrowIfCancellationRequested();
        io.Check();
        var changes = writes.Select(row =>
        {
            string relative = Path.GetRelativePath(root, row.File).Replace('\\', '/');
            using var input = File.OpenRead(SafeFiles.CheckProjectPath(root, row.Temp));
            return new ProjectCgJournal.Change(relative, row.Backup == null ? null : indexes[relative].Sha256,
                SafeFiles.HashStream(input, token));
        }).ToArray();
        ProjectCgJournal.Start(root, nonce, changes, io, token);
        int published = 0;
        try
        {
            foreach (var (file, temp, backup) in writes)
            {
                SafeFiles.CheckProjectPath(root, file);
                SafeFiles.CheckProjectPath(root, temp);
                if (backup == null) File.Move(temp, file);
                else
                {
                    SafeFiles.CheckProjectPath(root, backup);
                    if (File.Exists(backup)) throw new IOException("事务路径冲突。");
                    File.Replace(temp, file, backup);
                }
                if (ProjectCgJournal.InterruptAfter.Value == ++published)
                    throw new ProjectCgJournal.SimulatedStop();
            }
        }
        catch (Exception ex) when (ex is not ProjectCgJournal.SimulatedStop)
        {
            ProjectCgJournal.Recover(root);
            throw;
        }
        ProjectCgJournal.Recover(root);
        project.Assets.AddRange(added.Select(pair => pair.Asset));
    }

    public void Dispose()
    {
        if (ProjectCgJournal.Pending(root)) return;
        foreach (var (_, temp, _) in writes)
            if (File.Exists(temp)) File.Delete(SafeFiles.CheckProjectPath(root, temp));
    }
}
