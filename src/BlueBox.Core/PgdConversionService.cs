using System.Text;
using System.Text.Json;

namespace BlueBox.Core;

public sealed class PgdConversionEntry
{
    public string Id { get; set; } = "";
    public string Codec { get; set; } = "pgd-v1";
    public string SourceSha256 { get; set; } = "";
    public string DependencyId { get; set; } = "";
    public string DependencySha256 { get; set; } = "";
    public string PngSha256 { get; set; } = "";
    public string Variant { get; set; } = "";
    public int Width { get; set; }
    public int Height { get; set; }
    public bool Success { get; set; }
    public string Error { get; set; } = "";
}
public sealed class PgdConversionReport
{
    public int Total { get; set; }
    public int Converted { get; set; }
    public int Reused { get; set; }
    public int Failed { get; set; }
    public bool Cancelled { get; set; }
    public string Status { get; set; } = "";
}

public static class PgdConversionService
{
    public static PgdConversionReport Run(ProjectSession project, IProgress<WorkProgress>? progress = null, CancellationToken token = default)
    {
        if (project.Document.Imported) throw new InvalidOperationException("已有导入结果为只读，请使用蓝匣原生项目。");
        using var mutation = ProjectMutationGate.Enter(project.Root, token);
        ProjectMutationGate.VerifyCurrent(project);
        var assets = project.Assets.Where(a => a.Kind == "image" && a.Name.EndsWith(".pgd", StringComparison.OrdinalIgnoreCase)).ToList();
        var report = new PgdConversionReport { Total = assets.Count };
        if (assets.Count == 0)
        {
            report.Status = project.Document.Engine=="Valkyria / ODN" ? ValkyriaImage.Status(project) : (project.Document.Engine==FvpArchive.Engine || project.Assets.Any(a=>a.Name.EndsWith(".hzcframe",StringComparison.OrdinalIgnoreCase))) ? HzcImage.Status(project) : project.Document.Engine==BurikoArchive.Engine ? $"BGI 图像可预览 {project.Assets.Count(a=>a.Kind=="image" && a.CanPreview):N0} / {project.Assets.Count(a=>a.Kind=="image"):N0}" : "本项目没有 PGD 文件"; project.Document.ImageConversionStatus = report.Status;
            DataJson.Save(project.ProjectFile, project.Document); return report;
        }
        var diagnostics = Path.Combine(project.Root, "诊断");
        ProjectOrganizer.CheckPath(project.Root, diagnostics);
        Directory.CreateDirectory(diagnostics);
        var lockPath = Path.Combine(diagnostics, ".pgd.lock");
        ProjectOrganizer.CheckPath(project.Root, lockPath);
        using var conversionLock = new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.DeleteOnClose);
        var checkpoint = Path.Combine(diagnostics, "PGD转换记录.jsonl");
        ProjectOrganizer.CheckPath(project.Root, checkpoint);
        var old = new Dictionary<string, PgdConversionEntry>(StringComparer.OrdinalIgnoreCase);
        if (File.Exists(checkpoint))
        {
            var rows = File.ReadAllLines(checkpoint);
            for (var i = 0; i < rows.Length; i++)
            {
                if (string.IsNullOrWhiteSpace(rows[i])) continue;
                try { var row = JsonSerializer.Deserialize<PgdConversionEntry>(rows[i], DataJson.Options);
                    if (row != null) old[row.Id] = row; }
                catch (JsonException) when (i == rows.Length - 1) { }
            }
        }
        var images = new PgdImageSet(project, token);
        var byId = project.Assets.ToDictionary(a => a.Id, StringComparer.OrdinalIgnoreCase);
        string staging = checkpoint + "." + Guid.NewGuid().ToString("N") + ".part";
        using var checkpointStream = new FileStream(staging, FileMode.CreateNew, FileAccess.Write, FileShare.Read | FileShare.Delete);
        using var writer = new StreamWriter(checkpointStream, new UTF8Encoding(false));
        try
        {
            foreach (var row in old.Values) writer.WriteLine(JsonSerializer.Serialize(row, DataJson.LineOptions));
            writer.Flush();
            File.Move(staging, checkpoint, overwrite: true);
        }
        catch
        {
            writer.Dispose();
            File.Delete(staging);
            throw;
        }
        try
        {
            foreach (var asset in assets)
            {
                token.ThrowIfCancellationRequested();
                var row = new PgdConversionEntry { Id = asset.Id, SourceSha256 = asset.Sha256 };
                try
                {
                    var image = images.Decode(asset);
                    var target = SafeFiles.Child(project.Root, Path.Combine("PNG", asset.Package, Path.ChangeExtension(asset.Name, ".png")));
                    ProjectOrganizer.CheckPath(project.Root, target);
                    row.Variant = image.Variant; row.Width = image.Width; row.Height = image.Height;
                    if (images.Dependencies.TryGetValue(asset.Id, out var dependency))
                    {
                        row.DependencyId = dependency; row.DependencySha256 = byId[dependency].Sha256;
                        asset.DependencyAssetId = dependency;
                    }
                    if (old.TryGetValue(asset.Id, out var previous) && previous.Success && previous.Codec == row.Codec &&
                        previous.SourceSha256 == row.SourceSha256 && previous.DependencyId == row.DependencyId &&
                        previous.DependencySha256 == row.DependencySha256 && File.Exists(target))
                    {
                        if (SafeFiles.HashFile(target) != previous.PngSha256) throw new IOException("PNG 已被修改，已保留且不会覆盖：" + target);
                        row.PngSha256 = previous.PngSha256; report.Reused++;
                    }
                    else row.PngSha256 = SafeFiles.WriteNew(target, PgdPng.Encode(image, token));
                    row.Success = true; asset.PreviewPath = target; asset.PreviewSha256 = row.PngSha256;
                    asset.PreviewByteLength = new FileInfo(target).Length;
                    asset.Width = image.Width; asset.Height = image.Height;
                    asset.OffsetX = image.OffsetX; asset.OffsetY = image.OffsetY;
                    asset.ImageVariant = image.Variant; asset.Error = "";
                    asset.State = image.Variant == "PGD3" ? "PGD3 差分已还原为 PNG" : image.Variant + " 已转为 PNG";
                    report.Converted++;
                }
                catch (Exception ex) when (ex is IOException or InvalidDataException or NotSupportedException or ArgumentException or OverflowException or InvalidOperationException)
                {
                    row.Error = ex.Message; asset.Error = ex.Message; asset.State = "PGD 原文件保留，PNG 转换未完成"; report.Failed++;
                }
                writer.WriteLine(JsonSerializer.Serialize(row, DataJson.LineOptions)); writer.Flush(); old[asset.Id] = row;
                var done = report.Converted + report.Failed;
                if (done == 1 || done % 10 == 0 || done == report.Total)
                    progress?.Report(new() { Stage = "PGD 自动转 PNG", Message = asset.Name + " · 成功 " + report.Converted + " · 未完成 " + report.Failed,
                        Current = done, Total = report.Total });
            }
            report.Status = "PGD 转 PNG：" + report.Converted.ToString("N0") + " / " + report.Total.ToString("N0") +
                (report.Failed > 0 ? "，" + report.Failed.ToString("N0") + " 项未完成" : "，全部成功");
            if (project.Document.Status.Contains("PGD图片转换", StringComparison.Ordinal))
                project.Document.Status = "提取完成，部分能力待支持";
        }
        catch (OperationCanceledException)
        {
            report.Cancelled = true; report.Status = "PGD 转 PNG 已暂停：" + report.Converted + " / " + report.Total;
            project.Document.Status = "已暂停，PGD图片转换未完成，可继续"; throw;
        }
        finally
        {
            writer.Flush();
            project.Document.AppVersion = AppUpdateService.CurrentVersion;
            project.Document.ImageConversionStatus = report.Status; project.Document.PgdConverted = report.Converted;
            project.Document.PgdFailed = report.Failed;
            project.Document.Notes.RemoveAll(n => n.StartsWith("PGD 原文件、差分与基底名称已保留；本版尚未实现 PGD", StringComparison.Ordinal) ||
                n.StartsWith("PGD 转 PNG：", StringComparison.Ordinal));
            project.Document.Notes.Add(report.Status + "。原始 PGD 保留；PNG 位于本项目 PNG 目录。");
            ProjectRepository.WriteAssetIndex(project);
            ResourceGroups.Apply(project);
            if(!ResourceGroups.WriteIndex(project))project.Document.Notes.Add("分类索引.json 已有编辑，保留原文件。");
            DataJson.Save(Path.Combine(diagnostics, "PGD转换报告.json"), report);
            DataJson.Save(project.ProjectFile, project.Document);
        }
        return report;
    }
}
