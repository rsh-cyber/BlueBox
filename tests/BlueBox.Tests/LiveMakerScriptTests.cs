using System.IO;
using System.Windows;
using System.Windows.Controls;
using BlueBox.Core;
using BlueBox.Desktop;

internal static class LiveMakerScriptTests
{
    internal static void Run(Action<string, Action> test, string root)
    {
        test("LiveMaker LSB 顺序读取显示命令并保留静态日文换行", () =>
        {
            byte[] hidden = TextCommand(15, Word(writer => Glyph(writer, 0x82A4), 1));
            byte[] visible = TextCommand(27, Word(writer =>
            {
                Glyph(writer, 0x82A0);
                writer.Write(new byte[] { 0x03, 0 });
                Glyph(writer, 'A');
                writer.Write((byte)0x07);
                writer.Write(0);
                writer.Write(0);
                Sized(writer, []);
                Sized(writer, "PlayerName"u8);
                Glyph(writer, 0x82A2);
            }, 5));
            byte[] data = Script([
                Command(0x1B, 10, writer => Sized(writer, hidden)),
                Command(0x09, 20, writer => writer.Write(0)),
                visible
            ]);
            var project = Project(root, "LSB静态显示", data);
            TextParsingReport report = ProjectTextService.Run(project, buildVoiceIndex: false);
            Check(ProjectTextService.CanReparse("LiveMaker") && report.State == "partial" && report.ParsedScripts == 1 && report.Errors.Count == 0,
                "项目没有启用已经验证的 LSB 文本读取。");
            Check(project.Lines.Select(line => line.Original).SequenceEqual(new[] { "あ\nA", "い" }),
                "字符编码、换行、动态变量边界或注释隔离不正确。");
            Check(project.Lines.All(line => line.SourceLine == 27 && line.VoicePaths.Count == 0 && line.Speaker.Length == 0) &&
                project.Lines[0].ScriptOffset < project.Lines[1].ScriptOffset && project.Lines[0].Id != project.Lines[1].Id,
                "显示片段的来源地址发生冲突，或生成了未证明的说话人或语音关联。");
            string indexHash = project.Document.DialogueHash;
            TextParsingReport second = ProjectTextService.Run(project, buildVoiceIndex: false);
            Check(second.Errors.Count == 0 && indexHash.Length > 0 && project.Document.DialogueHash == indexHash &&
                File.ReadAllBytes(project.Assets[0].RawPath).AsSpan().SequenceEqual(data), "重读改变了台词索引或原脚本。");
        });

        test("LiveMaker LSB 注释中的完整 TextIns 字节保持原始资料", () =>
        {
            byte[] embedded = TextCommand(5, Word(writer => Glyph(writer, 0x82A0), 1));
            var project = Project(root, "LSB注释", Script([Command(0x1B, 7, writer => Sized(writer, embedded))]));
            var report = ProjectTextService.Run(project, buildVoiceIndex: false);
            Check(report.ParsedScripts == 1 && report.Errors.Count == 0 && project.Lines.Count == 0,
                "命令内的注释内容被当成了显示指令。");
        });

        test("LiveMaker LSB 拒绝越界显示载荷和未验证命令流", () =>
        {
            byte[] visible = TextCommand(8, Word(writer => Glyph(writer, 0x82A0), 1));
            byte[] torn = Command(0x14, 9, writer =>
            {
                writer.Write(1000);
                writer.Write("TpWord102"u8);
            });
            var damaged = Project(root, "LSB坏边界", Script([visible, torn]));
            var unknown = Project(root, "LSB未知命令", Script([visible, Command(0xFF, 9)]));
            var trailing = Project(root, "LSB多余数据", [.. Script([visible]), 0x14]);
            foreach (var project in new[] { damaged, unknown, trailing })
            {
                var report = ProjectTextService.Run(project, buildVoiceIndex: false);
                Check(report.FailedScripts == 1 && project.Lines.Count == 0,
                    "命令边界无法完整核验时仍导出了部分脚本文案。");
            }
        });

        test("独立读取器只解析有 DAT/vf 目录证据的 LSB", () =>
        {
            byte[] visible = TextCommand(8, Word(writer => Glyph(writer, 0x82A0), 1));
            var project = Project(root, "独立VFF文本", Script([visible]));
            project.Document.Engine = "独立格式读取器";
            project.Document.PackageCoverage = [new() { Source = "nested/data.dat", Format = "DAT/vf", DirectoryReadable = true }];
            project.Assets[0].Package = "nested\\data.dat";
            var unrelated = Project(root, "独立VFF文本/其他", Script([visible])).Assets[0];
            unrelated.Id = "unrelated.lsb";
            unrelated.Package = "elsewhere/data.dat";
            project.Assets.Add(unrelated);

            var report = ProjectTextService.Run(project, buildVoiceIndex: false);
            Check(project.Document.Engine == "独立格式读取器" && report.ScriptFiles == 1 && report.ParsedScripts == 1 &&
                project.Lines.Count == 1 && project.Lines[0].SourceScript == "sample.lsb",
                "独立读取器没有按已验证封包来源限定 LSB。");
        });

        test("LiveMaker 标签锚点与 TpWord 翻页保留原片段顺序", () =>
        {
            byte[] first = TextCommand(8, Word(writer =>
            {
                Glyph(writer, 'A');
                writer.Write(new byte[] { 0x03, 0 });
                Glyph(writer, 'B');
                Event(writer, "\u0001PAUSE\r\n"u8);
                Glyph(writer, 'C');
                writer.Write(new byte[] { 0x03, 1 });
                Glyph(writer, 'D');
                writer.Write(new byte[] { 0x03, 2 });
                Glyph(writer, 'E');
                writer.Write(new byte[] { 0x03, 3 });
                Glyph(writer, 'F');
            }, 11));
            byte[] second = TextCommand(17, Word(writer => Glyph(writer, 'G'), 1));
            var project = Project(root, "LSB标签与页", Script([Label(6, "Intro"u8.ToArray()), first, Label(16, "Next"u8.ToArray()), second]));
            var report = ProjectTextService.Run(project, buildVoiceIndex: false);
            Check(report.Errors.Count == 0 && project.Lines.Select(line => line.Original).SequenceEqual(["A\nB", "C", "D", "E", "F", "G"]),
                "读取标签与页改变了原显示片段。");
            Check(project.Lines.Select(line => line.ScriptOffset).SequenceEqual([1350, 1395, 1412, 1429, 1446, 1528]),
                "页标记改变了原始字符记录的地址。");
            Check(project.Lines.Select(line => line.NativeSection).SequenceEqual(
                ["标签 Intro · 第 1 页", "标签 Intro · 第 1 页", "标签 Intro · 第 2 页", "标签 Intro · 第 2 页", "标签 Intro · 第 2 页", "标签 Next · 第 1 页"]),
                "Label/翻页归位失败，或将等待、清屏当成翻页。");
            Check(project.Lines[2].NativeSectionEvidence is { } pageSource &&
                pageSource.Contains("TextIns L8@0x526", StringComparison.Ordinal) &&
                pageSource.Contains("Label L6@0x512", StringComparison.Ordinal) &&
                pageSource.Contains("Return(1)@0x582", StringComparison.Ordinal),
                "文案页标记无法回溯到对应的标签、TextIns 和翻页记录。");
            DialogueOrder.Apply(project);
            Check(project.Lines.All(line => line.StorySection == line.NativeSection),
                "按脚本顺序视图没有使用原生标签与页。");
        });

        test("LiveMaker 忽略静音和局部分支标签及未证实的姓名提示", () =>
        {
            byte[] visible = TextCommand(8, Word(writer =>
            {
                Event(writer, "\u0001NAMELABEL\r\nportrait.gal"u8);
                Glyph(writer, 0x8179);
                Glyph(writer, 'A');
                Glyph(writer, 0x817A);
                writer.Write((byte)0x0A);
                writer.Write(0);
                writer.Write(0);
                Sized(writer, []);
                Sized(writer, "HistoricalName"u8);
                Glyph(writer, 'B');
            }, 6));
            var project = Project(root, "LSB标签证据降级", Script([
                Command(0x00, 1, writer => writer.Write(0)),
                Label(2, "Local"u8.ToArray(), indent: 1),
                Label(3, "Muted"u8.ToArray(), muted: true),
                visible
            ]));
            var report = ProjectTextService.Run(project, buildVoiceIndex: false);
            Check(report.Errors.Count == 0 && project.Lines.Count == 2 &&
                project.Lines.All(line => line.Speaker.Length == 0 && line.NativeSection == "TextIns 8 · 第 1 页" &&
                    line.NativeSectionEvidence is { } sectionSource && !sectionSource.Contains("Label", StringComparison.Ordinal)),
                "未验证的标签、姓名图或历史变量影响了文案标记。");
        });
    }

    internal static void RunUi(string root, Action<string, Action> test, Action<MainWindow> untilIdle)
    {
        test("LiveMaker 已整理的旧项目通过窗口主按钮升级并幂等重整", () =>
        {
            byte[] visible = TextCommand(8, Word(writer => Glyph(writer, 0x82A0), 1));
            foreach (bool catalog in new[] { false, true })
            {
                var project = Project(root, "LiveMaker旧项目" + catalog, Script([visible]));
                string source = catalog ? "data.dat" : "sample.exe";
                project.Assets[0].Package = source;
                project.Assets[0].ArchiveIndex = 0;
                project.Assets[0].OriginalName = "script.lsb";
                project.Document.PackageCoverage = [new()
                {
                    Source = source, Format = "DAT/vf", DirectoryReadable = true, DirectoryEntries = 1, Exported = 1,
                }];
                if (catalog) project.Document.Engine = "独立格式读取器";
                ProjectRepository.WriteAssetIndex(project);
                Check(ProjectTextService.Run(project).Errors.Count == 0, "初次读取旧项目脚本失败。");
                foreach (var oldLine in project.Lines)
                {
                    oldLine.NativeSection = null;
                    oldLine.NativeSectionEvidence = null;
                }
                ScenarioText.Save(project, project.Lines);
                string oldDialogue = project.Document.DialogueHash;
                project.Document.NativeScenarioRevision = 0;
                Check(ProjectOrganizer.Run(project).Issues.Count == 0, "旧分类未生成。");
                var old = ProjectRepository.Open(project.Root);
                Check(ProjectTextService.NeedsVoiceUpgrade(old) && old.Lines.All(line =>
                    line.NativeSection is null && line.NativeSectionEvidence is null), "旧工程夹具没有触发证据升级。");
                var window = new MainWindow(true, Path.Combine(project.Root, "窗口设置.json"));
                try
                {
                    window.DisplaySession(old);
                    var button = (Button)window.FindName("OrganizedFolderButton");
                    Check((string)button.Content == "按新版规则整理", "主按钮仍显示旧分类。");
                    button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    untilIdle(window);
                    Check((string)button.Content == "打开分类文件夹", "重整完成后未刷新主按钮。");
                }
                finally { window.Close(); }
                string manifest = Path.Combine(project.Root, ProjectOrganizer.Folder, "资源清单.jsonl");
                string before = SafeFiles.HashFile(manifest);
                var reopened = ProjectRepository.Open(project.Root);
                var row = reopened.Lines.Single();
                Check(reopened.Document.NativeScenarioRevision > 0 && !ProjectTextService.NeedsVoiceUpgrade(reopened) &&
                    reopened.Document.DialogueHash != oldDialogue &&
                    row.Original == "あ" && row.NativeSection == "TextIns 8 · 第 1 页" &&
                    row.NativeSectionEvidence?.Contains("TextIns L8@0x512", StringComparison.Ordinal) == true,
                    "Native 和独立 DAT/vf 项目的修订、原文或分段证据不一致。");
                Check(ProjectOrganizer.Run(reopened).Issues.Count == 0 && SafeFiles.HashFile(manifest) == before &&
                    File.ReadAllBytes(reopened.Assets[0].RawPath).AsSpan().SequenceEqual(Script([visible])),
                    "再次整理改变了旧项目原件或清单。");
            }
        });
    }

    private static ProjectSession Project(string root, string name, byte[] data)
    {
        string output = Path.Combine(root, name);
        Directory.CreateDirectory(output);
        string script = Path.Combine(output, "sample.lsb");
        File.WriteAllBytes(script, data);
        return new()
        {
            Root = output,
            Document = new() { Engine = "LiveMaker", SourceRoot = output },
            Assets = [new() { Id = "sample.lsb", Name = "sample.lsb", Kind = "script", RawPath = script, Sha256 = SafeFiles.HashFile(script) }]
        };
    }

    private static byte[] Script(byte[][] commands) => Bytes(writer =>
    {
        writer.Write(116);
        writer.Write((byte)1);
        writer.Write(61);
        writer.Write(21);
        var table = new byte[61 * 21];
        table[0x09 * 21] = 0x04;
        writer.Write(table);
        writer.Write(commands.Length);
        foreach (var command in commands)
            writer.Write(command);
    });

    private static byte[] Label(int line, byte[] name, int indent = 0, bool muted = false) =>
        Command(0x03, line, writer => Sized(writer, name), indent, muted);

    private static byte[] Command(byte opcode, int line, Action<BinaryWriter>? body = null, int indent = 0, bool muted = false) => Bytes(writer =>
    {
        writer.Write(opcode);
        writer.Write(indent);
        writer.Write(muted);
        writer.Write(false);
        writer.Write(line);
        body?.Invoke(writer);
    });

    private static byte[] TextCommand(int line, byte[] word) => Command(0x14, line, writer =>
    {
        Sized(writer, word);
        for (int i = 0; i < 4; i++) writer.Write(0);
    });

    private static byte[] Word(Action<BinaryWriter> body, int count) => Bytes(writer =>
    {
        writer.Write("TpWord102"u8);
        writer.Write(0);
        writer.Write(count);
        body(writer);
    });

    private static void Glyph(BinaryWriter writer, ushort code)
    {
        writer.Write((byte)1);
        Sized(writer, []);
        writer.Write(0);
        writer.Write(code);
        writer.Write(0);
    }

    private static void Event(BinaryWriter writer, ReadOnlySpan<byte> payload)
    {
        writer.Write((byte)0x06);
        Sized(writer, payload);
    }

    private static void Sized(BinaryWriter writer, ReadOnlySpan<byte> bytes)
    {
        writer.Write(bytes.Length);
        writer.Write(bytes);
    }

    private static byte[] Bytes(Action<BinaryWriter> write)
    {
        using var data = new MemoryStream();
        using var writer = new BinaryWriter(data);
        write(writer);
        return data.ToArray();
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new Exception(message);
    }
}
