using System.Diagnostics;
using System.IO;
using System.Text;
using BlueBox.Core;

internal static class Task039StandParserTests
{
    private const string Header = "layer_type\tname\tleft\ttop\twidth\theight\ttype\topacity\tvisible\tlayer_id\tgroup_layer_id";
    private const string SingleLayer = "0\t素体\t-4\t7\t20\t30\t0\t\t1\t1\n";

    public static void Run(string root, Action<string, Action> test)
    {
        root = Path.Combine(root, "task039-stand", Guid.NewGuid().ToString("N"));
        test("TASK-039 Kirikiri 制表符坐标保留图层 ID、分组与根图层", () =>
        {
            string folder = Folder(root, "table");
            string text = "# character layers\r\n# " + Header + "\r\n" +
                "2\t表情\t\t\t\t\t\t\t1\t8\r\n" +
                "0\t素体\t-3\t5\t20\t30\t0\t\t1\t001\t0\r\n" +
                "0\t微笑\t13\t-7\t8\t11\t0\t128\t0\t002\t8\r\n" +
                "0\t飾り\t16\t7\t4\t3\t0\t400\t1\t3\r\n" +
                "1\tその他\t0\t0\t1\t1\t0\t255\t1\t4\r\n";
            string table = Write(folder, "千夏.txt", text);
            string body = Image(folder, "千夏_001.PNG");
            string mouth = Image(folder, "千夏_002.png");
            Image(folder, "千夏_8.png");

            var set = KirikiriStandParser.Parse(table);
            Require(set is { CharacterName: "千夏", Encoding: KirikiriStandEncoding.Utf8, Layers.Count: 3 } && set.TablePath == table,
                "坐标表路径、角色或图层数量不正确。");
            Require(set.Groups.Select(group => (group.GroupId, group.Name)).SequenceEqual([("0", "未分组 / 根图层"), ("8", "表情")]),
                "组记录或根图层缺失，或者组记录被当成了图像。");
            Require(set.Layers[0] is { Name: "素体", LayerId: "001", GroupId: "0", Left: -3, Top: 5, Width: 20,
                    Height: 30, Opacity: 255, Visible: true, AssetId: null } && set.Layers[0].ImagePath == body,
                "根图层的原始 ID、坐标、尺寸、默认不透明度或同目录图像不正确。");
            Require(set.Layers[1] is { Name: "微笑", LayerId: "002", GroupId: "8", GroupName: "表情", Left: 13, Top: -7,
                    Opacity: 128, Visible: false } && set.Layers[1].ImagePath == mouth,
                "分组、负坐标、不透明度、作者可见标记或图像路径不正确。");
            Require(set.Layers[2] is { Name: "飾り", GroupId: "0", Opacity: 255, ImagePath: null }, "缺省组和不透明度边界不正确。");
        });

        test("TASK-039 Kirikiri 编码自动检测及手动切换使用实际字节", () =>
        {
            string folder = Folder(root, "encoding");
            (string File, Encoding Bytes, KirikiriStandEncoding Encoding, bool Bom)[] cases =
            [
                ("cp932.txt", DataJson.Japanese, KirikiriStandEncoding.ShiftJis, false),
                ("utf8.txt", new UTF8Encoding(true), KirikiriStandEncoding.Utf8, false),
                ("utf8-bom.txt", new UTF8Encoding(true), KirikiriStandEncoding.Utf8, true),
                ("utf16le.txt", Encoding.Unicode, KirikiriStandEncoding.Utf16Le, false),
                ("utf16le-bom.txt", Encoding.Unicode, KirikiriStandEncoding.Utf16Le, true),
            ];
            foreach (var entry in cases)
            {
                string table = Path.Combine(folder, entry.File);
                var bytes = entry.Bytes.GetBytes(SingleLayer);
                File.WriteAllBytes(table, entry.Bom ? [.. entry.Bytes.GetPreamble(), .. bytes] : bytes);
                foreach (var requested in new[] { KirikiriStandEncoding.Auto, entry.Encoding })
                {
                    var parsed = KirikiriStandParser.Parse(table, requested);
                    Require(parsed.Encoding == entry.Encoding && parsed.Layers.Single().Name == "素体", "编码或日文正文错误：" + entry.File);
                }
            }

            string dual = Write(folder, "dual.txt", SingleLayer.Replace("素体", "©", StringComparison.Ordinal));
            string shifted = DataJson.Japanese.GetString(Encoding.UTF8.GetBytes("©"));
            Require(shifted != "©" && KirikiriStandParser.Parse(dual).Layers.Single().Name == "©" &&
                KirikiriStandParser.Parse(dual, KirikiriStandEncoding.ShiftJis).Layers.Single().Name == shifted,
                "手动选择 Shift-JIS 时仍自动选择了 UTF-8。");
            Throws<InvalidDataException>(() => KirikiriStandParser.Parse(Path.Combine(folder, "cp932.txt"), KirikiriStandEncoding.Utf8));
        });

        test("TASK-039 Kirikiri 注释表头支持重新排列且保留同名图层", () =>
        {
            string folder = Folder(root, "header");
            string table = Write(folder, "reordered.txt", "#\tlayer_id\tleft\tname\tlayer_type\ttop\n" +
                "003\t-10\tlayer_type\t0\t-7\n");
            Require(KirikiriStandParser.Parse(table).Layers.Single() is { Name: "layer_type", LayerId: "003", Left: -10, Top: -7 },
                "注释后的列顺序错误，或将图层名误认成表头。");
        });

        test("TASK-039 Kirikiri 标准 JSON 树读取数字和字符串 ID", () =>
        {
            string folder = Folder(root, "json");
            string table = Write(folder, "雪菜.json", """
                {
                  // Groups and layers can be nested inside metadata wrappers.
                  "data": { "layers": [
                    {"layer_type": 2, "layer_id": 12, "name": "表情", "children": [
                      {"layer_type": "0", "layer_id": "001", "group_layer_id": 12, "name": "目", "left": -3, "top": "4"},
                    ]},
                    {"layer_type": 0, "layer_id": 2, "name": "素体", "left": 0, "top": -9, "opacity": 0},
                  ]},
                }
                """);
            string eye = Image(folder, "雪菜_001.png");
            var set = KirikiriStandParser.Parse(table);
            Require(set.Layers is [ { LayerId: "001", GroupId: "12", Left: -3, Top: 4, Opacity: 255 } first,
                    { LayerId: "2", GroupId: "0", Top: -9, Opacity: 0 } ] && first.ImagePath == eye &&
                set.Groups.Any(group => group.GroupId == "12" && group.Name == "表情"),
                "标准 JSON 树中的图层、分组、原始 ID 或显式零不透明度不正确。");
        });

        test("TASK-039 Kirikiri 宽松元数据兼容静态字面量并拒绝可执行表达式", () =>
        {
            string folder = Folder(root, "loose");
            string dump = Write(folder, "春希.json", """
                (const) %[
                  'layers' => (const) [
                    %[ layer_type: 2, name: '衣装', layer_id: 4 ],
                    %[ 'layer_type' => 0, 'name' => '服\u0027上', 'layer_id' => '010',
                        'left' => -9, 'top' => +13, 'opacity' => void, 'group_layer_id' => 4, ],
                  ],
                ];
                """);
            string coat = Image(folder, "春希_010.png");
            var layer = KirikiriStandParser.Parse(dump).Layers.Single();
            Require(layer is { Name: "服'上", LayerId: "010", GroupId: "4", Left: -9, Top: 13, Opacity: 255 } && layer.ImagePath == coat,
                "Kirikiri 常量字典的键、字符串转义、空值或数值不正确。");

            string loose = Write(folder, "loose.json", """
                { layers: [ /* exported */ { layer_type: 0, name: '立ち絵', layer_id: 003, left: -1, top: 2, }, ], }
                """);
            Require(KirikiriStandParser.Parse(loose).Layers.Single() is { LayerId: "003", Name: "立ち絵", GroupId: "0" },
                "宽松对象中的无引号键、单引号值或前导零未处理。");

            string script = Write(folder, "script.json", """
                (const) [ %[ layer_type: 0, name: '素体', layer_id: 1, left: -4, top: 7 ] ];
                callAnything();
                """);
            Throws<InvalidDataException>(() => KirikiriStandParser.Parse(script));
            string expression = Write(folder, "expression.json", "[{ layer_type: 0, name: callAnything(), layer_id: 1 }]");
            Throws<InvalidDataException>(() => KirikiriStandParser.Parse(expression));
        });

        test("TASK-039 Kirikiri 项目图层优先使用解码预览并拒绝歧义", () =>
        {
            string folder = Folder(root, "matching");
            var project = new ProjectSession { Root = folder };
            string table = Write(folder, "raw/夏.txt", Header + "\n" + SingleLayer + "0\t目\t0\t0\t2\t2\t0\t255\t1\t2\n");
            Add(project, "scenario.xp3", "portrait/夏.txt", table);
            string raw = Write(folder, "raw/夏_1.tlg", "原始文件占位");
            string preview = Image(folder, "preview/原名以外.png");
            Add(project, "portrait.xp3", "portrait/夏_1.tlg", raw, preview);
            string remoteRaw = Write(folder, "raw2/夏_1.tlg", "同名包原始文件占位");
            Add(project, "other.xp3", "portrait/夏_1.tlg", remoteRaw, Image(folder, "preview/不相关.png"));
            string sibling = Image(folder, "raw/夏_1.png");
            string eye = Image(folder, "raw/夏_2.png");

            var selected = KirikiriStandParser.Parse(table, project: project);
            Require(selected.Layers[0] is { AssetId: "portrait.xp3/portrait/夏_1.tlg" } && selected.Layers[0].ImagePath == preview &&
                selected.Layers[1].ImagePath == eye && selected.Layers[1].AssetId == null,
                "未优先选择同组已解码预览，或未回退到同目录图像。");
            Require(KirikiriStandParser.Parse(table).Layers[0].ImagePath == sibling, "外部入口应当使用实际同目录文件。");

            string competing = Write(folder, "raw/夏_1.pgd", "另一同目录资源");
            Add(project, "replacement.xp3", "portrait/夏_1.pgd", competing, Image(folder, "preview/歧义.png"));
            Image(folder, "raw/夏_2.webp");
            var ambiguous = KirikiriStandParser.Parse(table, project: project);
            Require(ambiguous.Layers.All(layer => layer.ImagePath == null && layer.AssetId == null), "选中了具有多个候选图像的图层。");
        });

        test("TASK-039 Kirikiri 自动发现按角色排序，仅纳入有匹配图像的项目表", () =>
        {
            string folder = Folder(root, "discovery");
            var project = new ProjectSession { Root = Path.Combine(folder, "project") };
            string tableA = IndexedTable(project, "a/a.txt");
            string tableZ = IndexedTable(project, "z/z.txt");
            Add(project, "duplicate", "a.txt", tableA);
            IndexedTable(project, "整理结果/out.txt");
            IndexedTable(project, "outer/诊断/error.txt");
            IndexedTable(project, "文本/script.txt");
            IndexedTable(project, "none.txt", withImage: false);

            string malformed = Write(project.Root, "false.txt", "0\tnot-a-table\tbad-position\n");
            Add(project, "raw", "false.txt", malformed);
            Image(project.Root, "false_1.png");

            string outside = Write(folder, "outside/outside.txt", SingleLayer);
            Image(folder, "outside/outside_1.png");
            Add(project, "raw", "outside.txt", outside);

            string traversal = Write(project.Root, "traversal.txt", SingleLayer);
            Image(project.Root, "traversal_1.png");
            Add(project, "raw", "traversal.txt", Path.Combine(project.Root, "a", "..", Path.GetFileName(traversal)));

            const int limit = 4 * 1024 * 1024;
            string boundary = Write(project.Root, "m-limit.txt", SingleLayer + new string(' ', limit - Encoding.UTF8.GetByteCount(SingleLayer)));
            Add(project, "forged", "m-limit.txt", Path.Combine(project.Root, "a", "..", Path.GetFileName(boundary)));
            Add(project, "raw", "m-limit.txt", boundary);
            Image(project.Root, "m-limit_1.png");
            string oversized = Write(project.Root, "n-oversized.txt", SingleLayer + new string(' ', limit));
            Add(project, "raw", "n-oversized.txt", oversized);
            Image(project.Root, "n-oversized_1.png");

            var sets = KirikiriStandParser.DiscoverInProject(project);
            Require(sets.Select(set => set.TablePath).SequenceEqual([tableA, boundary, tableZ]),
                "自动发现漏掉有效表或纳入无图像、重复、越界、排除目录或超长的表：" + string.Join(", ", sets.Select(set => set.CharacterName)));

            using var cancelled = new CancellationTokenSource();
            cancelled.Cancel();
            Throws<OperationCanceledException>(() => KirikiriStandParser.DiscoverInProject(project, cancelled.Token));
            Throws<OperationCanceledException>(() => KirikiriStandParser.Parse(tableA, token: cancelled.Token));
        });

        test("TASK-039 Kirikiri 损坏的 JSON 字符串不会中止其他表的项目发现", () =>
        {
            var project = new ProjectSession { Root = Folder(root, "invalid-json") };
            string invalid = Write(project.Root, "invalid.json", """[{"layer_type":0,"layer_id":1,"name":"\ud800"}]""");
            Add(project, "raw", "invalid.json", invalid);
            Image(project.Root, "invalid_1.png");
            string valid = IndexedTable(project, "valid.txt");

            Throws<InvalidDataException>(() => KirikiriStandParser.Parse(invalid));
            Require(KirikiriStandParser.DiscoverInProject(project).Single().TablePath == valid, "损坏的 JSON 影响了有效表的发现。");
        });

        test("TASK-039 Kirikiri 拒绝坐标表和预览路径的目录链接逃逸", () =>
        {
            string folder = Folder(root, "junction");
            var project = new ProjectSession { Root = Path.Combine(folder, "project") };
            string valid = IndexedTable(project, "raw/safe.txt", withImage: false);
            string outside = Path.Combine(folder, "witness");
            Write(outside, "bad.txt", SingleLayer);
            Image(outside, "bad_1.png");
            Image(outside, "safe_1.png");
            string link = Path.Combine(project.Root, "link");
            MakeLink(link, outside);
            try
            {
                string throughLink = Path.Combine(link, "bad.txt");
                Add(project, "raw", "bad.txt", throughLink);
                string raw = Write(project.Root, "raw/safe_1.tlg", "原始文件占位");
                Add(project, "raw", "safe_1.tlg", raw, Path.Combine(link, "safe_1.png"));
                Throws<InvalidDataException>(() => KirikiriStandParser.Parse(throughLink));
                var layer = KirikiriStandParser.Parse(valid, project: project).Layers.Single();
                Require(layer.ImagePath == null && layer.AssetId == null, "图层匹配接受了链接后的预览路径。");
                Require(KirikiriStandParser.DiscoverInProject(project).Count == 0, "项目发现接受了目录链接或逃逸图像。");
            }
            finally { Directory.Delete(link); }
        });
    }

    private static string Folder(string root, string name) => Directory.CreateDirectory(Path.Combine(root, "task039-stand-" + name)).FullName;

    private static string IndexedTable(ProjectSession project, string filename, bool withImage = true)
    {
        string table = Write(project.Root, filename, SingleLayer);
        Add(project, "raw", filename, table);
        if (withImage) Image(Path.GetDirectoryName(table)!, Path.GetFileNameWithoutExtension(table) + "_1.png");
        return table;
    }

    private static void Add(ProjectSession project, string package, string name, string rawPath, string previewPath = "") =>
        project.Assets.Add(new()
        {
            Id = package + "/" + name, Package = package, Name = name, RawPath = rawPath, PreviewPath = previewPath,
            Kind = previewPath.Length == 0 ? "other" : "image"
        });

    private static string Write(string folder, string name, string text)
    {
        string path = Path.GetFullPath(Path.Combine(folder, name));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text, new UTF8Encoding(false));
        return path;
    }

    private static string Image(string folder, string name)
    {
        string path = Path.GetFullPath(Path.Combine(folder, name));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+aLfQAAAAASUVORK5CYII="));
        return path;
    }

    private static void MakeLink(string link, string target)
    {
        if (!OperatingSystem.IsWindows()) { Directory.CreateSymbolicLink(link, target); return; }
        var start = new ProcessStartInfo("powershell.exe") { UseShellExecute = false, CreateNoWindow = true };
        foreach (string argument in new[] { "-NoProfile", "-NonInteractive", "-Command",
            "$ErrorActionPreference='Stop'; New-Item -ItemType Junction -Path $env:BLUEBOX_STAND_TEST_LINK -Target $env:BLUEBOX_STAND_TEST_TARGET | Out-Null" })
            start.ArgumentList.Add(argument);
        start.Environment["BLUEBOX_STAND_TEST_LINK"] = link;
        start.Environment["BLUEBOX_STAND_TEST_TARGET"] = target;
        using var process = Process.Start(start) ?? throw new IOException("无法启动测试链接创建命令。");
        Require(process.WaitForExit(10_000) && process.ExitCode == 0 && (File.GetAttributes(link) & FileAttributes.ReparsePoint) != 0,
            "无法为测试创建目录链接。");
    }

    private static void Throws<TException>(Action action) where TException : Exception
    {
        try { action(); }
        catch (TException) { return; }
        throw new Exception("缺少预期异常 " + typeof(TException).Name);
    }

    private static void Require(bool witness, string message)
    {
        if (!witness) throw new Exception(message);
    }
}
