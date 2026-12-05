using System.IO;
using System.Text;
using BlueBox.Core;

internal static class Task026ClassificationTests
{
    internal static void Run(string root, Action<string, Action> test)
    {
        test("Kirikiri 排序目录按确切目录段分类并保留证据", () =>
        {
            var project = new ProjectSession { Root = root, Document = new() { Engine = "Kirikiri / XP3" } };
            var cases = new (string Name, string Category)[]
            {
                ("01_scenario/page.ks", "剧情脚本"), ("11_stand/pose.png", "立绘"),
                ("12--cg/event.png", "CG"), ("13_bgimage/room.png", "背景"),
                ("14_fgimage/part.png", "立绘"), ("21_voice/track.ogg", "语音"),
                ("22_sound/impact.ogg", "音效"), ("23_bgm/theme.ogg", "音乐"),
                ("51_rule/transition.png", "蒙版"), ("52_sys_img/indicator.png", "界面"),
                ("sysimg/button.png", "界面"), ("system_img/cursor.png", "界面"),
                ("53_sys_se/click.ogg", "音效"), ("sysse/open.ogg", "音效"),
                ("system_se/close.ogg", "音效")
            };
            foreach (var (name, _) in cases) project.Assets.Add(Member(name));
            ResourceGroups.Apply(project);
            foreach (var (name, category) in cases)
            {
                var asset = project.Assets.Single(a => a.Name == name);
                Require(asset.BrowseCategory == category && asset.CategoryEvidence.Contains(name.Split('/')[0], StringComparison.Ordinal), name);
            }
        });
        test("排序目录保守拒绝不明缩写、文件名和冲突角色", () =>
        {
            var project = new ProjectSession { Root = root, Document = new() { Engine = "Kirikiri / XP3" }, Assets =
                [Member("33_sm/item.png"), Member("34_sc/track.ogg"), Member("12_cg.png"), Member("11_stand/12_cg/item.png")] };
            ResourceGroups.Apply(project);
            Require(project.Assets.All(a => a.BrowseCategory is "其他图像" or "其他音频" && a.CategoryEvidence.Length == 0),
                "未知、冲突或缺少目录证据的角色被采纳。");
        });
        test("通用封包目录识别数字排序段", () =>
        {
            var project = new ProjectSession { Root = root, Document = new() { Engine = "独立格式读取器" },
                Assets = [Member("07--_backgrounds/day.png"), Member("10-voice/line.ogg")] };
            ResourceGroups.Apply(project);
            Require(project.Assets[0].BrowseCategory == "背景" && project.Assets[1].BrowseCategory == "语音", "通用目录角色缺失。");
        });
        test("Kirikiri 口型表验证 UTF-8/UTF-16 幅值和静音单值", () =>
        {
            string folder = Path.Combine(root, "task026-lip-positive");
            Directory.CreateDirectory(folder);
            var project = new ProjectSession { Root = folder, Document = new() { Engine = "Kirikiri / XP3" } };
            foreach (var (name, text, encoding) in new (string, string, Encoding)[]
            {
                ("take.vol.csv", "0.985861, 4.139982, 2.01e-3\r\n", Encoding.Unicode),
                ("another.ogg.vol.csv", "0, 1.25, 0\n", new UTF8Encoding(true)),
                ("quoted.vol.csv", "\"0, 0, 0\"\r\n", Encoding.Unicode),
                ("empty-take.vol.csv", "0\r\n", new UnicodeEncoding(true, true)),
                ("plain.vol.csv", "0.2,0.9", new UTF8Encoding(false))
            })
            {
                string raw = Path.Combine(folder, name);
                File.WriteAllText(raw, text, encoding);
                var asset = Member("21_voice/" + name);
                asset.RawPath = raw;
                project.Assets.Add(asset);
            }
            ResourceGroups.Apply(project);
            Require(project.Assets.All(a => a.Kind == "metadata" && a.BrowseCategory == "动态立绘数据" &&
                a.CategoryEvidence.Contains("振幅", StringComparison.Ordinal)), "缺少口型振幅或分类证据。");
        });
        test("Kirikiri 普通 CSV 与损坏口型表保持脚本配置", () =>
        {
            string folder = Path.Combine(root, "task026-lip-negative");
            Directory.CreateDirectory(folder);
            var project = new ProjectSession { Root = folder, Document = new() { Engine = "Kirikiri / XP3" } };
            foreach (var (name, text) in new (string, string)[]
            {
                ("cglist.csv", "0,1,2"), ("soundlist.csv", "track,volume"), ("header.ogg.vol.csv", "track,0.5"),
                ("overflow.vol.csv", "1E999,0"), ("nan.vol.csv", "NaN,0"), ("missing.vol.csv", "0,,1"),
                ("negative.vol.csv", "-0.5,3"), ("delimit.vol.csv", "0,1,"), ("empty.vol.csv", "\r\n"),
                ("broken-quote.vol.csv", "\"0, 1"), ("mixed-quote.vol.csv", "\"0, 1\",2")
            })
            {
                string raw = Path.Combine(folder, name);
                File.WriteAllText(raw, text);
                var asset = Member("21_voice/" + name);
                asset.RawPath = raw;
                project.Assets.Add(asset);
            }
            ResourceGroups.Apply(project);
            Require(project.Assets.All(a => a.Kind == "script" && a.BrowseCategory == "脚本与配置"), "普通或损坏的 CSV 被认作口型表。");
        });
    }

    private static AssetRecord Member(string name)
    {
        var (kind, category) = AssetKinds.Classify(name, "resource.xp3");
        return new() { Id = name, Name = name, OriginalName = name, Package = "resource.xp3", ArchiveIndex = 0, Kind = kind, Category = category };
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidDataException(message);
    }
}
