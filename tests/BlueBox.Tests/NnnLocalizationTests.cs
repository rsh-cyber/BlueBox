using System.Buffers.Binary;
using System.IO;
using System.Text;
using BlueBox.Core;

internal static class NnnLocalizationTests
{
    internal static void Run(string root, Action<string, Action> test)
    {
        test("Inno 卸载日志有格式证据，不占主体封包覆盖", () =>
        {
            string folder = Path.Combine(root, "NNN 安装元数据");
            Directory.CreateDirectory(folder);
            string file = Path.Combine(folder, "unins001.dat");
            byte[] log = new byte[470];
            "Inno Setup Uninstall Log (b)"u8.CopyTo(log);
            "BlueBox fixture"u8.CopyTo(log.AsSpan(64));
            BinaryPrimitives.WriteUInt32LittleEndian(log.AsSpan(320), 1048);
            BinaryPrimitives.WriteUInt32LittleEndian(log.AsSpan(324), 1);
            BinaryPrimitives.WriteUInt32LittleEndian(log.AsSpan(328), 470);
            BinaryPrimitives.WriteUInt32LittleEndian(log.AsSpan(444), 0xBE32C53B);
            BinaryPrimitives.WriteUInt32LittleEndian(log.AsSpan(448), 10);
            BinaryPrimitives.WriteUInt32LittleEndian(log.AsSpan(452), ~10u);
            BinaryPrimitives.WriteUInt32LittleEndian(log.AsSpan(456), 0xC424E99E);
            log[460] = 0x10;
            File.WriteAllBytes(file, log);

            bool InCoverage()
            {
                var inventory = new ScanInventory(folder, default);
                inventory.Collect(null);
                var game = new GameCandidate { Root = folder, EngineId = "systemnnn" };
                IndependentResources.Attach(inventory, [game]);
                return game.PackageCoverage.Any(row => row.Source == "unins001.dat");
            }

            if (InCoverage()) throw new Exception("通过日志结构与 CRC 校验的卸载数据被计入主体封包。");
            log[0] = 0;
            File.WriteAllBytes(file, log);
            if (!InCoverage()) throw new Exception("同名未知数据包被跳过。");
            log[0] = (byte)'I';
            log[444] ^= 1;
            File.WriteAllBytes(file, log);
            if (!InCoverage()) throw new Exception("校验不通过的日志候选被跳过。");
        });

        test("System-NNN MAI 字表重建后以独立脚本和语音指令生成对照", () =>
        {
            var project = Extract(root, "MAI 双来源");
            VerifyPair(project);
            var reopened = ProjectRepository.Open(project.Root);
            reopened.Document.SourceRoot = Path.Combine(project.Root, "原安装离线");
            var report = ProjectTextService.Run(reopened);
            if (report.Errors.Count > 0) throw new Exception(string.Join("；", report.Errors));
            VerifyPair(reopened);
        });

        test("System-NNN MAI 原字表变化导致的续提失败保留旧项目的字表证据", () =>
        {
            var project = Extract(root, "MAI 续提字表来源变化");
            VerifyPair(project);
            string source = project.Document.SourceRoot;
            string mask = Path.Combine(source, "mai", "word.mai");
            byte[] flags = File.ReadAllBytes(mask);
            flags[0x3400] = 1; // A new unmappable glyph shifts the assigned codes for later characters.
            File.WriteAllBytes(mask, flags);
            var candidate = new GameScanner().Scan(source).Candidates.Single(item => item.EngineId == "systemnnn");
            bool rejected = false;
            try { new ExtractionService().Extract(candidate, project.Root); }
            catch (IOException) { rejected = true; }
            if (!rejected) throw new Exception("变更过的字表来源仍被接受续提。");

            var reopened = ProjectRepository.Open(project.Root);
            reopened.Document.SourceRoot = Path.Combine(root, "离线续提安装目录");
            var report = ProjectTextService.Run(reopened);
            if (report.Errors.Count > 0) throw new Exception(string.Join("；", report.Errors));
            VerifyPair(reopened);
        });

        test("System-NNN 单份 MAI 中文脚本走普通文案入口", () =>
        {
            var project = Extract(root, "MAI 单来源", original: false);
            if (project.Lines.Count != 3 || project.Lines[0].Original != "这是我们㈱" ||
                project.Lines.Any(row => row.PatchOnly || row.PatchReadings?.Count > 0))
                throw new Exception("单份中文脚本未走普通文案入口，或凭空生成了对照。");
        });

        test("System-NNN 单份 MAI 覆盖按指针读取追加正文", () =>
        {
            var project = Extract(root, "MAI 单来源追加正文", original: false, relocated: true);
            var report = ProjectTextService.Run(project);
            if (project.Lines.Count != 3 || project.Lines[0] is not { Original: "这是我们㈱", VoiceName: "v001" } ||
                project.Lines.Any(row => row.PatchOnly || row.PatchReadings?.Count > 0) || report.Errors.Count != 0)
                throw new Exception("独立 MAI 追加区未按指针读出中文正文与语音，或凭空生成了对照。");
        });

        test("System-NNN MAI 追加正文不能掩盖坏指令或不完整的尾区", () =>
        {
            var brokenInputs = new (string Name, Func<byte[], byte[]> Damage)[]
            {
                ("错误指令", bytes => { BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(32 * 4), 0); return bytes; }),
                ("无指针的尾区", bytes => [..bytes, 1, 2, 3, 4])
            };
            foreach (var (name, damage) in brokenInputs)
            {
                var project = Extract(root, "MAI 追加异常 " + name, original: false, relocated: true, damage: damage);
                var report = ProjectTextService.Run(project);
                if (project.Lines.Count != 0 || report.FailedScripts != 1 || report.Errors.Count != 1)
                    throw new Exception("不完整的单来源 MAI 输入被当作有效正文。" + name);
            }
        });

        test("System-NNN 补丁换语音时只保留其余通过核验的对照", () =>
        {
            var project = Extract(root, "MAI 语音变化", wrongVoice: true);
            var report = ProjectTextService.Run(project);
            if (project.Lines.Count != 3 || project.Lines[0] is not { VoiceName: "v001", PatchReadings: null } ||
                project.Lines.Skip(1).Any(row => row.PatchReadings is not { Count: 1 }) ||
                !report.Pending.Any(text => text.Contains("语音")) || report.Errors.Count != 0)
                throw new Exception("修改后的补丁语音仍建立对照，或影响了底本和其余已核验文案。");
        });

        test("System-NNN 无效 MAI 字表保留普通文案并报告待核对", () =>
        {
            var project = Extract(root, "MAI 损坏字表", damagedMap: true);
            var report = ProjectTextService.Run(project);
            if (project.Lines.Count != 3 || project.Lines.Any(line => line.PatchReadings?.Count > 0 || line.Translation.Length > 0) ||
                !report.Pending.Any(text => text.Contains("字表")) || report.Errors.Count != 0)
                throw new Exception("未通过结构校验的字表误生成了对照，或损坏了普通文案。");
        });
    }

    private static void VerifyPair(ProjectSession project)
    {
        if (project.Lines.Count != 3 || project.Lines[0].Original != "ここにいます。" ||
            project.Lines.Any(row => row.PatchReadings is not { Count: 1 }) ||
            project.Lines[0].PatchReadings![0] is not { Text: "这是我们㈱", Script: "mai/sc/story.spt/story.spt" } ||
            project.Lines[0].VoiceName != "v001")
            throw new Exception("MAI 双来源的正文、补丁来源或配音锚点未核验。");
    }

    private static ProjectSession Extract(string root, string name, bool original = true, bool wrongVoice = false,
        bool damagedMap = false, bool relocated = false, Func<byte[], byte[]>? damage = null)
    {
        string folder = Path.Combine(root, name, "来源");
        string patch = Path.Combine(folder, "mai", "sc");
        Directory.CreateDirectory(patch);
        File.WriteAllBytes(Path.Combine(folder, "game.exe"), "MZ"u8.ToArray());
        WriteGlyphTable(folder, damagedMap);
        string[] japaneseLines = ["ここにいます。", "また会いました。", "どうしましょうか。"];
        byte[][] originalText = japaneseLines.Select(DataJson.Japanese.GetBytes).ToArray();
        byte[][] translatedText = [PatchBytes("这是我们㈱"), PatchBytes("我们是这里的人"), PatchBytes("这人是我们")];
        byte[] stock = Script(originalText, "v001");
        if (original)
        {
            Directory.CreateDirectory(Path.Combine(folder, "spt"));
            File.WriteAllBytes(Path.Combine(folder, "spt", "story.spt"), stock);
        }
        string voice = wrongVoice ? "v002" : "v001";
        byte[] translated = original || relocated ? RelocateText(Script(originalText, voice), translatedText) : Script(translatedText, voice);
        if (damage != null) translated = damage(translated);
        File.WriteAllBytes(Path.Combine(patch, "story.spt"), translated);
        var candidate = new GameScanner().Scan(folder).Candidates.Single(item => item.EngineId == "systemnnn");
        var project = new ExtractionService().Extract(candidate, Path.Combine(root, name, "项目"));
        ProjectTextService.Run(project);
        ProjectOrganizer.Run(project);
        return project;
    }

    private static byte[] PatchBytes(string text)
    {
        // U+3000 reserves 8140. U+4EEC and U+8FD9 occupy the next free slots in order.
        return text.SelectMany(ch => ch switch
        {
            '们' => new byte[] { 0x81, 0x41 },
            '这' => new byte[] { 0x81, 0x42 },
            '㈱' => new byte[] { 0xfa, 0x58 },
            _ => DataJson.Japanese.GetBytes(ch.ToString())
        }).ToArray();
    }

    private static void WriteGlyphTable(string folder, bool damaged)
    {
        var mask = new byte[65536];
        foreach (char ch in "　这是我们里的人㈱") mask[ch] = 1;
        mask[0xfffd] = 1;
        File.WriteAllBytes(Path.Combine(folder, "mai", "word.mai"), mask);
        byte[] prefix = "fixture header\0"u8.ToArray();
        var store = new byte[prefix.Length + 131072];
        prefix.CopyTo(store, 0);
        var encoder = Encoding.GetEncoding(932, new EncoderReplacementFallback("?"), DecoderFallback.ExceptionFallback);
        for (int ch = 0; ch < 65536; ch++)
        {
            string character = ((char)ch).ToString();
            byte[] code = encoder.GetBytes(character);
            ushort value = DataJson.Japanese.GetString(code) != character || code.Length is < 1 or > 2
                ? (ushort)'?' : code.Length == 1 ? code[0] : (ushort)((code[0] << 8) | code[1]);
            BinaryPrimitives.WriteUInt16LittleEndian(store.AsSpan(prefix.Length + 2 * ch), value);
        }
        BinaryPrimitives.WriteUInt16LittleEndian(store.AsSpan(prefix.Length + 2 * '㈱'), 0xfa58);
        if (damaged) BinaryPrimitives.WriteUInt16LittleEndian(store.AsSpan(prefix.Length + 2 * '人'), 0x8240);
        File.WriteAllBytes(Path.Combine(folder, "mai.dll"), store);
    }

    private static byte[] Script(byte[][] text, string voice)
    {
        var words = new List<uint>(new uint[32]);
        words[0] = 32; words[1] = 0x66660001; words[2] = 0x55550001;
        words.AddRange([5, 0x66660007, 0x33330008, 0, 0]);
        for (uint id = 0; id < text.Length; id++) words.AddRange([4, 0x66660006, 0x22220001, id]);
        words[4] = (uint)text.Length;
        words[5] = (uint)(words.Count + 4);
        int messages = words.Count;
        words.AddRange([0, 0x66660001, 0x55550002, 0]);
        words.AddRange(Enumerable.Repeat(0u, text.Length));
        for (int i = 0; i < text.Length; i++)
        {
            words[(int)words[5] + i] = (uint)words.Count;
            words.AddRange(TextWords(text[i]));
        }
        words[messages] = (uint)(words.Count - messages);
        int other = words.Count;
        words[6] = 1;
        words[7] = (uint)(other + 4);
        words.AddRange([0, 0x66660001, 0x55550002, 0, (uint)(other + 5)]);
        words.AddRange(TextWords(Encoding.ASCII.GetBytes(voice)));
        words[other] = (uint)(words.Count - other);
        return Bytes(words);
    }

    private static byte[] RelocateText(byte[] stock, byte[][] text)
    {
        var words = Enumerable.Range(0, stock.Length / 4)
            .Select(index => BinaryPrimitives.ReadUInt32LittleEndian(stock.AsSpan(index * 4))).ToList();
        for (int i = 0; i < text.Length; i++)
        {
            words[(int)words[5] + i] = (uint)words.Count;
            words.AddRange(TextWords(text[i]));
        }
        return Bytes(words);
    }

    private static uint[] TextWords(byte[] text)
    {
        var bytes = new byte[(text.Length / 4 + 1) * 4];
        text.CopyTo(bytes, 0);
        return Enumerable.Range(0, bytes.Length / 4).Select(i => BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(i * 4))).ToArray();
    }

    private static byte[] Bytes(List<uint> words)
    {
        var bytes = new byte[words.Count * 4];
        for (int index = 0; index < words.Count; index++) BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(index * 4), words[index]);
        return bytes;
    }
}
