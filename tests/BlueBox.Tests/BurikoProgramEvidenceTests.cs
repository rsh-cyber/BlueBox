using System.Buffers.Binary;
using System.IO;
using System.Text;
using BlueBox.Core;

internal static class BurikoProgramEvidenceTests
{
    internal static void Run(string root, Action<string, Action> test)
    {
        test("BGI 系统程序的静态图像装载按封包与条目核验界面用途", () =>
        {
            var project = Create(root, "BGI界面字节码");
            AddProgram(project, SystemProgram(unreachable: false));
            var panel = AddImage(project, "sysgrp.arc", "panel", 0);
            var sameName = AddImage(project, "other.arc", "panel", 1);
            var unreferenced = AddImage(project, "sysgrp.arc", "other", 2);

            ProjectTextService.Run(project);
            var reopened = ProjectRepository.Open(project.Root);
            ResourceGroups.Apply(reopened);
            var asset = reopened.Assets.Single(a => a.Id == panel.Id);
            if (asset.BrowseCategory != "界面" || !asset.CategoryEvidence.Contains("90:10", StringComparison.Ordinal) ||
                !asset.CategoryEvidence.Contains("sysgrp.arc", StringComparison.Ordinal) ||
                reopened.Assets.Where(a => a.Id == sameName.Id || a.Id == unreferenced.Id).Any(a => a.BrowseCategory == "界面"))
                throw new Exception("界面证据必须命中指令指定的封包和同名条目");
        });
        test("BGI 系统程序的返回后字节和失效字面量不提供界面证据", () =>
        {
            foreach (bool unreachable in new[] { true, false })
            {
                var project = Create(root, "BGI界面反例" + unreachable);
                var bytes = SystemProgram(unreachable);
                if (!unreachable) bytes[17] = 0;
                AddProgram(project, bytes);
                var panel = AddImage(project, "sysgrp.arc", "panel", 0);
                ProjectTextService.Run(project);
                ResourceGroups.Apply(project);
                if (panel.BrowseCategory == "界面" || panel.CategoryEvidence.Length != 0)
                    throw new Exception("返回后的字节或越界指针被当成界面指令");
            }
        });
        test("BGI 系统程序跳转到装载指令时暂缓界面分类", () =>
        {
            var project = Create(root, "BGI界面跳转入口");
            AddProgram(project, SystemProgram(unreachable: false, entersCall: true));
            var panel = AddImage(project, "sysgrp.arc", "panel", 0);
            ProjectTextService.Run(project);
            ResourceGroups.Apply(project);
            if (panel.BrowseCategory == "界面" || panel.CategoryEvidence.Length != 0)
                throw new Exception("装载指令也是跳转入口，两次字面量推入无法作为唯一证据");
        });
        test("BGI 系统程序可到达的损坏指令使图像证据失效", () =>
        {
            var project = Create(root, "BGI界面坏指令");
            byte[] bytes = SystemProgram(unreachable: false);
            bytes[24] = 0x03;
            AddProgram(project, bytes);
            var panel = AddImage(project, "sysgrp.arc", "panel", 0);
            ProjectTextService.Run(project);
            ResourceGroups.Apply(project);
            if (panel.BrowseCategory == "界面" || panel.CategoryEvidence.Length != 0)
                throw new Exception("包含不可验证的执行路径的程序被用作图像证据");
        });
        test("脚本场景引用可补充封包内已证实的背景用途", () =>
        {
            var project = Create(root, "BGI场景与封包内目录");
            AddProgram(project, SystemProgram(unreachable: false));
            var image = AddImage(project, "scene.arc", "bgimage/backdrop", 0);
            project.Document.ScriptResourceUses =
                [new(image.Id, "system/lookup", "场景图像", "BGI 引用", "bgimage/backdrop", 22)];
            ResourceGroups.Apply(project);
            if (image.BrowseCategory != "背景" || !image.CategoryEvidence.Contains("封包内目录", StringComparison.Ordinal) ||
                !image.CategoryEvidence.Contains("BGI 引用", StringComparison.Ordinal))
                throw new Exception("一般场景引用覆盖了更具体的封包内目录证据");
        });
    }

    private static ProjectSession Create(string root, string name)
    {
        string folder = Path.Combine(root, name);
        Directory.CreateDirectory(folder);
        return new() { Root = folder, Document = new() { Engine = BurikoArchive.Engine } };
    }

    private static void AddProgram(ProjectSession project, byte[] bytes)
    {
        string path = Path.Combine(project.Root, "lookup._bp.bin");
        File.WriteAllBytes(path, bytes);
        project.Assets.Add(new()
        {
            Id = "system/lookup", Package = "sysprg.arc", OriginalName = "lookup._bp", Name = "lookup._bp.bin",
            RawPath = path, Sha256 = SafeFiles.HashFile(path), ArchiveIndex = 0, State = "DSC 已展开"
        });
    }

    private static AssetRecord AddImage(ProjectSession project, string package, string name, int index)
    {
        string path = Path.Combine(project.Root, "image" + index + ".png");
        byte[] png = PgdPng.Encode(new() { Width = 1, Height = 1, Bgra = [0, 0, 0, 255] }, default);
        File.WriteAllBytes(path, png);
        var asset = new AssetRecord { Id = package + "/" + index, Package = package, OriginalName = name, Name = name + ".png",
            RawPath = path, Sha256 = SafeFiles.HashFile(path), ArchiveIndex = index, Kind = "image", Category = "其他图像",
            State = "DSC 位图已转 PNG", Width = 1, Height = 1 };
        project.Assets.Add(asset);
        ProjectRepository.WriteAssetIndex(project);
        return asset;
    }

    private static byte[] SystemProgram(bool unreachable, bool entersCall = false)
    {
        byte[] names = Encoding.ASCII.GetBytes("sysgrp.arc\0panel\0");
        int start = entersCall ? 21 : unreachable ? 17 : 16;
        int data = start + 9;
        byte[] bytes = new byte[data + names.Length];
        BinaryPrimitives.WriteInt32LittleEndian(bytes, 16);
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(4), bytes.Length - 16);
        if (unreachable) bytes[16] = 0x17;
        if (entersCall)
        {
            bytes[16] = 0x06;
            BinaryPrimitives.WriteInt16LittleEndian(bytes.AsSpan(17), (short)(start + 6 - 16));
            bytes[19] = 0x15;
        }
        bytes[start] = bytes[start + 3] = 0x05;
        BinaryPrimitives.WriteInt16LittleEndian(bytes.AsSpan(start + 1), (short)(data - start));
        BinaryPrimitives.WriteInt16LittleEndian(bytes.AsSpan(start + 4), (short)(data + 11 - (start + 3)));
        bytes[start + 6] = 0x90;
        bytes[start + 7] = 0x10;
        bytes[start + 8] = 0x17;
        names.CopyTo(bytes, data);
        return bytes;
    }
}
