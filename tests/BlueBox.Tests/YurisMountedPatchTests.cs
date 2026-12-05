using System.Buffers.Binary;
using System.IO;
using System.Text;
using BlueBox.Core;

internal static partial class YurisScenarioTests
{
    private const string LayerName = "edition.exe";
    private const string DefaultMount = "%DEFAULT FOLDER%";
    private static readonly string[] OriginalEdition = ["空は明るいです。", "休憩してから行こう。", "あとで知らせてください。"];
    private static readonly string[] ChineseEdition = ["我们现在出发吧。", "你可以在这里休息。", "等一下再告诉我。"];

    internal static void RunMountedPatches(string root, Action<string, Action> test)
    {
        test("YU-RIS EVB 虚拟脚本复用同路径 YPF 指令表并输出汉化对照", () =>
        {
            var project = Extract(root, "yuris-evb-pair", folder => WriteEditions(folder));
            var overlay = project.Assets.SingleOrDefault(asset => asset.Package == LayerName && asset.Name.EndsWith(MainMember));
            Require(overlay != null && overlay.ArchiveIndex == 0 && overlay.OriginalName == DefaultMount + "/" + MainMember,
                "构造样本的 EVB 原件、挂载名或编号未导出。");
            var report = ProjectTextService.Run(project);
            Require(report.FailedScripts == 0 && report.ParsedScripts == 3 && project.Lines.Count == 3 &&
                project.Lines.Select(line => line.Original).SequenceEqual(OriginalEdition) &&
                project.Lines.Select(line => line.PatchReadings?.Single().Text).SequenceEqual(ChineseEdition),
                "EVB 覆盖脚本未按同版 YSCM 和同路径显示槽输出中日配对。");
            Require(project.Lines.All(line => !line.PatchOnly && line.PatchReadings is [var reading] &&
                reading.Script == overlay!.Id && reading.Line == line.SourceLine && reading.Evidence.Contains("YSTB")),
                "配对未保留虚拟脚本 ID、原源行号和结构依据。");
            var organized = ProjectOrganizer.Run(project);
            Require(organized.Issues.Count == 0 && File.Exists(Path.Combine(project.Root, ProjectOrganizer.Folder,
                "汉化版文本", "逐句对照.txt")), "未生成汉化版文本的逐句对照。");
            Require(overlay!.BrowseGroup.Replace('\\', '/') == "EVB 虚拟覆盖/" + LayerName &&
                overlay.CategoryEvidence.Contains(MainMember), "EVB 脚本没有从原版脚本移到单独的来源分组。");
        });

        test("YU-RIS EVB 拒配非显示参数、源行和 WORD 控制差异", () =>
        {
            var fixtures = new (string Name, Func<string[], byte[]> MakeBase, Func<string[], byte[]> MakeLayer)[]
            {
                ("不同音轨", rows => EditionScript(rows, DataJson.Japanese), rows => EditionScript(rows, StrictGbk(), sound: "other.wav")),
                ("不同源行", rows => EditionScript(rows, DataJson.Japanese), rows => EditionScript(rows, StrictGbk(), firstLine: 11)),
                ("不同点击控制", rows => EditionScript(rows, DataJson.Japanese, firstWordSuffix: [0xef, 0xf2]),
                    rows => EditionScript(rows, StrictGbk())),
            };
            foreach (var (name, makeBase, makeLayer) in fixtures)
            {
                var project = Extract(root, "yuris-evb-structure-" + name, folder => WriteEditions(folder, original: makeBase, overlay: makeLayer));
                var report = ProjectTextService.Run(project);
                Require(report.FailedScripts == 0 && project.Lines.Count == 6 &&
                    project.Lines.Where(line => line.PatchOnly).Select(line => line.Original).SequenceEqual(ChineseEdition) &&
                    project.Lines.Where(line => !line.PatchOnly).All(line => !line.HasPatchText),
                    name + "没有按已解析但待核对处理。");
            }
        });

        test("YU-RIS EVB 仅接受正确挂载和同目录同版指令表，已挂载坏表不降级", () =>
        {
            var fixtures = new (string Name, Action<string> Make, int ExpectedRejects)[]
            {
                ("其他虚拟根", folder => WriteEditions(folder, mount: "%OTHER FOLDER%"), 0),
                ("不同逻辑路径", folder => WriteEditions(folder, overlayMember: "sibling/yst00000.ybn"), 1),
                ("不同版本", folder => WriteEditions(folder, overlay: rows => {
                    var edited = EditionScript(rows, StrictGbk());
                    Put(edited, 4, Version + 1);
                    return edited;
                }), 1),
                ("坏挂载表", folder => WriteEditions(folder, ownTable: "YSCM 截断"u8.ToArray()), 2),
            };
            foreach (var (name, make, expected) in fixtures)
            {
                var project = Extract(root, "yuris-evb-provenance-" + name, make);
                var report = ProjectTextService.Run(project);
                Require(report.FailedScripts == expected && project.Lines.All(line => !line.HasPatchText) &&
                    project.Lines.Select(line => line.Original).SequenceEqual(OriginalEdition), name + "仍被选为可配对覆盖。");
            }
        });

        test("YU-RIS EVB 原始和引号内的换行控制不一致时拒配", () =>
        {
            foreach (bool quoted in new[] { false, true })
            {
                var project = Extract(root, "yuris-evb-line-breaks-" + quoted, folder => WriteEditions(folder,
                    original: rows => Make(rows, DataJson.Japanese, false, quoted), overlay: rows => Make(rows, StrictGbk(), true, quoted)));
                var report = ProjectTextService.Run(project);
                Require(report.FailedScripts == 0 && project.Lines.Count(line => line.PatchOnly) == 3 &&
                    project.Lines.Where(line => !line.PatchOnly).All(line => !line.HasPatchText), "换行控制不一致仍被配对。");
            }

            byte[] Make(string[] rows, Encoding encoding, bool lineBreak, bool quoted)
            {
                if (!quoted) return EditionScript(rows, encoding, firstWordSuffix: lineBreak ? [0x0a] : null);
                var code = rows.Select((text, index) => new Instruction(RenderExpression, 10 + index,
                    PushString(0, text + (index == 0 && lineBreak ? "\\n" : ""), encoding))).Append(new(End, 30));
                return Script(Version, 0, code.ToArray());
            }
        });

        test("YU-RIS EVB 保留冲突覆盖待核，主包存在多个指令表时不借用", () =>
        {
            var competing = Extract(root, "yuris-evb-competing-layers", folder => {
                WriteEditions(folder);
                WriteEvb(Path.Combine(folder, "alternate.exe"), DefaultMount, "ysbin",
                    (Path.GetFileName(MainMember), EditionScript(ChineseEdition, StrictGbk())));
            });
            var layerReport = ProjectTextService.Run(competing);
            Require(layerReport.FailedScripts == 0 && competing.Lines.Count(line => line.PatchOnly) == 6 &&
                competing.Lines.Where(line => !line.PatchOnly).All(line => !line.HasPatchText),
                "同一路径两个覆盖层被擅自选为同句翻译。");

            var schemaConflict = Extract(root, "yuris-evb-competing-schema", folder => {
                WriteEditions(folder);
                File.Move(Path.Combine(folder, "resource.data"), Path.Combine(folder, "original.ypf"));
                WriteArchive(folder, (SchemaMember, Schema(imagePathType: 1)));
            });
            var schemaReport = ProjectTextService.Run(schemaConflict);
            Require(schemaConflict.Lines.Count == 0 && schemaReport.Pending.Any(reason => reason.Contains("YSCM")),
                "指令表冲突时仍输出了脚本或配对。");
        });

        test("YU-RIS EVB 指令表来源变动会拒配，旧项目升级后保留已有证据", () =>
        {
            var editedBeforeParse = Extract(root, "yuris-evb-changed-package", folder => WriteEditions(folder));
            File.AppendAllText(Path.Combine(editedBeforeParse.Document.SourceRoot, "resource.data"), "changed since extraction");
            var rejected = ProjectTextService.Run(editedBeforeParse);
            Require(editedBeforeParse.Lines.Count == 3 && editedBeforeParse.Lines.All(line => !line.HasPatchText) &&
                rejected.Pending.Any(reason => reason.Contains("原包 SHA-256")), "源指纹失配后仍使用 YSCM 解释覆盖脚本。");

            var upgrade = Extract(root, "yuris-evb-old-project", folder => WriteEditions(folder));
            upgrade.Document.NativeScenarioRevision = 1;
            DataJson.Save(upgrade.ProjectFile, upgrade.Document);
            var reopened = ProjectRepository.Open(upgrade.Root);
            Require(ProjectTextService.NeedsVoiceUpgrade(reopened), "老 YU-RIS 索引没有升级入口。");
            ProjectTextService.Run(reopened);
            reopened = ProjectRepository.Open(upgrade.Root);
            Require(!ProjectTextService.NeedsVoiceUpgrade(reopened) && reopened.Lines.Count(line => line.HasPatchText) == 3,
                "重开后没有保存已核对的汉化文本。");
            var dialogueHash = reopened.Document.DialogueHash;
            File.AppendAllText(Path.Combine(reopened.Document.SourceRoot, LayerName), "changed since extraction");
            var retry = ProjectTextService.Run(reopened);
            Require(retry.Errors.Count > 0 && reopened.Document.DialogueHash == dialogueHash && reopened.Lines.Count(line => line.HasPatchText) == 3,
                "再次核验来源失败时覆盖了已有配对。");
        });

        test("YU-RIS EVB 相同原始显示字节不会跨编码生成伪译文", () =>
        {
            byte[] shared = DataJson.Japanese.GetBytes("日本");
            Require(StrictGbk().GetString(shared) != "日本", "双编码构造样本没有制造潜在误读。");
            var project = Extract(root, "yuris-evb-unchanged-word", folder => WriteEditions(folder,
                original: rows => EditionScript(rows, DataJson.Japanese, sharedWord: shared),
                overlay: rows => EditionScript(rows, StrictGbk(), sharedWord: shared)));
            var report = ProjectTextService.Run(project);
            Require(report.FailedScripts == 0 && project.Lines.Count == 4 &&
                project.Lines.Single(line => line.Original == "日本").HasPatchText == false &&
                project.Lines.Count(line => line.HasPatchText) == 3,
                "未修改的日文原字节被用 GBK 重解释为伪译文。");

            var pending = Extract(root, "yuris-evb-unchanged-word-pending", folder => WriteEditions(folder,
                original: rows => EditionScript(rows, DataJson.Japanese, sharedWord: shared),
                overlay: rows => EditionScript(rows, StrictGbk(), sound: "other.wav", sharedWord: shared)));
            ProjectTextService.Run(pending);
            Require(pending.Lines.Where(line => line.PatchOnly).Select(line => line.Original).SequenceEqual(ChineseEdition),
                "拒配脚本中的未修改日文原字节进入了待核译文。");
        });

        test("YU-RIS EVB 自带指令表与主包内容冲突时只保留待核译文", () =>
        {
            var project = Extract(root, "yuris-evb-conflicting-local-schema", folder =>
                WriteEditions(folder, ownTable: Schema(imagePathType: 1)));
            var report = ProjectTextService.Run(project);
            Require(report.FailedScripts == 0 && project.Lines.Count(line => line.PatchOnly) == 3 &&
                project.Lines.Where(line => !line.PatchOnly).All(line => !line.HasPatchText),
                "自带 YSCM 与主表不同却被当作同一解释。");
        });

        test("YU-RIS EVB 自带同版指令表也须核验底本和原指令表的两个来源", () =>
        {
            var project = Extract(root, "yuris-evb-split-schema-proof", folder => {
                WriteArchive(folder, (MainMember, EditionScript(OriginalEdition, DataJson.Japanese)));
                File.Move(Path.Combine(folder, "resource.data"), Path.Combine(folder, "original.ypf"));
                WriteArchive(folder, (SchemaMember, Schema()));
                WriteEvb(Path.Combine(folder, LayerName), DefaultMount, "ysbin", ("ysc.ybn", Schema()),
                    (Path.GetFileName(MainMember), EditionScript(ChineseEdition, StrictGbk())));
            });
            File.AppendAllText(Path.Combine(project.Document.SourceRoot, "resource.data"), "table archive changed since extraction");
            ProjectTextService.Run(project);
            Require(project.Lines.Count(line => line.PatchOnly) == 3 &&
                project.Lines.Where(line => !line.PatchOnly).All(line => !line.HasPatchText),
                "覆盖自带指令表导致主指令表的原包指纹核验被绕过。");
        });

        test("YU-RIS EVB 底本指纹失配时保留已保存的汉化对照", () =>
        {
            var existing = Extract(root, "yuris-evb-retain-pair-with-own-schema", folder => WriteEditions(folder, ownTable: Schema()));
            ProjectTextService.Run(existing);
            Require(existing.Lines.Count(line => !line.PatchOnly && line.HasPatchText) == 3, "两个等同且已核指令表应可配对。");
            string dialogueHash = existing.Document.DialogueHash;
            File.AppendAllText(Path.Combine(existing.Document.SourceRoot, "resource.data"), "original archive changed since extraction");
            var retry = ProjectTextService.Run(ProjectRepository.Open(existing.Root));
            Require(retry.Errors.Count > 0 && ProjectRepository.Open(existing.Root).Document.DialogueHash == dialogueHash,
                "无法重验旧底本时覆盖了已保存的对照索引。");
        });

        test("YU-RIS EVB 重整时保留附加入口自身的已配对文案", () =>
        {
            var project = Extract(root, "yuris-evb-additional-entrance", folder => WriteEditions(folder));
            var child = new ProjectSession {
                Root = Path.Combine(project.Root, "入口项目", "kirikiri"), Document = new() { Engine = "Kirikiri / XP3" }
            };
            ScenarioText.Save(child, [new DialogueLine {
                Id = "extra:1", SourceScript = "extra.xp3/scene.ks", Original = "別の台詞。",
                PatchReadings = [new("其他入口的译文。", "", "patch.xp3/scene.ks", "", 1, "其他入口的配对依据")]
            }]);
            DataJson.Save(child.ProjectFile, child.Document);
            project.Document.AdditionalEntrances.Add("kirikiri");
            ProjectTextService.Run(project);
            var reopened = ProjectRepository.Open(project.Root);
            Require(reopened.Lines.Count(line => line.HasPatchText) == 4, "附加入口没有并入构造项目。");
            var report = ProjectTextService.Run(reopened);
            Require(report.Errors.Count == 0 && reopened.Lines.Count(line => line.HasPatchText) == 4,
                "附加入口的配对被错误要求提供 YU-RIS 主包证明。");
        });
    }

    private static void WriteEditions(string folder, string mount = DefaultMount, string overlayMember = MainMember,
        Func<string[], byte[]>? original = null, Func<string[], byte[]>? overlay = null, byte[]? ownTable = null)
    {
        WriteArchive(folder, (SchemaMember, Schema()),
            (MainMember, (original ?? (text => EditionScript(text, DataJson.Japanese)))(OriginalEdition)));
        byte[] translated = (overlay ?? (text => EditionScript(text, StrictGbk())))(ChineseEdition);
        if (ownTable != null) WriteEvb(Path.Combine(folder, LayerName), mount, "ysbin",
            ("ysc.ybn", ownTable), (Path.GetFileName(overlayMember), translated));
        else WriteEvb(Path.Combine(folder, LayerName), mount, Path.GetDirectoryName(overlayMember)!, (Path.GetFileName(overlayMember), translated));
    }

    private static Encoding StrictGbk() => Encoding.GetEncoding(936, EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback);

    private static byte[] EditionScript(string[] rows, Encoding encoding, string sound = "song.wav", int firstLine = 10,
        byte[]? firstWordSuffix = null, byte[]? sharedWord = null)
    {
        var code = rows.Select((text, i) => new Instruction(NativeString, firstLine + i,
            new Operand(0, 0, [.. encoding.GetBytes(text), .. (i == 0 ? firstWordSuffix ?? [] : [])]))).ToList();
        code.Insert(0, new(LoadSound, 3, PushString(0, sound), PushString(1, "BGM")));
        if (sharedWord != null) code.Add(new(NativeString, 20, new Operand(0, 0, sharedWord)));
        code.Add(new(End, 30));
        return Script(Version, 0, [..code]);
    }

    private static void WriteEvb(string file, string virtualRoot, string directory,
        params (string Name, byte[] Payload)[] files)
    {
        using var table = new MemoryStream();
        using var metadata = new BinaryWriter(table);
        DirectoryNode(virtualRoot, 1);
        DirectoryNode(directory, files.Length);
        foreach (var (name, payload) in files)
        {
            Node(name, 2, 0);
            byte[] tail = new byte[53];
            BinaryPrimitives.WriteInt32LittleEndian(tail.AsSpan(2), payload.Length);
            BinaryPrimitives.WriteInt32LittleEndian(tail.AsSpan(49), payload.Length);
            metadata.Write(tail);
        }

        byte[] header = new byte[79];
        "EVB\0"u8.CopyTo(header);
        BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(64), (int)(header.Length + table.Length - 68));
        header[76] = 1;
        using var output = File.Create(file);
        output.Write(header);
        table.WriteTo(output);
        foreach (var (_, payload) in files) output.Write(payload);

        void DirectoryNode(string name, int children)
        {
            Node(name, 3, children);
            metadata.Write(new byte[25]);
        }

        void Node(string name, byte type, int children)
        {
            metadata.Write(new byte[12]);
            metadata.Write(children);
            metadata.Write(Encoding.Unicode.GetBytes(name));
            metadata.Write((ushort)0);
            metadata.Write(type);
        }
    }
}
