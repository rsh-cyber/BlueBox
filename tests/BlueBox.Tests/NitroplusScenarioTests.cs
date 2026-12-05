using System.IO;
using System.Text;
using BlueBox.Core;
using BlueBox.Desktop;

internal static class NitroplusScenarioTests
{
    private static readonly Encoding Utf8 = new UTF8Encoding(true, true);
    private static readonly Encoding Utf16 = new UnicodeEncoding(false, true, true);
    private static readonly byte[] Png = PgdPng.Encode(new() { Width = 1, Height = 1, Bgra = [16, 64, 192, 255] });

    private static readonly string MainScript = """
        // 橋の案内
        chapter main
        {
            CreateSound("music", BGM, "media/m00.wav");
            CreateSound("click", SE, "media/s00.wav");
            CreateSound("sample", Voice, "media/v00.wav");
            CreateName("menu");
            CreateChoice("menu/pick");
            CreateTexture("menu/pick/MouseUsual/icon", 10, 0, 0, "media/i00.png");
            CreateClipTexture("menu/pick/MouseOver/icon", 10, 0, 0, 0, 0, 1, 1, "media/i01.png");
            CreateTexture("scene", 0, 0, 0, "media/bg_like.png");
            <PRE @box01>
            [text001]
            // CreateSound("fake", SE, "media/v00.wav"); <voice name="fake" src="media/v00.wav">
            <voice name="案内人" class="Guide" src="voice/line">
            <U>向こう岸へ。</U>

            波が見える。
            </PRE>
        }
        """.ReplaceLineEndings("\r\n");

    private static readonly string LooseScript = """
        scene side
        {
            <pre box02>
            [text002]<voice name="店員" src="line/extra.wav">お待たせ。
            </pre>
        }
        """.ReplaceLineEndings("\r\n");

    internal static void CreateGame(string folder)
    {
        Directory.CreateDirectory(folder);
        WriteNpa(folder, "scene.npa",
            ("nss/main.nss", Bytes(Utf8, MainScript)), ("media/m00.wav", DemoData.Tone()),
            ("media/s00.wav", DemoData.Tone()), ("media/v00.wav", DemoData.Tone()),
            ("voice/line.ogg", ValkyriaEvidenceTests.CopyVorbisTone()), ("media/i00.png", Png),
            ("media/i01.png", Png), ("media/bg_like.png", Png));
        WriteLoose(folder, "nss/side.nss", Bytes(Utf16, LooseScript));
        WriteLoose(folder, "line/extra.wav", DemoData.Tone());
    }

    internal static void Run(string root, Action<string, Action> test)
    {
        test("Nitroplus NPA 与散装 NSS 留存台词、原始字节偏移及静态媒体证据", () =>
        {
            string game = Path.Combine(root, "NitroplusScenario", "game");
            CreateGame(game);
            var project = Extract(game);
            var report = ProjectTextService.Run(project);
            Require(report.Errors.Count == 0 && report.ParsedScripts == 2 && report.FailedScripts == 0,
                $"应读到档内和散装剧本。已解析 {report.ParsedScripts}，失败 {report.FailedScripts}。{string.Join(" / ", report.Pending)}");
            Require(project.Lines.Count == 3 && report.VoiceBindings == 2,
                "段落边界、注释过滤或逐句语音数量有误。");
            var line = Find(project, "向こう岸へ。");
            Require(line.Speaker == "案内人" && line.NativeSection == "text001" &&
                line.NativeSectionEvidence?.Contains("@box01", StringComparison.Ordinal) == true &&
                line.VoicePaths.SequenceEqual([Asset(project, "voice/line.ogg").RawPath]), "档内逐句语音或说话人证据缺失。");
            CheckOffset(line, MainScript, Utf8, "向こう岸へ。", "<voice name=\"案内人\"");

            var loose = Find(project, "お待たせ。");
            Require(loose.Speaker == "店員" && loose.VoicePaths.SequenceEqual([Asset(project, "line/extra.wav").RawPath]) &&
                Asset(project, "nss/side.nss").IsLooseScenario, "散装 UTF-16LE 剧本和散装语音的归属丢失。");
            CheckOffset(loose, LooseScript, Utf16, "お待たせ。", "<voice");
            Require(Find(project, "波が見える。").VoicePaths.Count == 0, "语音跨越段落。");

            Require(ProjectOrganizer.Run(project).Issues.Count == 0, "静态整理出现错误。");
            CheckUse(project, "media/m00.wav", "音乐", "CreateSound", "media/m00.wav", "CreateSound(\"music\"");
            CheckUse(project, "media/s00.wav", "音效", "CreateSound", "media/s00.wav", "CreateSound(\"click\"");
            CheckUse(project, "media/v00.wav", "语音", "CreateSound", "media/v00.wav", "CreateSound(\"sample\"");
            CheckUse(project, "voice/line.ogg", "语音", "voice", "voice/line", "<voice name=\"案内人\"");
            CheckUse(project, "media/i00.png", "界面", "CreateTexture", "media/i00.png", "CreateTexture(\"menu/pick/MouseUsual");
            CheckUse(project, "media/i01.png", "界面", "CreateClipTexture", "media/i01.png", "CreateClipTexture(");
            Require(Uses(project, "media/bg_like.png").Length == 0 && Asset(project, "media/bg_like.png").BrowseCategory == "其他图像",
                "普通纹理按文件名推断了图像角色。");

            string indexHash = project.Document.CategoryIndexHash;
            string dialogueHash = project.Document.DialogueHash;
            var reopened = ProjectRepository.Open(project.Root);
            Require(ProjectOrganizer.Run(reopened).Issues.Count == 0 && reopened.Document.CategoryIndexHash == indexHash &&
                reopened.Document.DialogueHash == dialogueHash && Find(reopened, line.Original).VoicePaths.SequenceEqual(line.VoicePaths),
                "重开后的分类、台词或音轨证据发生变化。");
        });

        test("Nitroplus 严格 CP932 保留多字节字符和值的物理偏移", () =>
        {
            string game = Path.Combine(root, "NitroplusCp932", "game");
            Directory.CreateDirectory(game);
            const string text = """
                // 表示：CP932
                scene 桟橋
                {
                    <PRE @box>
                    [text001]
                    <voice name="凪" src="voice/a.wav">表へ行こう。
                    </PRE>
                }
                """;
            Encoding encoding = Encoding.GetEncoding(932, EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback);
            WriteNpa(game, "scene.npa", ("scene.nss", Bytes(encoding, text)), ("voice/a.wav", DemoData.Tone()));
            var project = Extract(game);
            Require(ProjectTextService.Run(project).VoiceBindings == 1, "严格 CP932 剧本未绑定静态语音。");
            CheckOffset(Find(project, "表へ行こう。"), text, encoding, "表へ行こう。", "<voice");
        });

        test("Nitroplus 路径表达式、宽松媒体语义和不相邻用途保持待核", () =>
        {
            string game = Path.Combine(root, "NitroplusAmbiguous", "game");
            Directory.CreateDirectory(game);
            const string text = """
                function test("media/a.wav")
                {
                    CreateSound("dynamicParameter", BGM, "media/a.wav");
                }
                scene demo
                {
                    /* <PRE @box> [text000] 注释中的伪台词。 </PRE> */
                    CreateSound("dynamic", BGM, "media/" + $name);
                    CreateSound("sysvar", BGM, "$name");
                    CreateSound("wrong", "media/a.wav", SE);
                    Record(CreateSound("nested", SE, "media/a.wav"));
                    SetStream("media/a.wav", 0);
                    if (true) Elsewhere() { CreateSound("badGraph", BGM, "media/a.wav"); }
                    CreateChoice("pick");
                    Delete("pick");
                    CreateTexture("pick/MouseUsual/icon", 0, 0, 0, "media/i.png");
                    if ($branch) { CreateChoice("outside"); }
                    CreateTexture("outside/MouseUsual/icon", 0, 0, 0, "media/i.png");
                    <PRE @box>
                    [text001]
                    <voice name="春" src="$name">動的な声。

                    <voice name="春" src="media/a.wav"><voice name="春" src="media/a.wav">二つの声。

                    <voice name="春" src="media/a.wav">

                    離れた声。

                    <voice name="春" src="media/a.wav" mode="off">停止。

                    <voice name="春" src="media/a.wav">前。<k>後。
                    </PRE>
                    <PRE @box>
                    [text002]
                    <voice name="春" src="../media/a.wav">無効な道。
                    </PRE>
                    CreateSound("sample", Voice, "media/free.wav");
                    <PRE @box>
                    [text003]
                    無関係。
                    </PRE>
                }
                """;
            WriteNpa(game, "scene.npa", ("scene.nss", Encoding.UTF8.GetBytes(text)), ("media/a.wav", DemoData.Tone()),
                ("media/i.png", Png), ("media/free.wav", DemoData.Tone()));
            var project = Extract(game);
            var report = ProjectTextService.Run(project);
            Require(report.ParsedScripts == 1 && report.Errors.Count == 0 && report.Pending.Count > 0, "动态与缺少角色证明的调用未保留待核。");
            Require(project.Lines.Count == 8 && report.VoiceBindings == 1 &&
                Find(project, "前。").VoicePaths.Count == 1 &&
                Find(project, "動的な声。") is { Speaker: "春", VoiceCall: null } &&
                project.Lines.Where(line => line.Original != "前。").All(line => line.VoicePaths.Count == 0),
                "歧义、停止指令或相邻代码越过了逐句静态语音边界。");
            Require(Uses(project, "media/a.wav") is [{ Category: "语音" }] &&
                Uses(project, "media/free.wav") is [{ Category: "语音", Operation: "CreateSound" }] &&
                Uses(project, "media/i.png").Length == 0, "动态、歧义或缺少控件用途证据的引用被分类。");
        });

        test("Nitroplus 静态路径要求档内与散装来源唯一并保留冲突音频用途", () =>
        {
            string game = Path.Combine(root, "NitroplusDuplicates", "game");
            Directory.CreateDirectory(game);
            const string text = """
                chapter main {
                    CreateSound("effect", SE, "media/shared.wav");
                    <PRE @box>
                    [text1]
                    <voice name="凪" src="media/shared.wav">音が重なる。

                    <voice name="凪" src="media/duplicate.wav">原件が二つある。
                    </PRE>
                }
                """;
            WriteNpa(game, "scene.npa", ("scene.nss", Encoding.UTF8.GetBytes(text)), ("media/shared.wav", DemoData.Tone()),
                ("media/duplicate.wav", DemoData.Tone()));
            WriteLoose(game, "media/duplicate.wav", DemoData.Tone());
            var project = Extract(game);
            var report = ProjectTextService.Run(project);
            Require(report.ParsedScripts == 1 && report.VoiceBindings == 0 && project.Lines.Count == 2 &&
                project.Lines.All(line => line.VoiceStatus == "ambiguous-reference") &&
                Uses(project, "media/shared.wav").Select(use => use.Category).ToHashSet().SetEquals(["音效", "语音"]) &&
                project.Document.ScriptResourceUses?.Any(use => use.Reference == "media/duplicate.wav") != true,
                "重复来源或同一音频的冲突用途取得了逐句配音。");
            var shared = Asset(project, "media/shared.wav");
            Require(ProjectOrganizer.Run(project).Issues.Count == 0 && shared.BrowseCategory == "其他音频" &&
                shared.CategoryEvidence.Contains("音效由", StringComparison.Ordinal) &&
                shared.CategoryEvidence.Contains("语音由", StringComparison.Ordinal), "多用途音频角色丢失。");
        });

        if (VideoTests.Tool("ffmpeg") is { } ffmpeg && VideoTests.Tool("ffprobe") != null)
        {
            test("Nitroplus CreateMovie 仅为已核验的视频原件保留字节位置和用途", () =>
            {
                string game = Path.Combine(root, "NitroplusMovie", "game");
                Directory.CreateDirectory(game);
                string sample = Path.Combine(Path.GetDirectoryName(game)!, "generated.mpg");
                VideoTests.ProcessOutput(ffmpeg, "-nostdin", "-v", "error", "-y", "-f", "lavfi", "-i",
                    "color=c=blue:size=32x32:rate=25", "-t", "0.2", "-an", "-c:v", "mpeg1video", sample);
                const string text = """
                    // 片頭
                    chapter main {
                        CreateMovie("opening", 5, Center, Middle, false, false, "media/clip.mpg");
                        CreateMovie("bad", 5, 0, 0, false, false, "media/bad.mpg", true);
                    }
                    """;
                WriteNpa(game, "scene.npa", ("scene.nss", Bytes(Utf8, text)),
                    ("media/clip.mpg", File.ReadAllBytes(sample)), ("media/bad.mpg", "#EXTM3U\nfile.mpg"u8.ToArray()));
                var project = Extract(game);
                var report = ProjectTextService.Run(project);
                var valid = Asset(project, "media/clip.mpg");
                Require(report.ParsedScripts == 1 && report.Errors.Count == 0 &&
                    Uses(project, "media/clip.mpg") is [{ Category: "视频", Operation: "CreateMovie", Reference: "media/clip.mpg" } use] &&
                    use.ByteOffset == Offset(text, Utf8, "CreateMovie(\"opening\"") &&
                    Uses(project, "media/bad.mpg").Length == 0, "视频原件或伪装载荷未得到正确核验。");
                var organized = ProjectOrganizer.Run(project);
                Require(organized.VideoMp4 == 1 && organized.VideoFailed == 1 &&
                    organized.Issues is [var issue] && issue.StartsWith("media/bad.mpg", StringComparison.Ordinal) &&
                    valid.CategoryEvidence.Contains("CreateMovie", StringComparison.Ordinal), "视频分类缺少静态引用或伪装载荷被导出。");
                FlipByte(valid.RawPath, 0);
                var reopen = ProjectRepository.Open(project.Root);
                ResourceGroups.Apply(reopen);
                Require(!Asset(reopen, "media/clip.mpg").CategoryEvidence.Contains("CreateMovie", StringComparison.Ordinal),
                    "视频原件发生变化后仍保留静态分类证据。");
            });
        }

        test("Nitroplus 拒绝破损编码、二进制和未闭合 NSS", () =>
        {
            string game = Path.Combine(root, "NitroplusInvalid", "game");
            Directory.CreateDirectory(game);
            const string valid = "scene x {\n<PRE @box>\n[text]\n決して読まない。\n</PRE>\n}";
            WriteNpa(game, "scene.npa",
                ("bad-bom.nss", [.. Bytes(Utf8, valid), 0x81]),
                ("bad-cp.nss", [.. "scene x {}\n"u8, 0x82]),
                ("bad-utf16.nss", [.. Bytes(Utf16, valid), 0x00, 0xdc]),
                ("binary.nss", [0x01, 0, 0x83, 0xff, 0, 0x10]),
                ("broken.nss", Encoding.UTF8.GetBytes(valid.Replace("</PRE>", "", StringComparison.Ordinal))),
                ("stray.nss", Encoding.UTF8.GetBytes("<PRE @box>\n[text]\n偽の型。\n</PRE>")));
            var project = Extract(game);
            var report = ProjectTextService.Run(project);
            Require(report.ScriptFiles == 6 && report.FailedScripts == 6 && report.ParsedScripts == 0 &&
                report.Pending.Count >= 6 && report.Errors.Count == 0 && project.Lines.Count == 0 &&
                project.Document.ScriptResourceUses is null, "破损脚本没有完整进入待核。");
        });

        test("Nitroplus 旧项目补收仅来自已核验入口的脚本并保留原件", () =>
        {
            string game = Path.Combine(root, "NitroplusUpgrade", "game");
            CreateGame(game);
            var candidate = Candidate(game);
            candidate.LooseScenarios.Clear();
            var project = new ExtractionService().Extract(candidate, Path.Combine(Path.GetDirectoryName(game)!, "project"));
            project.Document.StaticScenarioLooseCollected = false;
            Require(ProjectOrganizer.Run(project).Issues.Count == 0, "旧项目导出失败。");
            var originals = project.Assets.ToDictionary(asset => asset.Id, asset => asset.Sha256);

            var reopened = ProjectRepository.Open(project.Root);
            Require(ProjectTextService.NeedsVoiceUpgrade(reopened), "旧项目没有进入静态文本升级。");
            var report = ProjectTextService.Run(reopened);
            Require(report.Errors.Count == 0 && !ProjectTextService.NeedsVoiceUpgrade(reopened) &&
                Asset(reopened, "nss/side.nss").IsLooseScenario && report.VoiceBindings == 2 &&
                reopened.Assets.Where(asset => originals.ContainsKey(asset.Id)).All(asset => SafeFiles.HashFile(asset.RawPath) == originals[asset.Id]),
                "迁移漏收剧本、漏绑语音或改变了已导出原件。");
        });

        test("Nitroplus 重开时重新核验 NSS、媒体载荷和用途", () =>
        {
            string game = Path.Combine(root, "NitroplusDrift", "game");
            CreateGame(game);
            var project = Extract(game);
            Require(ProjectTextService.Run(project).VoiceBindings == 2 && ProjectOrganizer.Run(project).Issues.Count == 0,
                "指纹漂移试验的基线不存在。");
            var picture = Asset(project, "media/i00.png");
            FlipByte(picture.RawPath, picture.DecodedSize - 1);
            var editedImage = ProjectRepository.Open(project.Root);
            ResourceGroups.Apply(editedImage);
            Require(editedImage.Lines.Count(line => line.VoicePaths.Count > 0) == 2 &&
                !Asset(editedImage, "media/i00.png").CategoryEvidence.Contains("CreateTexture", StringComparison.Ordinal) &&
                Asset(editedImage, "media/i01.png").CategoryEvidence.Contains("CreateClipTexture", StringComparison.Ordinal),
                "重开时应撤销被编辑图像的用途并保留通过核验的同组资源。");
            FlipByte(Asset(project, "nss/main.nss").RawPath, Utf8.GetPreamble().Length);
            var audio = Asset(project, "line/extra.wav");
            FlipByte(audio.RawPath, audio.DecodedSize - 1);
            var reopened = ProjectRepository.Open(project.Root);
            ResourceGroups.Apply(reopened);
            Require(reopened.Lines.Count == 3 && reopened.Lines.All(line => line.VoicePaths.Count == 0) &&
                !Asset(reopened, "media/m00.wav").CategoryEvidence.Contains("CreateSound", StringComparison.Ordinal) &&
                !Asset(reopened, "line/extra.wav").CategoryEvidence.Contains("<voice>", StringComparison.Ordinal) &&
                ProjectTextService.Run(reopened).Errors.Count > 0 && reopened.Lines.Count == 3,
                "重开仍信任篡改载荷，或重算时覆盖原有台词。");
        });
    }

    private static void CheckUse(ProjectSession project, string asset, string category, string operation, string path, string anchor)
    {
        var resource = Asset(project, asset);
        Require(Uses(project, asset) is [var use] && use.Reference == path && use.Category == category &&
            use.Operation.Contains(operation, StringComparison.Ordinal) &&
            use.ByteOffset == Offset(MainScript, Utf8, anchor) &&
            resource.BrowseCategory == category && resource.CategoryEvidence.Contains(operation, StringComparison.Ordinal) &&
            resource.CategoryEvidence.Contains(path, StringComparison.Ordinal), $"缺少 {asset} 的静态用途和字节位置证据。");
    }

    private static void CheckOffset(DialogueLine line, string text, Encoding encoding, string display, string voice)
    {
        int start = text.IndexOf(display, StringComparison.Ordinal);
        int voiceStart = text.IndexOf(voice, StringComparison.Ordinal);
        Require(line.ScriptOffset == Offset(text, encoding, display) && line.SourceLine == text[..start].Count(c => c == '\n') + 1 &&
            line.VoiceCall is { ByteOffset: int byteOffset, Line: int number } &&
            byteOffset == Offset(text, encoding, voice) && number == text[..voiceStart].Count(c => c == '\n') + 1,
            "已记录的台词或语音标签字节偏移与原始载荷不符。");
    }

    private static int Offset(string text, Encoding encoding, string anchor) =>
        encoding.GetPreamble().Length + encoding.GetByteCount(text.AsSpan(0, text.IndexOf(anchor, StringComparison.Ordinal)));

    private static byte[] Bytes(Encoding encoding, string text) => [.. encoding.GetPreamble(), .. encoding.GetBytes(text)];

    private static ProjectSession Extract(string game) =>
        new ExtractionService().Extract(Candidate(game), Path.Combine(Path.GetDirectoryName(game)!, "project"));

    private static GameCandidate Candidate(string game) => new GameScanner().Scan(game).Candidates
        .Single(candidate => candidate.CanExtract && candidate.PackageCoverage.Any(package => package.Format == "NPA"));

    private static DialogueLine Find(ProjectSession project, string text) => project.Lines.Single(line => line.Original == text);

    private static AssetRecord Asset(ProjectSession project, string path) => project.Assets.Single(asset =>
        StringComparer.OrdinalIgnoreCase.Equals((asset.ArchiveMember ?? asset.OriginalName ?? asset.Name).Replace('\\', '/'), path) ||
        StringComparer.OrdinalIgnoreCase.Equals(asset.Package.Replace('\\', '/'), path));

    private static ScriptResourceUse[] Uses(ProjectSession project, string asset) =>
        project.Document.ScriptResourceUses?.Where(use => use.AssetId == Asset(project, asset).Id).ToArray() ?? [];

    private static void FlipByte(string path, long offset)
    {
        using var file = File.Open(path, FileMode.Open, FileAccess.ReadWrite);
        file.Position = offset;
        int value = file.ReadByte();
        Require(value >= 0, "测试载荷缺少指定字节。");
        file.Position = offset;
        file.WriteByte((byte)(value ^ 1));
    }

    private static void WriteLoose(string folder, string relative, byte[] bytes)
    {
        string path = Path.Combine(folder, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, bytes);
    }

    private static void WriteNpa(string folder, string archive, params (string Name, byte[] Data)[] entries)
    {
        const int fixedEntrySize = 21;
        const int key1 = 3, key2 = 7;
        int indexSize = entries.Sum(entry => Encoding.ASCII.GetByteCount(entry.Name) + fixedEntrySize);
        using var writer = new BinaryWriter(File.Create(Path.Combine(folder, archive)));
        writer.Write("NPA\x01\0\0\0"u8);
        writer.Write(key1);
        writer.Write(key2);
        writer.Write((ushort)0); // Compression and encryption flags.
        writer.Write(entries.Length);
        writer.Write(0);
        writer.Write(entries.Length);
        writer.Write(0L);
        writer.Write(indexSize);
        int offset = 0;
        for (int item = 0; item < entries.Length; item++)
        {
            var entry = entries[item];
            var name = Encoding.ASCII.GetBytes(entry.Name.Replace('/', '\\'));
            for (int index = 0; index < name.Length; index++)
                name[index] = unchecked((byte)(name[index] + key1 * key2 + item - 252 * index));
            writer.Write(name.Length);
            writer.Write(name);
            writer.Write((byte)2); // File record.
            writer.Write(0);
            writer.Write(offset);
            writer.Write(entry.Data.Length);
            writer.Write(entry.Data.Length);
            offset += entry.Data.Length;
        }
        foreach (var entry in entries) writer.Write(entry.Data);
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidDataException(message);
    }
}
