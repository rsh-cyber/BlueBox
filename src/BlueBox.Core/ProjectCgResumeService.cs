using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace BlueBox.Core;

public sealed record CgResumeInfo(int Completed, int Remaining, long EstimatedBytes, long FreeBytes)
{
    public CoHxCatalogPreview? PendingSelection { get; init; }
}
public sealed record CgResumeProgress(int Completed, int Remaining, int BatchCompleted, int BatchTotal,
    int Reused, int Added, long AddedBytes, bool Verifying = false);
public sealed record CgResumeResult(int Added, int Reused, int Completed, int Remaining, long AddedBytes, string Status);

/// <summary>Operates exclusively on a host-published library. Never opens the game or the task staging area.</summary>
public static class ProjectCgResumeService
{
    internal const string CatalogFile = "诊断/cg-resume-catalog.json";
    internal static readonly AsyncLocal<Func<string, CoCommitIo.Volume>?> VolumeProbe = new();

    internal static string Digest(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes));

    internal static string Local(string root, string relative) =>
        SafeFiles.CheckProjectPath(root, SafeFiles.Child(root, relative));

    private static (ProjectDocument Document, CoCgCoverage Coverage) Header(string root, string? expectedId)
    {
        ProjectMutationGate.VerifyNoPendingTransaction(root);
        var doc = ProjectMutationGate.ReadCurrent(root);
        if (doc is not { Imported: false, ProjectId.Length: > 0, CoExtraction: { Origin: "ingest",
            IntakeVerification: "host-verified", Provenance: { Agent: "BlueBox", Tool: "C-07", Note: "Host verified" },
            HostEvidence.CgCoverage: { } coverage } } || expectedId != null && expectedId != doc.ProjectId ||
            coverage.UniqueImages < 0 || coverage.RemainingPlans < 0)
            throw new InvalidDataException("当前项目缺少宿主核验的 CG 来源，或项目已被替换。请重新打开原项目。");
        return (doc, coverage);
    }

    // Check the sidecar commitment before advertising a queue. Resume revalidates its sources and ordered stacks.
    public static CgResumeInfo Inspect(string projectRoot, CancellationToken token = default)
    {
        string root = AgentPaths.Input(projectRoot, true);
        using var gate = ProjectMutationGate.Enter(root, token);
        var (doc, coverage) = Header(root, null);
        var catalog = Stored(root, coverage);
        if (coverage.RemainingPlans > 0 && catalog == null && doc.CoExtraction!.Patches.Count != 0)
            throw new InvalidDataException("补丁项目缺少可验证的 CG 续合目录。");
        long free = VolumeProbe.Value?.Invoke(root).Free ?? new DriveInfo(Path.GetPathRoot(root)!).AvailableFreeSpace;
        // Generating each image also materializes its organized copy.
        long payload = coverage.EstimatedRemainingBytes ?? coverage.RemainingPlans * (4L << 20);
        return new(coverage.UniqueImages, coverage.RemainingPlans, checked(2 * payload), free)
            { PendingSelection = coverage.PendingSelection };
    }

    internal static void PersistInitial(ProjectSession project, CoCommitBatch batch, CancellationToken token)
    {
        var io = CoCommitIo.Current;
        var coverage = batch.CgCoverage!;
        // Older receipts can contain summary-only coverage without an authenticated CSV.
        // Keep their diagnostics, but never turn that into a resumable plan.
        var active = coverage.Catalogs.LastOrDefault(c => !c.SingleOnly && c.DiffMapPath != null);
        if (active?.DiffMapSha256 is not { Length: 64 } ||
            active.CgListPath != null && active.CgListSha256 is not { Length: 64 }) return;
        io?.Phase("cg-catalog", 1);
        var catalog = ProjectCgResumePlanner.Build(project, batch, null, token, (current, total) =>
        {
            if (current == 0) io?.AddItems(total);
            else io?.Advance();
        });
        if (catalog != null)
        {
            byte[] data = Encode(project, coverage, catalog, 0);
            io?.ReserveExtra(data.LongLength);
            using var output = new FileStream(Local(project.Root, CatalogFile), FileMode.CreateNew, FileAccess.Write);
            output.Write(data);
            io?.Copied(data.Length);
        }
        io?.Advance();
    }

    private static byte[] Encode(ProjectSession project, CoCgCoverage origin, ProjectCgResumeCatalog catalog, int added)
    {
        byte[] data = JsonSerializer.SerializeToUtf8Bytes(catalog, DataJson.Options);
        if (data.Length > 64 << 20) throw new InvalidDataException("CG 续合目录超出大小限制。");
        var co = project.Document.CoExtraction!;
        var catalogs = origin.Catalogs.ToArray();
        int remaining = catalog.Plans.Count(p => p.OutputAssetId == null);
        int index = Array.FindLastIndex(catalogs, item => !item.SingleOnly && item.CatalogSha256 == catalog.CatalogSha256);
        if (index < 0) throw new InvalidDataException("缺少对应的宿主目录记录。");
        catalogs[index] = catalogs[index] with { RemainingPlans = remaining };
        co.HostEvidence = co.HostEvidence! with
        {
            CgCoverage = origin with
            {
                UniqueImages = checked(origin.UniqueImages + added), RemainingPlans = remaining, Catalogs = catalogs,
                ResumeCatalogSha256 = Digest(data),
                EstimatedRemainingBytes = catalog.Plans.Where(p => p.OutputAssetId == null).Sum(p => p.EstimatedBytes)
            }
        };
        return data;
    }

    internal static ProjectCgResumeCatalog? Stored(string root, CoCgCoverage coverage)
    {
        string file = Local(root, CatalogFile);
        if (!File.Exists(file) && coverage.ResumeCatalogSha256 == null) return null;
        if (coverage.ResumeCatalogSha256 == null || !File.Exists(file) || new FileInfo(file).Length > 64 << 20)
            throw new InvalidDataException("项目续合目录缺失或异常。");
        byte[] data = File.ReadAllBytes(file);
        if (Digest(data) != coverage.ResumeCatalogSha256) throw new InvalidDataException("CG 续合目录摘要不符。");
        return JsonSerializer.Deserialize<ProjectCgResumeCatalog>(data, DataJson.Options)
            ?? throw new InvalidDataException("CG 续合目录损坏。");
    }

    public static CgResumeResult Resume(string projectRoot, string? tagFilter = null, int maxImages = 16,
        bool autoContinue = true, IProgress<CgResumeProgress>? progress = null, CancellationToken token = default,
        string? expectedProjectId = null, CoHxCatalogPair? catalogChoice = null)
    {
        if (maxImages <= 0) throw new ArgumentOutOfRangeException(nameof(maxImages));
        int completed = 0, remaining = 0, reused = 0, added = 0;
        long bytes = 0;
        CgResumeResult Result(string status) => new(added, reused, completed, remaining, bytes, status);
        void Report(int current, int total) => progress?.Report(new(completed, remaining, current, total, reused, added, bytes));
        try
        {
            string root = AgentPaths.Input(projectRoot, true);
            using var gate = ProjectMutationGate.Enter(root, token);
            var (doc, coverage) = Header(root, expectedProjectId);
            completed = coverage.UniqueImages;
            remaining = coverage.RemainingPlans;
            if ((remaining > 0 || coverage.PendingSelection != null) && (VolumeProbe.Value?.Invoke(root).Free ??
                new DriveInfo(Path.GetPathRoot(root)!).AvailableFreeSpace) <= CoCommitIo.DefaultFloor)
                return Result("disk-space-low");
            var project = new ProjectSession { Document = doc, Root = root,
                Assets = ProjectMutationGate.ReadAssetIndex(root, token) ?? throw new InvalidDataException("项目资源索引缺失。") };
            var assets = new Dictionary<string, AssetRecord>(StringComparer.OrdinalIgnoreCase);
            foreach (var asset in project.Assets)
                if (!assets.TryAdd(asset.Id, asset)) throw new InvalidDataException("项目资产 ID 重复。");
            if (doc.AssetCount != assets.Count) throw new InvalidDataException("项目资源数与清单不一致。");

            var stored = Stored(root, coverage);
            if (stored != null) stored = ProjectCgPatch.Overlay(stored, doc.CoExtraction!.HostEvidence!.CgPatchOutputs);
            var selection = ProjectCgSelection.Select(project, coverage, catalogChoice);
            var catalog = ProjectCgResumePlanner.Build(project, selection, stored, token,
                (i, n) => progress?.Report(new(completed, remaining, i, n, 0, 0, 0, Verifying: true)))
                ?? throw new InvalidDataException("缺少可复核的项目内 CG 目录或容器。");
            string filter = tagFilter?.Trim() ?? "";
            bool Matches(string name) => name.StartsWith(filter, StringComparison.OrdinalIgnoreCase);
            var selected = catalog.Plans.Where(p => Matches(p.Tag) ||
                p.EquivalentPlans?.Any(a => Matches(a.Tag)) == true).ToArray();
            reused = selected.Count(p => p.OutputAssetId != null);
            remaining = catalog.Plans.Count(p => p.OutputAssetId == null);
            var pending = selected.Where(p => p.OutputAssetId == null).ToArray();
            Report(0, 0);
            foreach (var page in pending.Chunk(Math.Min(maxImages, 64)))
            {
                token.ThrowIfCancellationRequested();
                ProjectMutationGate.VerifyCurrent(project);
                var before = selection?.CgCoverage ?? doc.CoExtraction!.HostEvidence!.CgCoverage!;
                selection = null;
                using var io = new CoCommitIo(root, root, VolumeProbe.Value);
                using var tx = new ProjectCgWriteBatch(project, io, token);
                tx.Plan(page);
                int done = 0;
                long pageBytes = 0;
                Report(0, page.Length);
                var outputs = new Dictionary<ProjectCgResumePlan, AssetRecord>();
                foreach (var group in page.GroupBy(p => p.ContainerAssetId))
                {
                    using var renderer = ProjectCgResumePlanner.OpenRenderer(project, group.First(), token);
                    foreach (var plan in group)
                    {
                        token.ThrowIfCancellationRequested();
                        var png = renderer.Render(plan, token);
                        var asset = CreateImage(root, plan, assets[plan.ContainerAssetId], png);
                        if (!assets.TryAdd(asset.Id, asset)) throw new InvalidDataException("CG 资产 ID 已占用。");
                        tx.Image(asset, png);
                        pageBytes += png.Length;
                        outputs.Add(plan, asset);
                        Report(++done, page.Length);
                    }
                }
                catalog = catalog with
                {
                    Plans = catalog.Plans.Select(p => outputs.TryGetValue(p, out var a)
                        ? p with { OutputAssetId = a.Id, OutputSha256 = a.Sha256 } : p).ToArray()
                };
                byte[] encoded = Encode(project, before, catalog, page.Length);
                tx.Publish(encoded);
                var after = doc.CoExtraction!.HostEvidence!.CgCoverage!;
                completed = after.UniqueImages;
                remaining = after.RemainingPlans;
                added += page.Length;
                bytes += pageBytes;
                Report(page.Length, page.Length);
                if (!autoContinue) break;
            }
            return Result(added == pending.Length ? "completed" : "partial");
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { return Result("cancelled"); }
        catch (IOException e) when (e is CoCommitIo.SpaceLow || (e.HResult & 0xffff) is 39 or 112)
        {
            return Result("disk-space-low");
        }
    }

    private static AssetRecord CreateImage(string root, ProjectCgResumePlan plan, AssetRecord source, byte[] png)
    {
        string key = Digest(Encoding.UTF8.GetBytes($"{plan.ContainerSha256}/{string.Join(",", plan.OrderedLayerIds)}/{plan.RenderVersion}"));
        // A layer label is not a path. Preserve it in the catalog even when Windows cannot use it as a leaf.
        string leaf = "cg_" + key[..20] + ".png";
        if (plan.Tag.Length is > 0 and <= 100 && !plan.Tag.Contains('/') && !plan.Tag.Contains('\\'))
        {
            try { leaf = Path.GetFileName(SafeFiles.Child(root, plan.Tag + ".png")); }
            catch (InvalidDataException) { }
        }
        string id = $"composed/resume_{key[..20]}/{leaf}";
        string file = Local(root, "资源/" + id);
        string hash = Digest(png);
        var asset = new AssetRecord
        {
            Id = id, Name = id, OriginalName = id, Kind = "image", ExternalMediaFormat = "png",
            MediaInspected = true, MediaExtension = ".png", Category = "CG", BrowseCategory = "CG",
            CategoryEvidence = "项目内续合 · 已核验有序图层", State = "项目内续合已核验",
            RawPath = file, PreviewPath = file, Width = plan.Width, Height = plan.Height,
            StoredSize = png.Length, DecodedSize = png.Length, PreviewByteLength = png.Length,
            Sha256 = hash, PreviewSha256 = hash, Package = plan.Package,
            SourceBinding = new(plan.Package, source.SourceBinding!.SourceSha256, "derived", source.SourceBinding.Tool),
            ExternalClassification = new("CG", null, "project-cg-resume sha256=" + hash)
        };
        asset.CgImageProof = ProjectCgImageProof.Create(asset, source, plan.OrderedLayerIds, resumed: true);
        return asset;
    }
}
