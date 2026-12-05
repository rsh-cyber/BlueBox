using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using BlueBox.Core;
using BlueBox.Desktop;

internal static class Task023MetaTests
{
    internal static void Run(string root, Action<string, Action> test)
    {
        string work = Path.Combine(root, "task023-meta");
        test("TASK-023 Meta T1 动态 WebP 保留原件与首帧预览", WebpFolderTests.MetaAnimation);
        test("TASK-023 Meta T1 完整伪装媒体与拒收截断或正常媒体", () =>
        {
            var project = Project(work, "camouflage", "Ren'Py");
            byte[] png = Png();
            var carrier = Add(project, "misc/hidden.chr", png);
            byte[] wav = Wav();
            Add(project, "misc/message.dat", wav);
            Add(project, "misc/cut.bin", png[..^5]);
            Add(project, "misc/normal.png", png, "image");
            Add(project, "misc/native-container.jpg", png, "image");
            ProjectOrganizer.Run(project);
            var meta = Reopen(project).Assets.Where(a => a.BrowseCategory.StartsWith("Meta", StringComparison.Ordinal)).ToArray();
            Check(meta.Length == 2 && meta.Any(a => a.BrowseCategory == "Meta图像") && meta.Any(a => a.BrowseCategory == "Meta音频"),
                "完整图像和音频应各还原一份。");
            Check(meta.Any(a => a.CategoryEvidence.Contains("hidden.chr", StringComparison.Ordinal)) &&
                File.ReadAllBytes(carrier.RawPath).SequenceEqual(png), "原载体或来源证据有变化。");
            Check(Directory.EnumerateFiles(Path.Combine(project.Root, "整理结果", "Meta图像"), "*.png", SearchOption.AllDirectories).Count() == 1,
                "整理目录缺少 PNG。");
        });
        test("TASK-023 Meta T1 Polyglot 尾部、Base64/Data-URI/Hex 与降级拒绝", () =>
        {
            var project = Project(work, "embedded", "Kirikiri / XP3");
            byte[] png = Png();
            Add(project, "scene/ending.png", [..png, ..Encoding.UTF8.GetBytes("\nThis message was left behind the painted door.\n")], "image");
            Add(project, "scene/double.png", [..png, ..png], "image");
            Add(project, "scene/padding.png", [..png, ..new byte[40]], "image");
            Add(project, "scene/script.ks", Encoding.UTF8.GetBytes("layer = \"data:image/png;base64," + Convert.ToBase64String(png) + "\"\n" +
                "backup = \"hex:" + Convert.ToHexString(png) + "\"\n" +
                "noise = \"" + Convert.ToBase64String(new byte[120]) + "\"\n"));
            Add(project, "scene/second.ks", Encoding.UTF8.GetBytes("embedded = \"" + Convert.ToBase64String(png) + "\"\n"));
            ProjectOrganizer.Run(project);
            var current = Reopen(project);
            var meta = current.Assets.Where(a => a.BrowseCategory.StartsWith("Meta", StringComparison.Ordinal)).ToArray();
            Check(meta.Length == 5 && meta.Count(a => a.BrowseCategory == "Meta文档") == 1 &&
                meta.Count(a => a.BrowseCategory == "Meta图像") == 4, "尾载荷、三种文本编码或负例判定有误。");
            Check(meta.All(a => a.CategoryEvidence.Length > 0), "派生载荷缺少范围和载体证据。");
            ProjectOrganizer.Run(current);
            Check(ProjectRepository.Open(project.Root).Assets.Count == current.Assets.Count, "重整产生了重复的 Meta 资产。");
        });
        test("TASK-023 Meta T3 受控隔离区和 WPF 条件筛选", () =>
        {
            var project = Project(work, "filters", "RPG Maker");
            Add(project, "assets/poem_special/page.png", Png(), "image");
            Add(project, "assets/gui/metadata/page.png", Png(), "image");
            Add(project, "assets/gui/hacker_page.png", Png(), "image");
            ProjectOrganizer.Run(project);
            var reopened = ProjectRepository.Open(project.Root);
            var buttonProject = Project(work, "ordinary", "Ren'Py");
            Add(buttonProject, "gui/cg/cover.png", Png(), "image");
            ResourceGroups.Apply(buttonProject);
            var window = new MainWindow(true, Path.Combine(work, "ui-settings.json"));
            try
            {
                window.DisplaySession(reopened);
                var button = (Button?)window.FindName("MetaFilterButton");
                Check(button is { Visibility: Visibility.Visible }, "有 Meta 资源时未显示快捷入口。");
                button!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                var list = (ListBox)window.FindName("AssetList");
                Check(list.Items.Count == 1, "精确隔离目录未正确筛选。");
                list.SelectedIndex = 0;
                Check(((TextBlock)window.FindName("PreviewMeta")).Text.Contains("poem_special", StringComparison.Ordinal), "右栏来源证据缺失。");
                window.DisplaySession(buttonProject);
                Check(button.Visibility == Visibility.Collapsed, "切换到普通项目后仍显示 Meta 快捷入口。");
            }
            finally { window.Close(); }
        });
        test("TASK-023 Meta T2 ResourceManager 路径与完整文本校验，字体和普通材质保持原类", () =>
        {
            var project = Project(work, "resources", "Unity");
            var hidden = Map(Add(project, "portrait.png", Png(), "image"), "undelivered memory", 28);
            var font = Map(Add(project, "font.png", Png(), "image"), "Fonts & Materials/example sdf", 28);
            var document = Map(Add(project, "record.txt", Encoding.UTF8.GetBytes("This record is kept for the next operator."), "script"),
                "internal/backup/record", 49);
            var receipt = Map(Add(project, "receipt.txt", Encoding.UTF8.GetBytes("Licenses for the included libraries are available."), "script"),
                "license", 49);
            var fake = Map(Add(project, "fake.txt", new byte[40], "script"), "internal/restore", 49);
            var sprite = Map(Add(project, "control.png", Png(), "image"), "gui/hidden picture", 28);
            var gallery = Map(Add(project, "picture.png", Png(), "image"), "assets/art/images/gallery_images/picture.png", 28);
            gallery.UnityPathSource = "AssetBundle (142)";
            ProjectRepository.WriteAssetIndex(project);
            ProjectOrganizer.Run(project);
            var rows = Reopen(project).Assets.ToDictionary(a => a.Id);
            Check(rows[hidden.Id].BrowseCategory == "Meta图像" && rows[document.Id].BrowseCategory == "Meta文档" &&
                rows[document.Id].CategoryEvidence.Contains("internal/backup/record", StringComparison.Ordinal), "虚拟文件的类型或路径证据丢失。");
            Check(new[] { font, receipt, fake, sprite, gallery }.All(a => !MetaAssets.IsCategory(rows[a.Id].BrowseCategory)) &&
                rows[gallery.Id].BrowseCategory == "CG" && rows[gallery.Id].BrowseGroup == "画廊", "普通字体、版权、UI 或画廊误报为 Meta。");
        });
        test("TASK-023 Meta 真实入口提取散落伪装音轨并尊重显式排除", () =>
        {
            string source = Directory.CreateDirectory(Path.Combine(work, "loose-input")).FullName;
            byte[] ogg = Task023Fsb5Tests.VorbisTone();
            File.WriteAllBytes(Path.Combine(source, "track.chr"), ogg);
            File.WriteAllBytes(Path.Combine(source, "outside.dat"), Png());
            var scan = new GameScanner(null, ["outside.dat"]).Scan(source);
            var game = scan.Candidates.FirstOrDefault(g => g.CanStart) ?? scan.TrialFolder;
            Check(game != null, "没有可用文件夹入口。");
            var project = new ExtractionService().Extract(game!, Path.Combine(work, "loose-output"));
            ProjectOrganizer.Run(project);
            var rows = Reopen(project).Assets.Where(a => MetaAssets.IsCategory(a.BrowseCategory)).ToArray();
            Check(rows.Length == 1 && rows[0].BrowseCategory == "Meta音频" && rows[0].CategoryEvidence.Contains("track.chr") &&
                File.ReadAllBytes(rows[0].RawPath).SequenceEqual(ogg), "OGG 伪装还原或只读排除没有贯通。");
        });
    }

    private static AssetRecord Map(AssetRecord asset, string path, int classId)
    {
        asset.UnityVirtualPath = path;
        asset.UnityPathSource = "ResourceManager (147)";
        asset.UnityClassId = classId;
        return asset;
    }

    private static ProjectSession Reopen(ProjectSession project)
    {
        var reopened = ProjectRepository.Open(project.Root);
        ResourceGroups.Apply(reopened);
        return reopened;
    }

    private static void Check(bool ok, string issue)
    {
        if (!ok) throw new Exception(issue);
    }

    private static ProjectSession Project(string folder, string title, string engine)
    {
        string output = Path.Combine(folder, title);
        Directory.CreateDirectory(output);
        var project = new ProjectSession { Root = output, Document = new() { SourceRoot = output, Title = title, Engine = engine } };
        DataJson.Save(project.ProjectFile, project.Document);
        ProjectRepository.WriteAssetIndex(project);
        return project;
    }

    private static AssetRecord Add(ProjectSession project, string member, byte[] bytes, string kind = "other")
    {
        string raw = SafeFiles.Child(project.Root, "资源/" + member);
        string sha = SafeFiles.WriteNew(raw, bytes);
        var asset = new AssetRecord
        {
            Id = member, Name = member, Package = "parts.pak", Kind = kind, RawPath = raw,
            DecodedSize = bytes.Length, StoredSize = bytes.Length, Sha256 = sha
        };
        project.Assets.Add(asset);
        ProjectRepository.WriteAssetIndex(project);
        return asset;
    }

    private static byte[] Png()
    {
        var bitmap = BitmapSource.Create(2, 1, 96, 96, PixelFormats.Bgra32, null, new byte[] { 3, 2, 1, 255, 0, 1, 0, 255 }, 8);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var output = new MemoryStream();
        encoder.Save(output);
        return output.ToArray();
    }

    private static byte[] Wav()
    {
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream);
        writer.Write("RIFF"u8);
        writer.Write(40);
        writer.Write("WAVEfmt "u8);
        writer.Write(16);
        writer.Write((short)1);
        writer.Write((short)1);
        writer.Write(8000);
        writer.Write(16000);
        writer.Write((short)2);
        writer.Write((short)16);
        writer.Write("data"u8);
        writer.Write(4);
        writer.Write(17);
        return stream.ToArray();
    }
}
