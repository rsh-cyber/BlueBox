using System.IO;
using System.Text;
using BlueBox.Core;

internal static class EntisScenarioTests
{
    private static readonly Encoding Utf8 = new UTF8Encoding(false, true);
    // One 2×2 BGR block, with twelve zero samples in the base frame and a blue delta in the next frame.
    private static readonly byte[] EriBase = [1, 0, 0, 0, 0x03, 0xa0];
    private static readonly byte[] EriDelta = [1, 0, 0, 0, 0x04, 0x5e];
    private const string MainScript = """
        <?xml version="1.0" encoding="UTF-8"?>
        <xscript><code>
          <!-- 港 🌊 --> <msg name="春" text="港へ &amp; 波の音。"/>
          <select><menu text="切符を買う"/></select>
          <bg src="art/single.eri"/>
          <unknown><msg name="偽" text="入れ子の文字列"/></unknown>
        </code></xscript>
        """;

    internal static void CreateGame(string folder)
    {
        WriteNoa(folder, "data.noa", [
            new("story", new NoaEntry[] { new("scene.srcxml", Utf8.GetBytes(MainScript)) }),
            new("art", new NoaEntry[] { new("single.eri", Eri(false)), new("motion.eri", Eri(true)) }),
            new("sound", new NoaEntry[] { new("a001.mio", Mio()) }),
        ]);
    }

    internal static void CreateEvidenceGame(string folder)
    {
        CreateGame(folder);
        WriteNoa(folder, "script.noa", [new("scene.csx", Csx("sound/a001.mio"))]);
    }

    internal static void Run(string root, Action<string, Action> test)
    {
        test("Entis NOA 内 SRCXML 读取真实台词与选项并记录字节偏移", () =>
        {
            string game = Path.Combine(root, "EntisSrcxml", "game");
            CreateGame(game);
            var project = Extract(game);
            var report = ProjectTextService.Run(project);
            Require(report.ParsedScripts == 1 && report.FailedScripts == 0 && report.Errors.Count == 0,
                "NOA 内 SRCXML 未通过静态解析。" + string.Join(" / ", report.Pending));
            var line = project.Lines.Single(row => row.Original == "港へ & 波の音。");
            Require(line.Speaker == "春" && line.SourceScript == Asset(project, "story/scene.srcxml").Id &&
                line.SourceLine == 3 && line.ScriptOffset == Utf8.GetBytes(MainScript).AsSpan().IndexOf("<msg "u8) &&
                line.NativeSectionEvidence?.Contains("xscript/code/msg", StringComparison.Ordinal) == true,
                "SRCXML 的说话人、UTF-8 字节偏移或场景证据不符。");
            Require(project.Lines.Any(row => row.Original == "切符を買う" && row.Speaker == "" && row.Kind == "choice") &&
                project.Lines.Count == 2 && project.Document.ScriptResourceUses is not { Count: > 0 },
                "选项缺失，或未知标签被误判为台词与图像用途。");
        });

        test("Entis SRCXML 保留同一语言的文本和姓名并定位 UTF-16 原始字节", () =>
        {
            string game = Path.Combine(root, "EntisSrcxmlEncoding", "game");
            const string xml = "<?xml version=\"1.0\" encoding=\"UTF-16\"?>\r\n<xscript><code>\r" +
                "<!-- 山 --> <msg name_ja=\"朔\" text_ja=\"朝になった。\" text_en=\"Morning\"/>\n" +
                "<select><menu text_ja=\"待つ\" text_en=\"Wait\"/></select></code></xscript>";
            byte[] bytes = [.. Encoding.Unicode.GetPreamble(), .. Encoding.Unicode.GetBytes(xml)];
            WriteNoa(game, "data.noa", [new("localized.xml", bytes)]);
            var project = Extract(game);
            Require(ProjectTextService.Run(project).ParsedScripts == 1, "有效 UTF-16 SRCXML 未被接纳。");
            var line = project.Lines.Single(row => row.Original == "朝になった。");
            Require(line.Speaker == "朔" && line.SourceLine == 3 &&
                line.ScriptOffset == bytes.AsSpan().IndexOf(Encoding.Unicode.GetBytes("<msg ")) &&
                project.Lines.Select(row => row.Original).SequenceEqual(["朝になった。", "待つ"]),
                "同一脚本的语言串位，或 BOM 与换行导致字节偏移不符。");
        });

        test("Entis XML 拒绝 DTD、外部处理指令、脚本、错误根以及非法编码", () =>
        {
            string game = Path.Combine(root, "EntisUnsafeXml", "game");
            const string validRecord = "<xscript><code><msg name=\"声\" text=\"見本\"/></code></xscript>";
            WriteNoa(game, "data.noa", [
                new("entity.srcxml", Utf8.GetBytes("<!DOCTYPE xscript [<!ENTITY data SYSTEM 'file:///never-read'>]>" + validRecord)),
                new("processing.srcxml", Utf8.GetBytes("<?xml-stylesheet href='never-read.xsl'?>" + validRecord)),
                new("inline.srcxml", Utf8.GetBytes(validRecord.Replace("</code>", "<script>work()</script></code>", StringComparison.Ordinal))),
                new("launcher.xml", Utf8.GetBytes("<cotopha>" + validRecord + "</cotopha>")),
                new("broken.srcxml", Utf8.GetBytes(validRecord[..^3])),
                new("encoding.srcxml", [0xef, 0xbb, 0xbf, .. "<xscript><code><msg text='"u8, 0xff, .. "'/></code></xscript>"u8]),
            ]);
            var project = Extract(game);
            var report = ProjectTextService.Run(project);
            Require(report.ScriptFiles == 6 && report.ParsedScripts == 0 && report.FailedScripts == 6 &&
                report.Pending.Count >= 6 && project.Lines.Count == 0 && project.Document.ScriptResourceUses is not { Count: > 0 },
                "未核实的 XML 获得了台词或资源证据，或缺少待核记录。");
        });

        test("Cotopha CSX 的字面 Talk 和 Mess 绑定唯一 MIO 并在脚本改变时撤回证据", () =>
        {
            string game = Path.Combine(root, "EntisCsx", "game");
            byte[] script = Csx("sound/a001.mio");
            WriteNoa(game, "script.noa", [new("scene.csx", script)]);
            WriteNoa(game, "data.noa", [new("sound", new NoaEntry[] { new("a001.mio", Mio()) })]);
            var project = Extract(game);
            var report = ProjectTextService.Run(project);
            Require(report.ParsedScripts == 1 && report.VoiceBindings == 1 && report.Errors.Count == 0,
                "CSX 字面 Talk/Mess 或 MIO 引用未通过核验。" + string.Join(" / ", report.Pending));
            var line = project.Lines.Single();
            var voice = Asset(project, "sound/a001.mio");
            var use = project.Document.ScriptResourceUses!.Single();
            int talk = script.AsSpan().IndexOf(new byte[] { 8, 5, 2, 0, 0, 0, 4, 0, 0, 0, 0x54, 0, 0x61, 0, 0x6c, 0, 0x6b, 0 });
            int mess = script.AsSpan().IndexOf(new byte[] { 8, 5, 1, 0, 0, 0, 4, 0, 0, 0, 0x4d, 0, 0x65, 0, 0x73, 0, 0x73, 0 });
            Require(line.Speaker == "明" && line.Original == "灯台へ。\n波が見えた。" && line.ScriptOffset == mess &&
                line.VoiceCall is { Reference: "sound/a001.mio", Operation: "Cotopha Talk", ByteOffset: int offset } && offset == talk &&
                line.VoicePaths.SequenceEqual([voice.RawPath]) && use.AssetId == voice.Id && use.ByteOffset == talk && use.Category == "语音",
                "CSX 反向字面参数、相邻台词、原始字节定位或 MIO 用途不符。");
            Require(ProjectOrganizer.Run(project).Issues.Count == 0 && voice.BrowseCategory == "语音" &&
                voice.CategoryEvidence.Contains("Cotopha Talk", StringComparison.Ordinal), "整理时未保留 CSX 语音证据。");
            var reopened = ProjectRepository.Open(project.Root);
            Require(reopened.Lines.Single().VoicePaths.SequenceEqual([voice.RawPath]), "重开后字面 CSX 语音绑定丢失。");
            byte[] edited = (byte[])script.Clone();
            edited[talk] ^= 1;
            File.WriteAllBytes(Asset(reopened, "scene.csx").RawPath, edited);
            var drifted = ProjectRepository.Open(project.Root);
            Require(drifted.Lines.Single().VoicePaths.Count == 0, "已修改的 CSX 原件重开后保留了语音绑定。");
            ResourceGroups.Apply(drifted);
            Require(Asset(drifted, "sound/a001.mio").CategoryEvidence.Length == 0,
                "已修改的 CSX 原件重开后保留了语音分类证据。");
        });

        test("Cotopha CSX 的动态、分支及重名语音保持待核", () =>
        {
            string game = Path.Combine(root, "EntisCsxUncertain", "game");
            WriteNoa(game, "script.noa", [
                new("dynamic.csx", Csx("id", voiceMode: 5)),
                new("flow.csx", Csx("sound/a001.mio", branch: true)),
                new("literal.csx", Csx("sound/a001.mio")),
            ]);
            var tracks = new NoaEntry[] { new("sound", new NoaEntry[] { new("a001.mio", Mio()) }) };
            WriteNoa(game, "first.noa", tracks);
            WriteNoa(game, "second.noa", tracks);
            var project = Extract(game);
            var report = ProjectTextService.Run(project);
            Require(report.ParsedScripts == 2 && report.FailedScripts == 1 && report.VoiceBindings == 0 &&
                report.Pending.Any(row => row.Contains("dynamic.csx", StringComparison.Ordinal)) &&
                report.Pending.Any(row => row.Contains("flow.csx", StringComparison.Ordinal)) &&
                project.Lines.Any(row => row.VoiceStatus == "ambiguous-reference") &&
                project.Document.ScriptResourceUses is not { Count: > 0 }, "CSX 动态、分支或重名引用获得了资源角色证据。");
        });

        test("Entis NOA 保留 ERI、双帧动画和 MIO 原件及预览指纹", () =>
        {
            string game = Path.Combine(root, "EntisMedia", "game");
            CreateGame(game);
            var project = Extract(game);
            ProjectTextService.Run(project);
            Require(ProjectOrganizer.Run(project).Issues.Count == 0, "整理 NOA 母件或派生预览失败。");
            var reopened = ProjectRepository.Open(project.Root);

            var still = Asset(reopened, "art/single.eri");
            var animation = Asset(reopened, "art/motion.eri");
            var audio = Asset(reopened, "sound/a001.mio");
            RequireOriginal(still, Eri(false));
            RequireOriginal(animation, Eri(true));
            RequireOriginal(audio, Mio());
            RequirePreview(still, ".png");
            RequirePreview(audio, ".wav");
            Require(new ScriptAudioProof(reopened.Root, default).IsVerified(audio), "MIO 原件与 WAV 预览未获得音频载荷核验。");
            var frames = animation.HgFrames ?? [];
            Require(frames.Count == 2 && frames.Select(frame => frame.Sha256).Distinct().Count() == 2,
                "ERI 文件的原始帧与差量帧未分别导出或像素相同。");
            foreach (var frame in frames)
            {
                string framePath = SafeFiles.Child(reopened.Root, frame.Path);
                Require(framePath.EndsWith(".png", StringComparison.OrdinalIgnoreCase) &&
                    SafeFiles.HashFile(framePath) == frame.Sha256 && new FileInfo(framePath).Length == frame.Bytes,
                    "ERI 动画帧预览内容或指纹缺失。");
            }
            Require(reopened.Document.ScriptResourceUses is not { Count: > 0 } &&
                reopened.Assets.Where(asset => asset.Kind is "audio" or "image").All(asset => asset.CategoryEvidence.Length == 0),
                "媒体名或 XML 未知命令被当成资源角色证据。");

            string deltaPath = SafeFiles.Child(reopened.Root, frames[1].Path);
            var delta = WrappedPictures.DecodePngPixels(File.ReadAllBytes(deltaPath), default);
            Require(delta.Width == 1 && delta.Height == 1 && delta.Bgra.SequenceEqual(new byte[] { 1, 0, 0, 255 }) &&
                StaticScenarioEvidence.VerifyImage(reopened, animation, default), "差量帧像素不符或全帧图像核验失败。");
            byte[] edited = File.ReadAllBytes(deltaPath);
            edited[^1] ^= 1;
            File.WriteAllBytes(deltaPath, edited);
            Require(!StaticScenarioEvidence.VerifyImage(reopened, animation, default), "第二帧被修改后母件仍通过图像核验。");

            var organized = ProjectOrganizer.Run(reopened);
            string outputRoot = Path.Combine(reopened.Root, ProjectOrganizer.Folder);
            var manifest = DataJson.ReadLines<System.Text.Json.JsonElement>(Path.Combine(outputRoot, "资源清单.jsonl"))
                .Where(row => row.GetProperty("id").GetString()!.StartsWith(animation.Id, StringComparison.Ordinal)).ToArray();
            Require(organized.Issues.Any(issue => issue.Contains("图像帧", StringComparison.Ordinal)) && manifest.Length == 1 &&
                manifest[0].GetProperty("category").GetString() == "待解码资源" &&
                manifest[0].GetProperty("output").GetString() is { } originalCopy &&
                originalCopy.EndsWith(".eri", StringComparison.OrdinalIgnoreCase) &&
                SafeFiles.HashFile(SafeFiles.Child(outputRoot, originalCopy)) == animation.Sha256,
                "篡改派生帧后整理应仅发布通过原件指纹的 ERI。");
        });

        test("Entis MIO 载荷核验分别拒绝被修改的原件和 WAV 预览", () =>
        {
            string game = Path.Combine(root, "EntisMioFingerprint", "game");
            CreateGame(game);
            var project = Extract(game);
            var audio = Asset(ProjectRepository.Open(project.Root), "sound/a001.mio");
            Require(new ScriptAudioProof(project.Root, default).IsVerified(audio), "基线 MIO 音频核验失败。");

            byte[] preview = File.ReadAllBytes(audio.PreviewPath);
            byte[] editedPreview = (byte[])preview.Clone();
            editedPreview[^1] ^= 1;
            File.WriteAllBytes(audio.PreviewPath, editedPreview);
            Require(!new ScriptAudioProof(project.Root, default).IsVerified(audio), "相同长度的 WAV 编辑未被指纹拒绝。");
            File.WriteAllBytes(audio.PreviewPath, preview);

            byte[] raw = File.ReadAllBytes(audio.RawPath);
            raw[^1] ^= 1;
            File.WriteAllBytes(audio.RawPath, raw);
            Require(!new ScriptAudioProof(project.Root, default).IsVerified(audio), "相同长度的 MIO 原件编辑未被指纹拒绝。");
        });

        test("Entis NOA 内多行 ERI 的预览按对齐步幅读取差量像素", () =>
        {
            string game = Path.Combine(root, "EntisEriStride", "game");
            byte[] source = Eri([("ImageFrm", EriBase), ("DiffeFrm", EriDelta)], height: 2);
            WriteNoa(game, "data.noa", [new("motion.eri", source)]);
            var project = Extract(game);
            var animation = Asset(project, "motion.eri");
            var frames = animation.HgFrames ?? [];
            Require(frames.Count == 2, "多行 ERI 的帧没有完整导出。");
            var delta = WrappedPictures.DecodePngPixels(File.ReadAllBytes(SafeFiles.Child(project.Root, frames[1].Path)), default);
            Require(delta.Width == 1 && delta.Height == 2 &&
                delta.Bgra.SequenceEqual(new byte[] { 1, 0, 0, 255, 1, 0, 0, 255 }), "ERI 第二行采样混入了行填充字节。");
        });

        test("Entis NOA 内 ERI 的起始差量帧缺少基准时保留原件", () =>
        {
            string game = Path.Combine(root, "EntisEriNoBase", "game");
            byte[] source = Eri([("DiffeFrm", EriDelta), ("ImageFrm", EriBase)]);
            WriteNoa(game, "data.noa", [new("motion.eri", source)]);
            var animation = Asset(Extract(game), "motion.eri");
            RequireOriginal(animation, source);
            Require(animation.Kind == "other" && animation.HgFrames == null && animation.PreviewPath.Length == 0 &&
                animation.Error.Contains("基准", StringComparison.Ordinal), "缺少基准的 ERI 差量帧获得了预览。");
        });

        test("Entis NOA 内索引 ERI 的预览要求首帧之后的调色板一致", () =>
        {
            string game = Path.Combine(root, "EntisEriPalette", "game");
            byte[] indexedImage = [1, 0, 0, 0, 0x28];
            byte[] red = [0, 0, 255, 0], blue = [255, 0, 0, 0];
            byte[] stable = Eri([("Palette ", red), ("ImageFrm", indexedImage),
                ("Palette ", red), ("ImageFrm", indexedImage)], bits: 8);
            byte[] changed = Eri([("Palette ", red), ("ImageFrm", indexedImage),
                ("Palette ", blue), ("ImageFrm", indexedImage)], bits: 8);
            WriteNoa(game, "data.noa", [new("stable.eri", stable), new("changed.eri", changed)]);
            var project = Extract(game);
            var supported = Asset(project, "stable.eri");
            var frames = supported.HgFrames ?? [];
            Require(frames.Count == 2 && frames.All(frame => WrappedPictures.DecodePngPixels(
                File.ReadAllBytes(SafeFiles.Child(project.Root, frame.Path)), default).Bgra
                .SequenceEqual(new byte[] { 0, 0, 255, 255 })), "固定调色板图像的颜色未保留。");
            var uncertain = Asset(project, "changed.eri");
            RequireOriginal(uncertain, changed);
            Require(uncertain.Kind == "other" && uncertain.HgFrames == null && uncertain.PreviewPath.Length == 0 &&
                uncertain.Error.Contains("调色板", StringComparison.Ordinal), "调色板变化的 ERI 获得了无法核验的预览。");
        });

        test("Entis 旧 NOA 项目核验档案指纹后仅补收散装 SRCXML", () =>
        {
            string game = Path.Combine(root, "EntisLegacy", "game");
            CreateGame(game);
            string loose = Path.Combine(game, "loose.srcxml");
            File.WriteAllText(loose, "<xscript><code><msg text=\"散装シナリオ\"/></code></xscript>", Utf8);
            var candidate = Candidate(game);
            Require(candidate.LooseScenarios.Contains(loose, StringComparer.OrdinalIgnoreCase), "散装 SRCXML 未归入已知 NOA 入口。");
            candidate.LooseScenarios.Clear();
            var old = new ExtractionService().Extract(candidate, Path.Combine(Path.GetDirectoryName(game)!, "output"));
            old.Document.StaticScenarioLooseCollected = false;
            ProjectOrganizer.Run(old);
            var index = old.Assets.ToDictionary(asset => asset.Id, asset => asset.Sha256);
            var reopened = ProjectRepository.Open(old.Root);
            var report = ProjectTextService.Run(reopened);
            Require(report.ParsedScripts == 2 && report.Errors.Count == 0 &&
                reopened.Assets.Any(asset => asset.Id == "loose.srcxml" && asset.IsLooseScenario) &&
                reopened.Lines.Any(line => line.Original == "散装シナリオ"), "旧项目没有补收同作 SRCXML。");
            Require(index.All(row => SafeFiles.HashFile(reopened.Assets.Single(asset => asset.Id == row.Key).RawPath) == row.Value),
                "旧项目补收改写了已导出的原件。");
        });
    }

    private static GameCandidate Candidate(string folder) => new GameScanner().Scan(folder).Candidates
        .Single(item => item.EngineId == "catalog-archives" && item.CanExtract);

    private static ProjectSession Extract(string folder) => new ExtractionService().Extract(Candidate(folder),
        Path.Combine(Path.GetDirectoryName(folder)!, "output"));

    private static AssetRecord Asset(ProjectSession project, string member) => project.Assets.Single(asset => asset.ParentResource == null &&
        (asset.ArchiveMember ?? asset.OriginalName ?? asset.Name).Replace('\\', '/') == member);

    private static void RequireOriginal(AssetRecord asset, byte[] expected) =>
        Require(File.ReadAllBytes(asset.RawPath).SequenceEqual(expected) && SafeFiles.HashFile(asset.RawPath) == asset.Sha256,
            asset.Id + " 的原件内容与指纹不符。");

    private static void RequirePreview(AssetRecord asset, string extension) =>
        Require(asset.CanPreview && asset.PreviewPath.EndsWith(extension, StringComparison.OrdinalIgnoreCase) &&
            SafeFiles.HashFile(asset.PreviewPath) == asset.PreviewSha256 && new FileInfo(asset.PreviewPath).Length == asset.PreviewByteLength,
            asset.Id + " 的预览内容或指纹缺失。");

    private static void Require(bool condition, string reason)
    {
        if (!condition) throw new InvalidDataException(reason);
    }

    private sealed record NoaEntry(string Name, byte[]? Data, NoaEntry[]? Children)
    {
        internal NoaEntry(string name, byte[] data) : this(name, data, null) { }
        internal NoaEntry(string name, NoaEntry[] children) : this(name, null, children) { }
    }

    private static void WriteNoa(string folder, string name, NoaEntry[] entries)
    {
        Directory.CreateDirectory(folder);
        using var writer = new BinaryWriter(File.Create(Path.Combine(folder, name)));
        EntisHeader(writer, 0x02000400, "Entis Binary Archive");
        WriteDirectory(writer, entries);
        PatchLength(writer, 56, writer.BaseStream.Position - 64);
    }

    private static void WriteDirectory(BinaryWriter writer, NoaEntry[] entries)
    {
        long start = writer.BaseStream.Position;
        writer.Write("DirEntry"u8);
        writer.Write(0L);
        writer.Write(entries.Length);
        var offsets = new List<long>();
        foreach (var entry in entries)
        {
            writer.Write((long)(entry.Data?.Length ?? 0));
            writer.Write(entry.Children == null ? 0 : 0x10);
            writer.Write(0);
            offsets.Add(writer.BaseStream.Position);
            writer.Write(0L);
            writer.Write(0L);
            writer.Write(0);
            var fileName = Encoding.ASCII.GetBytes(entry.Name + '\0');
            writer.Write(fileName.Length);
            writer.Write(fileName);
        }
        PatchLength(writer, start + 8, writer.BaseStream.Position - start - 16);
        for (int i = 0; i < entries.Length; i++)
        {
            long member = writer.BaseStream.Position;
            PatchLength(writer, offsets[i], member - start);
            writer.Write("filedata"u8);
            writer.Write((long)(entries[i].Data?.Length ?? 0));
            if (entries[i].Children is { } children)
            {
                WriteDirectory(writer, children);
                PatchLength(writer, member + 8, writer.BaseStream.Position - member - 16);
            }
            else writer.Write(entries[i].Data!);
        }
    }

    private static void PatchLength(BinaryWriter writer, long offset, long value)
    {
        long end = writer.BaseStream.Position;
        writer.BaseStream.Position = offset;
        writer.Write(value);
        writer.BaseStream.Position = end;
    }

    private static byte[] Eri(bool multiple) => Eri(multiple ? [("ImageFrm", EriBase), ("DiffeFrm", EriDelta)] : [("ImageFrm", EriBase)]);

    private static byte[] Eri((string Type, byte[] Data)[] sections, int height = 1, int bits = 24)
    {
        int frameCount = sections.Count(section => section.Type is "ImageFrm" or "DiffeFrm");
        using var body = new MemoryStream();
        using var writer = new BinaryWriter(body);
        EntisHeader(writer, 0x03000100, frameCount > 1 ? "Moving Entis Image" : "Entis Rasterized Image");
        WriteSection(writer, "Header  ", child =>
        {
            WriteSection(child, "FileHdr ", fields =>
            {
                fields.Write(0x20100);
                fields.Write(0L);
                fields.Write(frameCount);
                fields.Write(40);
            });
            WriteSection(child, "ImageInf", fields =>
            {
                fields.Write(0x20200);
                fields.Write(0x03020000);
                fields.Write(-1);
                fields.Write(bits == 8 ? 2 : 1);
                fields.Write(1);
                fields.Write(-height);
                fields.Write(bits);
                fields.Write(new byte[24]);
                fields.Write(1);
                fields.Write(new byte[12]);
            });
        });
        WriteSection(writer, "Stream  ", child =>
        {
            foreach (var section in sections)
                WriteSection(child, section.Type, fields => fields.Write(section.Data));
        });
        PatchLength(writer, 56, body.Position - 64);
        return body.ToArray();
    }

    private static byte[] Mio()
    {
        using var body = new MemoryStream();
        using var writer = new BinaryWriter(body);
        EntisHeader(writer, 0x03000100, "Music Interleaved");
        WriteSection(writer, "Header  ", child => WriteSection(child, "SoundInf", fields =>
        {
            fields.Write(0x20100);
            fields.Write(0x03020000);
            fields.Write(-4);
            fields.Write(1);
            fields.Write(8000);
            fields.Write(0L);
            fields.Write(8);
            fields.Write(0);
            fields.Write(8);
        }));
        WriteSection(writer, "Stream  ", child => WriteSection(child, "SoundStm", fields =>
        {
            fields.Write(new byte[] { 1, 1, 0, 0 });
            fields.Write(8);
            fields.Write(new byte[] { 0x00, 0xa8 });
        }));
        PatchLength(writer, 56, body.Position - 64);
        return body.ToArray();
    }

    private static byte[] Csx(string voice, byte voiceMode = 0, bool branch = false)
    {
        using var body = new MemoryStream();
        using var writer = new BinaryWriter(body);
        EntisHeader(writer, uint.MaxValue, "Cotopha Image file");
        WriteSection(writer, "image   ", image =>
        {
            image.Write((byte)4);
            Wide(image, "harbor");
            image.Write(0);
            Load(image, "明");
            Load(image, voice, voiceMode);
            Call(image, "Talk", 2);
            if (branch)
            {
                image.Write(new byte[] { 7, 0 });
                image.Write(0);
            }
            Load(image, "灯台へ。／");
            Call(image, "Mess", 1);
            Load(image, "波が見えた。");
            Call(image, "Mess", 1);
            image.Write(new byte[] { 9, 0 });
        });
        WriteSection(writer, "function", fields =>
        {
            fields.Write(0);
            fields.Write(0);
            fields.Write(1);
            fields.Write(0);
            Wide(fields, "harbor");
        });
        WriteSection(writer, "global  ", fields => fields.Write(0));
        WriteSection(writer, "data    ", fields => fields.Write(0));
        WriteSection(writer, "linkinf ", fields => fields.Write(new byte[16]));
        PatchLength(writer, 56, body.Position - 64);
        return body.ToArray();

        static void Wide(BinaryWriter target, string value)
        {
            target.Write(value.Length);
            target.Write(Encoding.Unicode.GetBytes(value));
        }

        static void Load(BinaryWriter target, string value, byte mode = 0)
        {
            target.Write(new byte[] { 2, mode, 6 });
            Wide(target, value);
        }

        static void Call(BinaryWriter target, string name, int argc)
        {
            target.Write(new byte[] { 8, 5 });
            target.Write(argc);
            Wide(target, name);
            target.Write((byte)1);
        }
    }

    private static void EntisHeader(BinaryWriter writer, uint id, string description)
    {
        writer.Write("Entis\x1a\0\0"u8);
        writer.Write(id);
        writer.Write(0);
        writer.Write(Encoding.ASCII.GetBytes(description.PadRight(40, '\0')));
        writer.Write(0L);
    }

    private static void WriteSection(BinaryWriter writer, string name, Action<BinaryWriter> write)
    {
        using var body = new MemoryStream();
        using var child = new BinaryWriter(body);
        write(child);
        writer.Write(Encoding.ASCII.GetBytes(name));
        writer.Write(body.Length);
        writer.Write(body.ToArray());
    }
}
