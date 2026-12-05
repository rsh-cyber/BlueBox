using System.IO;
using System.IO.Compression;
using BlueBox.Core;

internal static class YurisScanBoundaryTests
{
    internal static void Run(string root, Action<string, Action> test)
    {
        test("显式源路径排除在扫描读头前应用且保留其它同名文件", () =>
        {
            string game = CreateGame(root, "源路径排除");
            string excluded = WriteZip(game, "outside/extra.zip", [1, 2, 3]);
            string allowed = WriteZip(game, "patch/extra.zip", [4, 5, 6]);
            using var lockFile = new FileStream(excluded, FileMode.Open, FileAccess.Read, FileShare.None);
            var scan = new GameScanner(null, [Path.GetRelativePath(game, excluded)]).Scan(game);
            var candidate = scan.Candidates.Single(found => found.EngineId == "yuris");
            Require(scan.ExtensionCounts.GetValueOrDefault(".zip") == 2 &&
                candidate.IndependentSources.ContainsKey(allowed) && !candidate.IndependentSources.ContainsKey(excluded) &&
                scan.Notes.Any(note => note.Contains("跳过 1 个源目录条目", StringComparison.Ordinal)),
                "应在扫描读头前排除精确相对路径，保留不同目录中的同名封包。");
        });

        test("YU-RIS 128 字节设置记录不算待识别封包", () =>
        {
            string game = CreateGame(root, "YU-RIS设置记录");
            Write(game, "yscfg.dat", EngineSettings());
            Write(game, "yssfs.dat", new byte[128]);
            AssertSettingsExcluded(game);

            byte[] changed = EngineSettings();
            changed[0x04] = 1;
            changed[0x1C] = 3;
            changed[0x20] = 2;
            changed[0x3C] = 2;
            changed[0x58] = 1;
            Write(game, "yscfg.dat", changed);
            byte[] saveSettings = new byte[128];
            saveSettings[0x54] = 3;
            Write(game, "yssfs.dat", saveSettings);
            AssertSettingsExcluded(game);
        });

        test("YU-RIS 设置文件名、安装根和二进制结构均须吻合", () =>
        {
            string game = CreateGame(root, "YU-RIS设置保留边界");
            byte[] engineSettings = EngineSettings();
            (string Name, byte[] Data)[] uncertain =
            [
                ("yscfg.dat", new byte[128]),
                ("yssfs.dat", new byte[129]),
                ("unrelated.dat", engineSettings),
                ("odd/yscfg.dat", engineSettings),
                ("odd/yssfs.dat", new byte[128])
            ];
            foreach (var (name, data) in uncertain) Write(game, name, data);
            AssertCoverage(game, uncertain.Select(row => row.Name));

            engineSettings[0x1D] = 1;
            byte[] saveSettings = new byte[128];
            saveSettings[0x54] = 4;
            Write(game, "yscfg.dat", engineSettings);
            Write(game, "yssfs.dat", saveSettings);
            AssertCoverage(game, ["yscfg.dat", "yssfs.dat"]);

            engineSettings[0x1D] = 0;
            engineSettings[0x4C] = 1;
            saveSettings[0x54] = 0;
            saveSettings[0x50] = 1;
            Write(game, "yscfg.dat", engineSettings);
            Write(game, "yssfs.dat", saveSettings);
            AssertCoverage(game, ["yscfg.dat", "yssfs.dat"]);

            string unrelated = Path.Combine(root, "非YU-RIS同名记录");
            WriteZip(unrelated, "current.zip", [1, 2, 3]);
            Write(unrelated, "yscfg.dat", EngineSettings());
            Write(unrelated, "yssfs.dat", new byte[128]);
            AssertCoverage(unrelated, ["yscfg.dat", "yssfs.dat"], "catalog-archives");
        });

        test("主扫描排除备份分发文件并保留活动补丁和相似名称资源目录", () =>
        {
            string game = CreateGame(root, "备份分发扫描边界");
            string livePatch = WriteZip(game, "patch/live.zip", [1, 2, 3]);
            string liveResource = WriteZip(game, "备份主题资源/extra.zip", [4, 5, 6]);
            string archived = WriteZip(game, "官方补丁备份/2024/old.zip", [7, 8, 9]);
            Write(game, "原版備份/old.exe", new byte[64]);
            Write(game, "旧パッチバックアップ（旧版）/old.RAR", [1, 2, 3]);
            Write(game, "Old patch backups/old.7z", [1, 2, 3]);

            var scan = new GameScanner().Scan(game);
            var candidate = scan.Candidates.Single(row => row.EngineId == "yuris");
            Require(candidate.IndependentSources.ContainsKey(livePatch) && candidate.IndependentSources.ContainsKey(liveResource),
                "活动补丁或资源目录中的有效 ZIP 被误排除。");
            Require(!candidate.IndependentSources.ContainsKey(archived) && scan.ExtensionCounts.GetValueOrDefault(".zip") == 3 &&
                scan.ExtensionCounts.GetValueOrDefault(".exe") == 1 && !scan.ExtensionCounts.ContainsKey(".rar") &&
                !scan.ExtensionCounts.ContainsKey(".7z"), "备份分发文件仍进入当前游戏扫描。");

            var explicitScan = new GameScanner().Scan(Path.Combine(game, "官方补丁备份"));
            Require(explicitScan.Candidates.Any(row => row.Packages.Contains(archived)), "直接选择的备份目录无法扫描。");
        });

        test("试提取不会从备份 ZIP 和 EXE 搜索内嵌媒体", () =>
        {
            string game = Path.Combine(root, "备份分发试提取边界");
            byte[] wave = Convert.FromHexString("524946462600000057415645666D74201000000001000100401F0000803E00000200100064617461020000000000");
            string live = WriteZip(game, "patch/live.zip", wave);
            WriteZip(game, "patch/Backup/old.zip", wave);
            Write(game, "patch/Backup/old.exe", wave);
            var candidate = new GameCandidate { Root = game, EngineId = "unknown" };
            var found = TrialExtractor.Read(candidate, [], default).ToArray();
            Require(found.Length == 1 && found[0].Source == live, "试提取读入了备份分发文件，或漏掉了活动 ZIP。");
        });

        test("YU-RIS 更新分发中已核对的副本不产生独立游戏候选", () =>
        {
            string scanRoot = Path.Combine(root, "YU-RIS分发副本");
            string game = Path.Combine(scanRoot, "安装目录");
            string active = WriteYpf(game, "pac/story.ypf", 0x1E1);
            byte[] launcher = [0x4D, 0x5A, .. new byte[62]];
            Write(game, "game.exe", launcher);

            const string download = "补丁/vendor_update/vendor_update_for download";
            const string package = "补丁/vendor_update/vendor_update_for package";
            CopyYpfUpdate(game, download, active, launcher);
            Write(game, download + "/readme.txt", [1]);
            CopyYpfUpdate(game, package + "/data", active, launcher);
            Write(game, package + "/readme.txt", [1]);
            Write(game, package + "/Updater.exe", launcher);

            var scan = new GameScanner().Scan(scanRoot);
            var candidate = scan.Candidates.Single(row => row.EngineId == "yuris");
            Require(candidate.Root == game && candidate.Packages.SequenceEqual([active]) &&
                scan.ExtensionCounts.GetValueOrDefault(".ypf") == 1,
                "复制包重复进入安装目录或生成了额外的游戏候选。");

            string distribution = Path.Combine(game, download.Replace('/', Path.DirectorySeparatorChar));
            var direct = new GameScanner().Scan(distribution);
            Require(direct.Candidates.Any(row => row.EngineId == "yuris" &&
                row.Packages.Contains(Path.Combine(distribution, "pac", "story.ypf"))),
                "直接选择更新分发目录时未扫描其中的封包。");
        });

        test("YU-RIS 保留活动覆盖和同长度但内容不同的更新封包", () =>
        {
            string game = Path.Combine(root, "YU-RIS活动覆盖边界");
            byte[] launcher = [0x4D, 0x5A, .. new byte[62]];
            Write(game, "game.exe", launcher);
            string active = WriteYpf(game, "pac/story.ypf", 0x1E1);
            CopyYpfUpdate(game, "patch", active, launcher);
            Write(game, "patch/readme.txt", [1]);
            string live = WriteYpf(game, "补丁/live.ypf", 0x1E1);

            const string different = "补丁/vendor_update/vendor_update_for download";
            string changed = WriteYpf(game, different + "/pac/story.ypf", 0x1EA);
            Write(game, different + "/game.exe", launcher);
            Write(game, different + "/readme.txt", [1]);

            var candidates = new GameScanner().Scan(game).Candidates.Where(row => row.EngineId == "yuris").ToArray();
            var installed = candidates.Single(row => row.Root == game);
            Require(installed.Packages.Contains(active) && installed.Packages.Contains(live) &&
                installed.Packages.Contains(Path.Combine(game, "patch", "pac", "story.ypf")),
                "活动覆盖目录中的有效封包被误排除。");
            Require(candidates.Any(row => row.Packages.Contains(changed)), "只按文件名和长度丢弃了内容不同的封包。");
        });

        test("YU-RIS 扫描将 MPEG-PS 的 YPF 同根来源记录为单条目媒体", () =>
        {
            string game = CreateGame(root, "YU-RIS伪扩展名视频");
            byte[] mpegOne = Convert.FromHexString("000001BA2100010003807ABB000001BB000C807ABB06E1FFE0E102C0C0200000000001B9");
            byte[] mpegTwo = Convert.FromHexString("000001BA4400040005D30145BBF8000001BB000C80A2DD04E17FE0E193C0C020000001B9");
            Write(game, "pac/intro.ypf", mpegOne);
            Write(game, "patch/ending.ypf", mpegTwo);
            var candidate = new GameScanner().Scan(game).Candidates.Single(row => row.EngineId == "yuris");
            var movies = candidate.PackageCoverage.Where(row => row.Format == "MPEG-PS").ToArray();
            Require(movies.Length == 2 && movies.All(row => row.DirectoryReadable && row.DirectoryEntries == 1 &&
                row.ContentEntries == 1 && candidate.Packages.Contains(Path.Combine(game, row.Source))) &&
                movies.Select(row => row.Source.Replace('\\', '/')).ToHashSet().SetEquals(["pac/intro.ypf", "patch/ending.ypf"]),
                "同根伪扩展名视频缺少独立的一条资源覆盖记录。");

            string movieOnly = Path.Combine(root, "MPEG-PS不确认引擎");
            Write(movieOnly, "intro.ypf", mpegOne);
            var isolated = new GameScanner().Scan(movieOnly).Candidates.Single(row => row.EngineId == "yuris");
            Require(!isolated.CanExtract && isolated.Confidence == "probable" && isolated.PackageCoverage.Count == 0,
                "只有 MPEG-PS 包头的目录被误报为已确认 YU-RIS 项目。");
        });

        test("YU-RIS 含独立覆盖的更新分发保留自己的资源归属", () =>
        {
            string game = Path.Combine(root, "YU-RIS更新子目录归属");
            byte[] launcher = [0x4D, 0x5A, .. new byte[62]];
            Write(game, "game.exe", launcher);
            string active = WriteYpf(game, "pac/story.ypf", 0x1E1);
            const string delivery = "补丁/vendor_update/vendor_update_for download";
            CopyYpfUpdate(game, delivery, active, launcher);
            Write(game, delivery + "/readme.txt", [1]);
            string overlay = WriteYpf(game, delivery + "/patch/overlay.ypf", 0x1EA);
            string distributionRoot = Path.GetFullPath(delivery, game);
            var candidates = new GameScanner().Scan(game).Candidates.Where(row => row.EngineId == "yuris").ToArray();
            Require(candidates.Single(row => row.Root == game).Packages.SequenceEqual([active]) &&
                candidates.Any(row => row.Root == distributionRoot && row.Packages.Contains(overlay)),
                "删掉更新分发入口后，未应用的覆盖包被归到安装根目录。");
        });
    }

    private static string CreateGame(string root, string name)
    {
        string game = Path.Combine(root, name);
        YpfTests.WriteArchive(game, 0x1E1, YpfTests.Script);
        Write(game, "game.exe", new byte[64]);
        WriteZip(game, "current.zip", [1, 2, 3]);
        return game;
    }

    private static void AssertSettingsExcluded(string game)
    {
        var candidate = new GameScanner().Scan(game).Candidates.Single(row => row.EngineId == "yuris");
        Require(candidate.IndependentSources.Count > 0 && candidate.PackageCoverage.All(row =>
            row.Source is not ("yscfg.dat" or "yssfs.dat")), "已核验的 YU-RIS 设置记录仍在封包覆盖清单中。");
    }

    private static void AssertCoverage(string game, IEnumerable<string> files, string engine = "yuris")
    {
        var candidate = new GameScanner().Scan(game).Candidates.Single(row => row.EngineId == engine);
        var unknown = candidate.PackageCoverage.Where(row => row.Format == "待识别封包")
            .Select(row => row.Source.Replace('\\', '/')).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (string name in files)
            Require(unknown.Contains(name), $"来源 {name} 缺少设置文件证据，应保留待识别封包记录。");
    }

    private static byte[] EngineSettings()
    {
        byte[] data = new byte[128];
        foreach (int offset in new[] { 0x00, 0x08, 0x0C, 0x10, 0x20, 0x2C, 0x38, 0x48 }) data[offset] = 1;
        data[0x40] = data[0x44] = 2;
        return data;
    }

    private static string WriteYpf(string root, string relative, uint version)
    {
        string target = Path.GetFullPath(relative, root);
        string directory = Path.GetDirectoryName(target)!;
        File.Move(YpfTests.WriteArchive(directory, version, YpfTests.Script), target);
        return target;
    }

    private static void CopyYpfUpdate(string root, string relative, string active, byte[] launcher)
    {
        Write(root, relative + "/game.exe", launcher);
        Write(root, relative + "/pac/story.ypf", File.ReadAllBytes(active));
    }

    private static void Write(string root, string relative, byte[] data)
    {
        string path = Path.GetFullPath(relative, root);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, data);
    }

    private static string WriteZip(string root, string relative, byte[] data)
    {
        string path = Path.GetFullPath(relative, root);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using var archive = new ZipArchive(File.Create(path), ZipArchiveMode.Create);
        using var entry = archive.CreateEntry("payload.bin").Open();
        entry.Write(data);
        return path;
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new Exception(message);
    }
}
