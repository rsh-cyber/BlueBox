namespace BlueBox.Core;

internal static class StaticScenarioMigration
{
    internal static void Backfill(ProjectSession project, string profile, TextParsingReport report, CancellationToken token)
    {
        var document = project.Document;
        if (document.StaticScenarioLooseCollected || document.NativeScenarioRevision != 0) return;
        string root = document.SourceRoot;
        if (!Path.IsPathFullyQualified(root) || !Directory.Exists(root))
        {
            report.Pending.Add("旧项目的原目录当前不可读，按现有导出核对脚本。");
            return;
        }
        try
        {
            if ((File.GetAttributes(root) & FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException("原目录为重解析点。");
            var existing = project.Assets.Select(asset => asset.Id).ToHashSet(StaticScenarioFiles.Names);
            bool needsOwner = StaticScenarioFiles.NeedsOwnedSources(profile);
            IEnumerable<string> paths;
            if (needsOwner)
            {
                var entry = new GameScanner().Scan(root, token: token).Candidates.SingleOrDefault(candidate =>
                    ScanInventory.Same(candidate.Root, root) && candidate.CanExtract && StaticScenarioFiles.Profile(candidate) == profile);
                if (entry == null)
                {
                    report.Pending.Add("未在原目录确认同一提取入口，外置脚本待核。");
                    return;
                }
                paths = entry.LooseScenarios;
            }
            else paths = SafeFiles.EnumerateFiles(root);

            var files = paths
                .Select(path => (Path: path, Relative: Path.GetRelativePath(root, path).Replace('\\', '/')))
                .Where(item => StaticScenarioFiles.IsLooseScript(profile, root, item.Relative) && !existing.Contains(item.Relative))
                .OrderBy(item => item.Relative, StaticScenarioFiles.Names).ToArray();
            if (files.Length == 0)
            {
                if (needsOwner) document.StaticScenarioLooseCollected = true;
                return;
            }

            var archives = document.PackageCoverage.Where(row => !row.Temporary && row.DirectoryReadable &&
                    StaticScenarioFiles.IsArchive(profile, row.Format))
                .Select(row => SafeFiles.Child(root, row.Source)).Distinct(StaticScenarioFiles.Names).ToArray();
            if (archives.Length == 0 || archives.Any(path => !document.SourceFingerprints.ContainsKey(path)))
            {
                report.Pending.Add("旧项目缺少可核对的原封包指纹，外置脚本待重新提取。");
                return;
            }
            foreach (string archive in archives)
            {
                ProjectOrganizer.CheckPath(root, archive);
                ExtractionService.Fingerprint(document, archive, token);
            }
            var recovered = new List<AssetRecord>();
            foreach (var item in files)
            {
                token.ThrowIfCancellationRequested();
                if (new FileInfo(item.Path).Length > StaticScenarioContext.MaxScriptBytes)
                {
                    report.Pending.Add(item.Relative + " · 原件太大，外置脚本待重新提取。");
                    continue;
                }
                recovered.Add(StaticScenarioFiles.CopyLooseScript(project, profile, item.Path, token));
            }
            project.Assets.AddRange(recovered);
            ProjectRepository.WriteAssetIndex(project);
            document.StaticScenarioLooseCollected = recovered.Count == files.Length;
        }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException)
        {
            report.Errors.Add("旧项目外置脚本核验失败 · " + error.Message);
        }
    }
}
