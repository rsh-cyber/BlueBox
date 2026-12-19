using System.IO;
using BlueBox.Core;
using BlueBox.Desktop;
using static Task029CliTests;

internal static partial class TopicCIntakeCommitTests
{
    private static void CgSelection(string work)
    {
        string root = SeedCgFixture(work, false, defer: true);
        var before = CgFiles(root);
        var menu = ProjectCgResumeService.Inspect(root).PendingSelection!;
        var pair = menu.Choices().Single(p => p.CgListPath == "other/cglist.csv");
        Require(menu.VersionConflict && pair.MatchedTags == 2 && menu.Choices().Count() == 2,
            "Lost the second list sharing one diff map.");
        RequireThrows(() => ProjectCgResumeService.Resume(root));
        RequireThrows(() => ProjectCgResumeService.Resume(root, catalogChoice: pair with { DiffMapPath = "../outside.csv" }));
        Require(before.SequenceEqual(CgFiles(root)), "No choice or a foreign path changed the project.");
        var selected = ProjectCgResumeService.Resume(root, "priority1", 1, false, catalogChoice: pair);
        var evidence = ProjectRepository.Open(root).Document.CoExtraction!.HostEvidence!.CgCoverage!;
        Require(selected.Added == 1 && evidence.PendingSelection == null &&
            evidence.Catalogs.Single().CgListPath == pair.CgListPath && evidence.ResumeCatalogSha256?.Length == 64 &&
            ProjectCgResumeService.Resume(root, "first") is { Added: 1 },
            "Explicit selection did not become the durable project queue.");
    }

    private static void CgRoles(string work, string root, string portable)
    {
        Require(ProjectCgResumeService.Resume(root, "priority1").Added == 1, "Missing resumed image.");
        var host = ProjectRepository.Open(root).Assets.Single(a => a.CgImageProof is { Resumed: false });
        string patch = Area(work);
        const string relative = "composed/foreign.png";
        Directory.CreateDirectory(Path.Combine(patch, "composed"));
        File.Copy(host.RawPath, Path.Combine(patch, relative));
        DataJson.Save(Path.Combine(patch, "patch-manifest.json"), new
        {
            schemaVersion = 1, addAssets = new[] { new
            {
                path = relative, package = host.Package, sourcePackage = host.Package, sourceKind = "derived",
                evidence = host.ExternalClassification!.Evidence
            } }
        });
        var change = CoExtractionPatchService.Patch(root, patch, portable);
        void Check(bool foreign)
        {
            var session = ProjectRepository.Open(root);
            _ = new ProjectBrowseView(session, default);
            var first = session.Assets.Single(a => a.Id == host.Id);
            var resumed = session.Assets.Single(a => a.CgImageProof is { Resumed: true });
            var external = session.Assets.SingleOrDefault(a => a.Name == relative);
            Require(first.BrowseCategory == "CG" && first.CategoryEvidence.Contains("宿主核验") &&
                resumed.BrowseCategory == "CG" && resumed.CategoryEvidence.Contains("项目内续合") &&
                (foreign ? external != null && external.Sha256 == first.Sha256 &&
                    external.CategoryEvidence.Contains("缺少可核对") && !external.CategoryEvidence.Contains("宿主核验") :
                    external == null), "Classification inherited the wrong proof.");
        }
        Check(true);
        CoExtractionPatchService.Rollback(root, change.SnapshotId, portable);
        Check(false);
    }
}
