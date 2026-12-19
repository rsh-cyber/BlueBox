using System.Buffers.Binary;
using System.IO;
using BlueBox.Core;
using BlueBox.Desktop;
using static Task029CliTests;

internal static partial class TopicCIntakeAuditTests
{
    private static void RegisterMediaTests(string root, Action<string, Action> test)
    {
        RegisterFormatDiagnostics(root, test);
        test("TASK-091 anonymous TJS/4s0 and TJS/ns0 require structure and trailer before PBD naming", () =>
        {
            var set = new Inputs(Path.Combine(root, "media-pbd"));
            var resolver = new Xp3HxNameResolver();
            byte[] packed = Convert.FromHexString("544A532F34733000C63C351400000000" +
                "1600f00581460200000002080800000041004200430044000a00040800600008989254000000");
            foreach (var bytes in new[] { packed, StandTableBytes() })
            {
                string path = $"{set.Rows.Count}.bin";
                set.Add(path, bytes, "fgimage.xp3");
                string magic = Xp3HxNameResolver.Magic(bytes.AsSpan(0, 16), set.FileName(path), default);
                Require(magic == "PBD" && resolver.Resolve(set.Rows[^1].Identity, true, magic).RelativePath.EndsWith(".pbd") &&
                    Inspect(bytes).Format == "pbd", "Verified anonymous PBD kept its .bin suffix.");
                byte[] damaged = (byte[])bytes.Clone();
                damaged[bytes == packed ? 16 + 32 : bytes.Length - 1] ^= 1;
                File.WriteAllBytes(set.FileName(path), damaged);
                Require(Xp3HxNameResolver.Magic(bytes.AsSpan(0, 16), set.FileName(path), default) == "unknown" &&
                    Xp3HxNameResolver.Magic(bytes.AsSpan(0, 16)) == "unknown", "PBD marker was accepted without a valid body.");
                RejectMedia(damaged);
            }
        });
        test("TASK-091 ASF video stream versus truncated data, invalid header, non-video and invalid lengths", () =>
        {
            var bytes = AsfFixture();
            Require(Inspect(bytes) is { Format: "wmv", Kind: "video", Width: 2, Height: 2, Playable: false },
                "Video stream was missed or marked ready to play.");
            RejectMedia(bytes[..16]);
            RejectMedia(bytes[..^1]);
            bytes[30 + 104 + 105] = (byte)'X';
            Require(Inspect(bytes).Format == "asf", "ASF container classification was inferred from filename only.");
            foreach (int offset in new[] { 16, 30 + 92, 30 + 104 + 24, 30 + 104 + 64, 30 + 104 + 93, 30 + 104 + 129 + 40 })
            {
                byte[] damaged = (byte[])bytes.Clone();
                damaged[offset] ^= 1;
                RejectMedia(damaged);
            }
        });
        test("TASK-091 anonymous compiled PSB scene bypasses the atlas decoder", () =>
        {
            byte[] bytes = PsbScenarioTests.ScenarioFixture(2);
            Require(Inspect(bytes) is { Kind: "script", Format: "script-binary", RequiresDecode: false },
                "Anonymous scene treated as atlas.");
            var set = new Inputs(Path.Combine(root, "media-psb"));
            set.Add("00001.psb", bytes);
            var result = AgentDecoder.Decode(set.FileName("00001.psb"), Path.Combine(root, "media-scene-output"),
                "auto", default, out var output);
            Require(output.Count == 1 && output[0].Format == "scn" && output[0].Sha256 == set.Rows[0].Sha256 &&
                result.Warnings is not { Count: > 0 }, "Scene was sent to atlas decoder or changed.");
        });
        test("TASK-091 host XP3 roles, isolated layers, PBD binding, WMV retention and strict audio failure survive reopen",
            () => VerifyMediaIntake(Path.Combine(root, "media-ingest")));

        static ExternalMediaProbe.Media Inspect(byte[] data)
        {
            using var input = new MemoryStream(data);
            return ExternalMediaProbe.Inspect(input, "opaque.bin", "", default);
        }
        static void RejectMedia(byte[] data)
        {
            try { Inspect(data); }
            catch (InvalidDataException) { return; }
            throw new InvalidOperationException("Malformed media accepted.");
        }
    }

    private static void VerifyMediaIntake(string work)
    {
        string source = Directory.CreateDirectory(Path.Combine(work, "source")).FullName;
        string stage = Directory.CreateDirectory(Path.Combine(work, "stage")).FullName;
        string portable = Directory.CreateDirectory(Path.Combine(work, "portable")).FullName;
        string output = Path.Combine(work, "project");
        var packages = new Dictionary<string, string>();
        var set = new Inputs(stage);
        byte[] png = PgdPng.Encode(new() { Width = 1, Height = 1, Bgra = [1, 2, 3, 255] }, default);
        set.Add("01.png", png, "bgimage.xp3");
        set.Add("02.png", png, "evimage.xp3");
        set.Add("03.png", png, "evimage2.xp3");
        set.Add("hero_7.png", png, "fgimage.xp3");
        set.Add("04.png", png, "uipsd.xp3");
        set.Add("05.wav", Task030PatchTests.Wave(), "bgm.xp3");
        set.Add("06.wav", Task030PatchTests.Wave(), "voice.xp3");
        set.Add("07.bin", AsfFixture(), "video.xp3");
        set.Add("08.psb", PsbScenarioTests.ScenarioFixture(2));
        set.Add("09.bin", StandTableBytes(), "fgimage.xp3");
        set.Add("mask.png", png, "rule.xp3");
        set.Add("misc.png", png, "misc.xp3");
        var failed = Task030PatchTests.Wave();
        failed[^1] ^= 1;
        set.Add("10.wav", failed, "voice.xp3");
        for (int i = 0; i < set.Rows.Count; i++)
        {
            var row = set.Rows[i];
            string name = row.Identity.Archive;
            string file = Path.Combine(source, name);
            if (packages.TryAdd(name, file)) File.WriteAllText(file, "synthetic " + name);
            set.Rows[i] = row with { Identity = row.Identity with { ArchiveSha256 = SafeFiles.HashFile(file) } };
        }
        var audio = set.Rows[^1];
        using (var input = new MemoryStream(failed))
            Require(ExternalMediaProbe.Inspect(input, audio.RelativePath, audio.Sha256, default).Playable,
                "Fixture must first pass the weak probe.");
        var audit = new CoScriptVoiceResult(new(), [], [], [], [])
        {
            Audio = [new(audio.RelativePath, "wav", 0, 0, 0, "audio-decode-failed", audio.Sha256)]
        };
        string layer = "layers/slice.png";
        var image = new CoPimgOutput("layers", "02.png", 1, layer, png.Length, SafeFiles.WriteNew(SafeFiles.Child(stage, layer), png));
        var roles = new[] { ("01.png", "背景"), ("02.png", "CG"), ("03.png", "CG"), ("hero_7.png", "立绘"),
            ("04.png", "界面"), ("mask.png", "蒙版"), ("misc.png", "其他图像") };
        var derived = new List<CoPimgOutput> { image };
        foreach (var (name, _) in roles)
        {
            string relative = "composed/done-" + name;
            string file = SafeFiles.Child(stage, relative);
            string digest = SafeFiles.WriteNew(file, png);
            derived.Add(new("composed", name, 1, relative, png.Length, digest, PsbPimgComposer.Reopen(file, 1, 1)));
        }
        var binding = new CoTaskBinding("scan", Guid.NewGuid().ToString("N"), "", output, source, 0, "check-c07", "",
            stage, packages, [CoHxPlan.Extract], new(TimeSpan.FromMinutes(5), 20, 1024 * 1024, 128, 1));
        var result = new CoTaskCommitBridge(portable).Finish(binding, CoWritePolicy.CreateProject, false,
            new(set.Rows.ToArray(), derived.ToArray(), audit), default);
        Require(result is { Written: true, Diagnosed: true, Status: "completed" }, "Media intake failed: " + result);
        var project = ProjectRepository.Open(output);
        var view = new ProjectBrowseView(project, default);
        AssetRecord Item(string name) => project.Assets.Single(a => Path.GetFileName(a.Name) == name);
        Require(project.Document.Engine == "Kirikiri / XP3", "Host did not use the canonical engine.");
        foreach (var (name, category) in roles)
        {
            Require(Item(name).BrowseCategory == category, $"{name} classified as {Item(name).BrowseCategory} instead of {category}.");
            var composed = Item("done-" + name);
            Require(composed.BrowseCategory == category, $"{composed.Name} lost its package role: {composed.BrowseCategory}.");
        }
        foreach (var (name, category) in new[] { ("05.wav", "音乐"), ("06.wav", "语音"), ("07.bin", "视频"), ("slice.png", "分层图像") })
            Require(Item(name).BrowseCategory == category, $"{name} classified as {Item(name).BrowseCategory} instead of {category}.");
        Require(view.Videos.Single() is { ExternalMediaFormat: "wmv", VideoMp4: "", VideoIssue: "", Error: "" } video &&
            view.UnconvertedAsfVideos == 1 && video.State.Contains("尚未转码") && File.ReadAllBytes(video.RawPath).SequenceEqual(AsfFixture()),
            "ASF original lost or MP4 playback falsely reported.");
        Require(Item("08.psb") is { Kind: "script", ExternalMediaFormat: "script-binary", Error: "" },
            "Scene published as an atlas or warning.");
        Require(Item("10.wav") is { PreviewPath: "", BrowseCategory: "待解码资源" } rejected &&
            rejected.Error.Contains("audio-decode-failed") && File.ReadAllBytes(rejected.RawPath).SequenceEqual(failed),
            "Strictly failed audio recovered through weak probe.");
        Require(Item("09.bin").Category == "PBD 立绘表" &&
            KirikiriStandParser.DiscoverInProject(project).Single().Layers.Single().AssetId == Item("hero_7.png").Id,
            "Verified PBD name and layer id did not bind.");
        var extra = Item("hero_7.png").Copy();
        extra.Id += "2";
        project.Assets.Add(extra);
        Require(KirikiriStandParser.DiscoverInProject(project).Count == 0, "Ambiguous layer binding was guessed.");
        project.Assets.Remove(extra);
        Item("hero_7.png").PreviewSha256 = new string('0', 64);
        Require(KirikiriStandParser.DiscoverInProject(project).Count == 0, "Changed layer signature was accepted.");
    }

    private static byte[] StandTableBytes() => Task039bPbdCodecTests.EncodeNs0(new object?[]
    {
        new Dictionary<string, object?> { ["table_name"] = "hero.pbd", ["width"] = 1, ["height"] = 1 },
        new Dictionary<string, object?> { ["name"] = "base", ["layer_type"] = 0, ["layer_id"] = 7,
            ["left"] = 0, ["top"] = 0, ["width"] = 1, ["height"] = 1 }
    });

    // Structural fixture, not a playback test. One stream, one 64-byte packet.
    private static byte[] AsfFixture()
    {
        const int stream = 30 + 104, data = stream + 129;
        byte[] bytes = new byte[data + 50 + 64];
        void U32(int at, int value) => BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(at), value);
        void ObjectAt(int at, string id, int size)
        {
            Convert.FromHexString(id).CopyTo(bytes, at);
            U32(at + 16, size);
        }
        ObjectAt(0, "3026B2758E66CF11A6D900AA0062CE6C", data);
        U32(24, 2);
        bytes[28] = 1;
        bytes[29] = 2;
        ObjectAt(30, "A1DCAB8C47A9CF118EE400C00C205365", 104);
        U32(30 + 40, bytes.Length);
        U32(30 + 56, 1);
        U32(30 + 92, 64);
        U32(30 + 96, 64);
        ObjectAt(stream, "9107DCB7B7A9CF118EE600C00C205365", 129);
        Convert.FromHexString("C0EF19BC4D5BCF11A8FD00805F5C442B").CopyTo(bytes, stream + 24);
        U32(stream + 64, 51);
        bytes[stream + 72] = 1;
        U32(stream + 78, 2);
        U32(stream + 82, 2);
        bytes[stream + 86] = 2;
        bytes[stream + 87] = 40;
        U32(stream + 89, 40);
        U32(stream + 93, 2);
        U32(stream + 97, 2);
        bytes[stream + 101] = 1;
        bytes[stream + 103] = 24;
        "WMV3"u8.CopyTo(bytes.AsSpan(stream + 105));
        ObjectAt(data, "3626B2758E66CF11A6D900AA0062CE6C", 114);
        U32(data + 40, 1);
        bytes[data + 48] = bytes[data + 49] = 1;
        bytes[data + 50 + 8] = 0x81;
        return bytes;
    }
}
