using System.Buffers.Binary;
using System.IO;
using System.IO.Compression;
using System.Text;
using BlueBox.Core;

internal static class Task039bStandPresetTests
{
    public static void Run(string root, Action<string, Action> test)
    {
        root = Path.Combine(root, "task039b-companions", Guid.NewGuid().ToString("N"));
        test("TASK-039B Kirikiri TextStream 三种模式可读入文本坐标表和 JSON 坐标表", () =>
        {
            const string tabular = "0\t目\t-4\t7\t20\t30\t0\t255\t1\t1\n";
            const string json = """[{"layer_type":0,"layer_id":1,"name":"目","left":-4,"top":7}]""";
            for (byte mode = 0; mode <= 2; mode++)
            {
                foreach ((string extension, string body) in new[] { ("txt", tabular), ("json", json) })
                {
                    string path = Write(root, $"text-mode-{mode}.{extension}", EncodeTextStream(body, mode));
                    var set = KirikiriStandParser.Parse(path);
                    Require(set.Encoding == KirikiriStandEncoding.Utf16Le &&
                        set.Layers.Single() is { LayerId: "1", Name: "目", Left: -4, Top: 7 },
                        $"TextStream {mode} 的 .{extension} 表未正确还原。");
                }
            }
        });

        test("TASK-039B Kirikiri TextStream 拒绝未知模式、奇数字节和越界压缩长度", () =>
        {
            byte[] unknownMode = [0xfe, 0xfe, 3, 0xff, 0xfe];
            byte[] oddLength = [0xfe, 0xfe, 1, 0xff, 0xfe, 0x24];
            byte[] oversized = EncodeTextStream("tiny", 2);
            BinaryPrimitives.WriteInt64LittleEndian(oversized.AsSpan(13), 4 * 1024 * 1024 + 2);
            byte[] excessOutput = EncodeTextStream("twice", 2);
            BinaryPrimitives.WriteInt64LittleEndian(excessOutput.AsSpan(13), 2);
            foreach (byte[] bytes in new[] { unknownMode, oddLength, oversized, excessOutput })
                Throws<InvalidDataException>(() => KirikiriStandParser.Parse(Write(root, "invalid-text.txt", bytes)));
        });

        test("TASK-039B Kirikiri 按原名或尺寸后缀查找伴随文件并还原服装及表情", () =>
        {
            string projectRoot = Path.Combine(root, "presets");
            string table = PresetTable(projectRoot, "fgimage.xp3/原文件夹/tatr01_l.txt");
            Write(projectRoot, "fgimage.xp3/原文件夹/tatr01_l.sinfo", Encoding.UTF8.GetBytes("口/口1\n"));
            Write(projectRoot, "fgimage.xp3/tatr01.sinfo", EncodeTextStream("""
                dress broken base 私服/不存在
                dress broken diff p1 私服/手1
                dress d1 base 私服/シャツ
                dress d1 diff p1 私服/手1
                dress d1 diff p2 私服/手2
                dress d2 diff p1 水着/水着
                facegroup 顔/目
                facegroup 口
                facegroup 頬
                facegroup 飾り
                facegroup 足
                fgname 眼A 顔/目/目1
                fgname 眼B 目2
                fgname 口A 口/口1
                fgname 頬0 dummy
                fgname 飾り1 飾り/飾り1
                fgalias f1 眼A 口A 頬0
                fgalias f2 眼B 口A 飾り1
                """, 2));
            Write(projectRoot, "fgimage.xp3/アトリ.stand", EncodeTextStream("""
                [%["filename"=>"unrelated","leveloffset"=>[[void,-260]]],
                 %["filename"=>"tatr01","xoffset"=>0]]
                """, 1));

            var project = new ProjectSession { Root = projectRoot };
            project.Assets.Add(new() { Name = "原文件夹/tatr01_l.txt", Package = "fgimage.xp3", RawPath = table });
            var set = KirikiriStandParser.DiscoverInProject(project).Single();
            Require(set is { CharacterName: "tatr01_l", CharacterDisplayName: "アトリ", DisplayName: "アトリ · tatr01_l" },
                "角色显示名应取自父目录的 .stand 字面量，原角色标识继续匹配文件名。");
            var info = set.StandInfo ?? throw new Exception("未读取父目录中去除尺寸后缀后的 .sinfo。");
            Require(info.Dresses.Count == 3 && info.Dresses[0].LayerIds.SequenceEqual(["61", "62"]) &&
                info.Dresses[1].LayerIds.SequenceEqual(["61", "63"]) && info.Dresses[2].LayerIds.SequenceEqual(["71"]) &&
                info.Dresses[0].Id != info.Dresses[1].Id && info.Dresses[0].Label.Contains("シャツ", StringComparison.Ordinal),
                "服装未正确合并基础和差分，同服装的各姿势或仅差分服装丢失。");
            Require(info.Faces.Count == 2 && info.Faces[0].LayerIds.SequenceEqual(["11", "31"]) &&
                info.Faces[1].LayerIds.SequenceEqual(["12", "31", "45"]) &&
                info.FaceGroups.SequenceEqual(["顔/目", "口", "頬", "飾り", "足"]),
                "表情未正确展开别名、处理多级组路径或保留空白脸颊。");

            var defaults = KirikiriStandPresets.BuildDefaultLayers(set);
            Require(defaults.Select(layer => layer.LayerId).Order().SequenceEqual(["11", "31", "51", "61", "62"]),
                "默认立绘应加入未占用组的一种可见腿部，保留空白脸颊，且不添加另一表情所用的饰品。");
            var changed = KirikiriStandPresets.BuildLayers(set, info.Dresses[2], info.Faces[1]);
            Require(changed.Select(layer => layer.LayerId).Order().SequenceEqual(["12", "31", "41", "45", "51", "71"]),
                "切换服装和表情应替换旧图层，并允许预设选择可见性标记关闭的图层。");
        });

        test("TASK-039B Kirikiri 精确同目录预设优先且项目模式限制父目录", () =>
        {
            string projectRoot = Path.Combine(root, "project-parent", "project");
            string table = PresetTable(projectRoot, "mika_ll.txt");
            Write(projectRoot, "mika_ll.sinfo", Encoding.UTF8.GetBytes("dress d1 diff p1 水着/水着\n"));
            Write(projectRoot, "mika.sinfo", Encoding.UTF8.GetBytes("dress d1 diff p1 私服/シャツ\n"));
            Write(Path.GetDirectoryName(projectRoot)!, "越界.stand", EncodeTextStream("""[%["filename"=>"mika"]]""", 0));
            var project = new ProjectSession { Root = projectRoot };
            var set = KirikiriStandParser.Parse(table, project: project);
            Require(set.StandInfo?.Dresses.Single().LayerIds.SequenceEqual(["71"]) == true,
                "同目录精确名称应优先于去除尺寸后缀后的文件。");
            Require(set.CharacterDisplayName == null && KirikiriStandParser.Parse(table).CharacterDisplayName == "越界",
                "项目根目录的父目录不可参与查找，外部坐标表可以读取安全的外部同级和父级文件。");
        });

        test("TASK-039B Kirikiri 无预设时选取可渲染的分组代表并尊重 PSD 绘制顺序", () =>
        {
            static KirikiriStandLayer Layer(string id, string group, bool visible, int z, string? image = "preview.png") =>
                new("Layer " + id, id, group, group, 0, 0, 20, 30, 255, visible, image, null, ZOrder: z);

            var top = Layer("eyes-visible", "eyes", true, 9);
            var bottom = Layer("body", "clothes", true, 1);
            var hidden = Layer("eyes-hidden", "eyes", false, 8);
            var missing = Layer("mouth-missing", "mouth", true, 6, null);
            var fallback = Layer("mouth-fallback", "mouth", false, 5);
            var set = new KirikiriStandSet("stand", "stand.pbd", KirikiriStandEncoding.Auto,
                [hidden, top, missing, fallback, bottom], []);
            Require(KirikiriStandPresets.BuildDefaultLayers(set).Select(layer => layer.LayerId)
                .SequenceEqual(["body", "mouth-fallback", "eyes-visible"]),
                "无预设时每个分组取一个可渲染代表，最后按 PSD 底到顶排序。");
            Require(KirikiriStandPresets.OrderBottomToTop(set, [top, bottom, hidden]).Select(layer => layer.LayerId)
                .SequenceEqual(["body", "eyes-hidden", "eyes-visible"]), "输入的临时排序不得覆盖 PSD 层序。");
        });
    }

    private static string PresetTable(string root, string relative)
    {
        var rows = new List<string>
        {
            Group("顔", 100), Group("目", 10, 100), Layer("目1", 11, 10, false), Layer("目2", 12, 10),
            Group("口", 30, 100), Layer("口1", 31, 30),
            Group("頬", 40, 100), Layer("頬1", 41, 40),
            Group("飾り", 44, 100), Layer("飾り1", 45, 44),
            Group("足", 50), Layer("足1", 51, 50), Layer("足2", 52, 50),
            Group("私服", 60), Layer("シャツ", 61, 60), Layer("手1", 62, 60), Layer("手2", 63, 60, false),
            Group("水着", 70), Layer("水着", 71, 70, false)
        };
        return Write(root, relative, Encoding.UTF8.GetBytes(string.Join('\n', rows)));

        static string Group(string name, int id, int parent = 0) => $"2\t{name}\t\t\t\t\t\t\t\t{id}\t{parent}";
        string Layer(string name, int id, int group, bool visible = true)
        {
            const string png = "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+aLfQAAAAASUVORK5CYII=";
            string image = Path.Combine(Path.GetDirectoryName(relative)!, $"{Path.GetFileNameWithoutExtension(relative)}_{id}.png");
            Write(root, image, Convert.FromBase64String(png));
            return $"0\t{name}\t0\t0\t20\t30\t0\t255\t{(visible ? 1 : 0)}\t{id}\t{group}";
        }
    }

    internal static byte[] EncodeTextStream(string text, byte mode)
    {
        byte[] plain = Encoding.Unicode.GetBytes(text);
        byte[] header = [0xfe, 0xfe, mode, 0xff, 0xfe];
        if (mode == 2)
        {
            using var compressed = new MemoryStream();
            using (var zlib = new ZLibStream(compressed, CompressionLevel.Optimal, leaveOpen: true))
                zlib.Write(plain);
            byte[] sizes = new byte[16];
            BinaryPrimitives.WriteInt64LittleEndian(sizes, compressed.Length);
            BinaryPrimitives.WriteInt64LittleEndian(sizes.AsSpan(8), plain.Length);
            return [.. header, .. sizes, .. compressed.ToArray()];
        }

        for (int offset = 0; offset < plain.Length; offset += 2)
        {
            ushort unit = BinaryPrimitives.ReadUInt16LittleEndian(plain.AsSpan(offset));
            if (mode == 1) unit = (ushort)(((unit & 0x5555) << 1) | ((unit & 0xaaaa) >> 1));
            else if (unit >= 32) unit = (ushort)(unit ^ (((unit & 0xfe) << 8) | 1));
            BinaryPrimitives.WriteUInt16LittleEndian(plain.AsSpan(offset), unit);
        }
        return [.. header, .. plain];
    }

    private static string Write(string root, string relative, byte[] bytes)
    {
        string path = Path.Combine(root, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, bytes);
        return path;
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new Exception(message);
    }

    private static void Throws<TException>(Action action) where TException : Exception
    {
        try { action(); }
        catch (TException) { return; }
        throw new Exception("缺少预期异常 " + typeof(TException).Name);
    }
}
