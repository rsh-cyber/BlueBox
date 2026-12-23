using System.Buffers.Binary;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Text;
using System.Text.Json;
using BlueBox.Core;
using BlueBox.Desktop;

internal static partial class TopicCEmuRealSampleTests
{
    private static void RunOther(string root, string? valkyria, string? qlie, string? mashiro,
        string emu, string trace, Action<string, Action> test)
    {
        test("M4 / 03 native fixture S-box + LZSS PNG/WAV/UTF-8 lifecycle", () =>
            Guarded(null, () => FixtureMedia(root, emu)));

        if (valkyria == null || !Directory.Exists(valkyria)) Console.WriteLine("SKIP M4 / 04 Valkyria source missing");
        else test("M4 / 04 Valkyria ODN ASCII-hex boundary", () => Guarded(valkyria, () => ValkyriaBoundary(root, valkyria, emu)));

        if (qlie == null || !Directory.Exists(qlie) || mashiro == null || !Directory.Exists(mashiro))
            Console.WriteLine("SKIP M4 / 05 QLIE or Mashiro source missing");
        else test("M4 / 05 multi-GB dual authorization cost and PE mapping", () =>
            Guarded(qlie, () => Guarded(mashiro, () =>
            {
                MapLargeSample(root, qlie, "美少女万華鏡－１－.exe", "QLIE", emu, trace);
                MapLargeSample(root, mashiro, "mashiroiro.exe", "Mashiro", emu, trace);
            })));
    }

    private static JsonElement OtherData(AgentResult result) => JsonSerializer.SerializeToElement(result.Data, DataJson.LineOptions);

    private static byte[] MediaLzss(byte[] data, out int backrefs)
    {
        // A deliberately simple independent encoder. Literals cover arbitrary bytes; untouched
        // dictionary slot zero covers runs of three to eighteen zeros (all assets are < 4096 bytes).
        Require(data.Length < 2048, "fixture must not overwrite zero-fill slot 0x800");
        var result = new List<byte>();
        backrefs = 0;
        for (int pos = 0; pos < data.Length;)
        {
            int flagPosition = result.Count;
            byte flags = 0;
            result.Add(0);
            for (int bit = 0; bit < 8 && pos < data.Length; bit++)
            {
                int zeros = 0;
                while (zeros < 18 && pos + zeros < data.Length && data[pos + zeros] == 0) zeros++;
                if (zeros >= 3)
                {
                    result.Add(0);
                    result.Add((byte)(0x80 | (zeros - 3)));
                    pos += zeros;
                    backrefs++;
                }
                else
                {
                    flags |= (byte)(1 << bit);
                    result.Add(data[pos++]);
                }
            }
            result[flagPosition] = flags;
        }
        return result.ToArray();
    }

    private static byte[] FixtureXor(byte[] input) =>
        input.Select((value, index) => (byte)(value ^ (byte)((index + 5 & 255) + 12))).ToArray();

    private static void FixtureMedia(string root, string emu)
    {
        string area = TopicCEmuTests.NewDir(root, "multimedia");
        string fixture = Directory.CreateDirectory(Path.Combine(area, "fixture")).FullName;
        string game = Directory.CreateDirectory(Path.Combine(area, "game")).FullName;
        string home = Directory.CreateDirectory(Path.Combine(area, "portable")).FullName;
        string staged = Directory.CreateDirectory(Path.Combine(area, "staged")).FullName;
        string dll = TopicCEmuTests.StaticDll;
        File.Copy(Path.Combine(emu, "fixtures", dll), Path.Combine(fixture, dll));
        byte[] png;
        using (var bitmap = new Bitmap(4, 4))
        using (var stream = new MemoryStream())
        {
            bitmap.SetPixel(0, 0, Color.FromArgb(173, 17, 66, 211));
            bitmap.SetPixel(1, 2, Color.FromArgb(255, 247, 32, 9));
            bitmap.Save(stream, ImageFormat.Png);
            png = stream.ToArray();
        }
        const string speaker = "春", line = "おはようございます。";
        byte[] script = Encoding.UTF8.GetBytes($"[speaker name={speaker}]{line}[pl]\n");
        byte[] wav = GameAudioPorts.MakeWave(new byte[528], 1, 8000, 16);
        var originals = new (string Name, byte[] Bytes)[] { ("cg/hero.png", png), ("voice/line.wav", wav), ("script/main.ks", script) };
        var compressed = new byte[originals.Length][];
        int backrefs = 0;
        for (int i = 0; i < originals.Length; i++)
        {
            compressed[i] = MediaLzss(originals[i].Bytes, out int count);
            backrefs += count;
        }
        Require(backrefs > 0, "fixture failed to exercise LZSS backreferences");

        const int recordSize = 40, directoryStart = 8, payloadStart = 128;
        int[] offsets = [payloadStart, payloadStart + compressed[0].Length, payloadStart + compressed[0].Length + compressed[1].Length];
        byte[] archive = new byte[offsets[^1] + compressed[^1].Length];
        "M4FX"u8.CopyTo(archive);
        BinaryPrimitives.WriteUInt32LittleEndian(archive.AsSpan(4), (uint)originals.Length);
        var plainRecords = new byte[originals.Length][];
        for (int i = 0; i < originals.Length; i++)
        {
            byte[] row = new byte[recordSize];
            Encoding.ASCII.GetBytes(originals[i].Name).CopyTo(row, 0);
            BinaryPrimitives.WriteUInt64LittleEndian(row.AsSpan(16), (ulong)offsets[i]);
            BinaryPrimitives.WriteUInt64LittleEndian(row.AsSpan(24), (ulong)compressed[i].Length);
            BinaryPrimitives.WriteUInt64LittleEndian(row.AsSpan(32), (ulong)originals[i].Bytes.Length);
            plainRecords[i] = row;
            byte[] secondTransform = row.Select((value, index) => (byte)(value ^ (byte)(0xB3 - 3 * index))).ToArray();
            FixtureXor(secondTransform).CopyTo(archive, directoryStart + i * recordSize);
            FixtureXor(compressed[i]).CopyTo(archive, offsets[i]);
        }
        string archiveName = "multimedia.m4arc";
        string path = Path.Combine(game, archiveName);
        File.WriteAllBytes(path, archive);
        File.Copy(path, Path.Combine(fixture, archiveName));
        var plan = CoEmuPlanBuilder.Build(fixture);
        byte[]? table = null;
        var cases = new List<LocalEngineOracleCase>();
        uint engine = TopicCEmuTests.Rva(emu, "g_engine");
        uint sbox = TopicCEmuTests.Rva(emu, "g_sbox");
        using (var host = new CoEmuHost(emu, Directory.CreateDirectory(Path.Combine(area, "host")).FullName))
        {
            host.SetProfileConsent(true);
            byte[] NativeDecode(int offset, int length)
            {
                var request = new CoEmuRequestSpec(dll,
                    [new(TopicCEmuTests.Rva(emu, "InitSbox"), "thiscall", [new("const", Value: 7)], new("image-rva", Rva: engine)),
                     new(TopicCEmuTests.Rva(emu, "Decode"), "thiscall", [new("output-ptr"), new("output-len")], new("image-rva", Rva: engine))],
                    Inputs: [new("data", "file-slice", RelPath: archiveName, Offset: offset, Length: length)],
                    Output: new(length, InitFromInput: "data"), MemoryWrites: [new(engine, "05000000")],
                    Readbacks: [new("output", length), new("image-rva", 256, Rva: sbox)]);
                var result = host.RunAsync(plan, request).WaitAsync(TimeSpan.FromSeconds(30)).GetAwaiter().GetResult();
                Require(result is { Ok: true, IsolationMode: "appcontainer-zero-cap", Report.Ok: true, Report.Calls.Length: 2,
                    Report.Readbacks.Length: 2 }, "fixture readback " + result.Code);
                byte[] observedTable = Convert.FromHexString(result.Report!.Readbacks[1].Hex);
                if (table == null) table = observedTable;
                else Require(table.SequenceEqual(observedTable), "native S-box instability");
                return Convert.FromHexString(result.Report.Readbacks[0].Hex);
            }

            for (int i = 0; i < originals.Length; i++)
            {
                int rowOffset = directoryStart + i * recordSize;
                byte[] row = NativeDecode(rowOffset, recordSize)
                    .Select((value, index) => (byte)(value ^ (byte)(0xB3 - 3 * index))).ToArray();
                Require(row.SequenceEqual(plainRecords[i]), "native-assisted directory identity");
                cases.Add(new() { Stage = "directory", SourceOffset = rowOffset, SourceLength = row.Length,
                    RelativePosition = 0, ExpectedHex = Convert.ToHexStringLower(row) });
                // The emulator decodes the compressed bytes. The independent fixture encoder's input
                // supplies expanded truth, since the native DLL has no LZSS implementation.
                Require(NativeDecode(offsets[i], compressed[i].Length).SequenceEqual(compressed[i]), "native compressed byte identity");
                cases.Add(new() { Stage = "payload", SourceOffset = offsets[i], SourceLength = compressed[i].Length,
                    ExpectedExpandedLength = originals[i].Bytes.Length, ExpectedHex = Convert.ToHexStringLower(originals[i].Bytes) });
            }
            Require(host.ActualProcessStartCount == 6 && host.ActiveProcesses == 0, "fixture process count");
        }
        Require(table != null && table.SequenceEqual(Enumerable.Range(0, 256).Select(i => (byte)(i + 12))), "native S-box content");
        var sboxTransform = new DeclarativeTransformStep { Kind = "sbox-xor", TableHex = Convert.ToHexStringLower(table!), IndexBias = 5, IndexStep = 1 };
        var spec = new DeclarativeArchiveSpec
        {
            SpecVersion = 2, Count = new() { Offset = 4, Width = 4 }, DirectoryOffset = directoryStart,
            DirectoryTransforms = [sboxTransform, new() { Kind = "xor-rolling", Mode = "sub", Seed = 0xB3, Step = 3 }],
            DirectoryResetPerEntry = true, PayloadTransforms = [sboxTransform], Compression = "lzss",
            CompressionParameters = new() { WindowSize = 4096, RingStart = 0xFEE, FillByte = 0, PositionThenLength = false, CompleteStream = true },
            Entries = new() { NameKind = "fixed", RecordSize = recordSize, NameLength = 16,
                Offset = new() { Offset = 16, Width = 8 }, StoredLength = new() { Offset = 24, Width = 8 },
                ExpandedLength = new() { Offset = 32, Width = 8 } }
        };
        var agent = new AgentCommands(home);
        Require(OtherData(agent.Scan(game)).GetProperty("entrances").EnumerateArray().All(e => !e.GetProperty("canExtract").GetBoolean()),
            "fixture has an existing extraction route");
        var oracle = agent.VerifyOracleLocalEngine(path, spec, cases.ToArray());
        Require(oracle.ExitCode == 0 && OtherData(oracle).GetProperty("verified").GetBoolean(), "fixture oracle " + OtherData(oracle));
        var proposal = new LocalEngineProposal
        {
            Name = "M4 fixture multimedia", EngineId = "m4-fixture-multimedia", ExecutionKind = "declarative-archive",
            Extensions = [".m4arc"], MagicOffset = 0, MagicHex = "4D344658", Summary = "Synthetic multimedia archive.",
            AlgorithmNotes = "Native fixture S-box, rolling XOR and LZSS.", DeclarativeSpec = spec
        };
        var dry = agent.DryRunLocalEngine(path, proposal, 3);
        var dryData = OtherData(dry);
        Require(dry.ExitCode == 0 && dryData.GetProperty("summary").GetProperty("verifiedCount").GetInt32() == 3 &&
            dryData.GetProperty("summary").GetProperty("readyForProposal").GetBoolean(), "fixture dry-run " + dryData);

        using (var stream = File.OpenRead(path))
            foreach (var member in DeclarativeArchiveReader.ReadMembers(stream, game, spec, CancellationToken.None))
            {
                byte[] bytes = LocalEngineVerifier.ReplayBytes(member.Decode(), CancellationToken.None);
                Require(bytes.SequenceEqual(originals.Single(x => x.Name == member.Name).Bytes), "staged decoded bytes");
                string destination = Path.Combine(staged, member.Name);
                Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                File.WriteAllBytes(destination, bytes);
            }

        // Record the known synthetic script's text/speaker in the intake manifest. Local archive
        // extraction validates bytes; a declarative archive layout does not describe a script grammar.
        var witness = new ScriptWitness("script/main.ks",
            [new("message", @"^\[speaker name=(?<speaker>[^\]]+)\](?<text>[^\[]+)\[pl\]$")]);
        var manifest = new { schemaVersion = 1, dialogue = new[] { new { sourceScript = "script/main.ks", sourceLine = 1,
            speaker, original = line, kind = "dialogue", evidence = "Independent fixture script line" } }, scriptWitnesses = new[] { witness } };
        DataJson.Save(Path.Combine(staged, ExternalIngest.ManifestName), manifest);
        string proof = Path.Combine(area, "proof");
        var intake = agent.Ingest(staged, proof, sourceRoot: game, strict: true);
        Require(intake.ExitCode == 0, "fixture intake " + OtherData(intake));
        var proven = ProjectRepository.Open(proof);
        Require(proven.Assets.Count == 3 && proven.Lines.Count == 1 && proven.Lines.Any(x => x.Speaker == speaker && x.Original == line) &&
            proven.Document.CoExtraction?.ScriptAcceptance is { State: "matched-declared-rules", Messages: 1, SpeakerMismatches: 0 },
            "fixture intake assets/dialogue/speaker");
        var proposed = agent.LocalEnginePropose(path, proof, proposal);
        Require(proposed.ExitCode == 0, "fixture propose " + OtherData(proposed));
        var store = new LocalEngineStore(home);
        var confirmed = store.ConfirmProposal(store.List(CancellationToken.None).Pending.Single(), CancellationToken.None);
        Require(confirmed.ConfirmedUtc != null, "fixture confirmation");
        string output = Path.Combine(area, "extracted");
        var extracted = agent.ExtractAsync(game, output, compose: false, enableSemantic: false).GetAwaiter().GetResult();
        Require(extracted.ExitCode == 0, "fixture extract " + OtherData(extracted));
        var project = ProjectRepository.Open(output);
        Require(project.Assets.Count == 3, "fixture extracted asset count");
        Require(OtherData(extracted).GetProperty("engine").GetString() == "local-engine", "fixture local extraction route");
        string finalStage = Directory.CreateDirectory(Path.Combine(area, "extracted-staged")).FullName;
        foreach (var original in originals)
        {
            var asset = project.Assets.Single(a => Path.GetFileName(a.Name) == Path.GetFileName(original.Name));
            Require(File.ReadAllBytes(asset.RawPath).SequenceEqual(original.Bytes), "fixture extracted byte identity " + original.Name);
            if (original.Name.EndsWith(".png", StringComparison.Ordinal))
                Require(OtherData(agent.Probe(asset.RawPath, "pixels", reference: Path.Combine(staged, original.Name))).GetProperty("matches").GetBoolean(), "fixture pixel identity");
            if (original.Name.EndsWith(".wav", StringComparison.Ordinal))
                Require(OtherData(agent.Probe(asset.RawPath, "audio")).GetProperty("verified").GetBoolean(), "fixture WAV verification");
            string extractedCopy = Path.Combine(finalStage, original.Name);
            Directory.CreateDirectory(Path.GetDirectoryName(extractedCopy)!);
            File.Copy(asset.RawPath, extractedCopy);
        }
        // The final strict intake reads only confirmed-extraction artifacts, and the declared
        // message regex proves speaker and body against the actual extracted UTF-8 script.
        DataJson.Save(Path.Combine(finalStage, ExternalIngest.ManifestName), manifest);
        string finalProject = Path.Combine(area, "extracted-verified");
        var finalIntake = agent.Ingest(finalStage, finalProject, sourceRoot: game, strict: true);
        Require(finalIntake.ExitCode == 0, "post-extraction strict intake " + OtherData(finalIntake));
        var final = ProjectRepository.Open(finalProject);
        Require(final.Assets.Count == 3 && final.Lines.Count == 1 && final.Lines.Single().Speaker == speaker && final.Lines.Single().Original == line &&
            final.Document.CoExtraction?.ScriptAcceptance is { State: "matched-declared-rules", ReadableScripts: 1, Messages: 1, SpeakerMismatches: 0 },
            "post-extraction text witness / named line");
        Console.WriteLine($"M4[03] nativeFixture={dll} nativeCalls=6x2 sboxBytes=256 oracleCases=6 verified=3/3 extracted=3/3 pixelMatch=true audioVerified=true intakeLines={proven.Lines.Count} intakeNamed={proven.Lines.Count(x => x.Speaker.Length > 0)} automaticExtractionLines={project.Lines.Count} finalIntakeLines={final.Lines.Count} finalIntakeNamed={final.Lines.Count(x => x.Speaker.Length > 0)} finalScriptWitness=matched-declared-rules lzssBackrefs={backrefs}");
    }

    private static void ValkyriaBoundary(string root, string source, string emu)
    {
        string area = TopicCEmuTests.NewDir(root, "valkyria");
        string target = Directory.EnumerateFiles(source, "*.exe").Single(p => new FileInfo(p).Length == 405504);
        string archive = Path.Combine(source, "data06.odn");
        Require(File.Exists(archive) && new FileInfo(archive).Length == 24010, "Valkyria designated ODN sample");
        var agent = new AgentCommands(area);
        var disasm = agent.Pe(target, "disasm", rva: "0x3100", count: 80);
        string raw = OtherData(disasm).GetRawText().Replace(" ", "", StringComparison.Ordinal).ToLowerInvariant();
        Require(disasm.ExitCode == 0 && raw.Contains("findfirstfilea") && raw.Contains("orbl,0ffh") &&
            raw.Contains("xoral,bl") && raw.Contains("decbl") && raw.Contains("addal,0d0h") && raw.Contains("cmpal,31h") &&
            raw.Contains("addal,0d9h") && raw.Contains("shlesi,4"), "Valkyria rolling decoder and ASCII-hex disassembly " + raw);
        var plan = CoEmuPlanBuilder.Build(source);
        using (var host = new CoEmuHost(emu, Directory.CreateDirectory(Path.Combine(area, "native")).FullName))
        {
            host.SetProfileConsent(true);
            var result = host.RunAsync(plan, new(Path.GetFileName(target), [new(0x3106, "cdecl", [])]))
                .WaitAsync(TimeSpan.FromSeconds(30)).GetAwaiter().GetResult();
            Require(result is { Ok: false, IsolationMode: "appcontainer-zero-cap", Report.Ok: false, Report.StopReason: "import-hit" or "unmapped-read" },
                "Valkyria boundary stop " + result.Code);
            Require(host.ActualProcessStartCount == 1 && host.ActiveProcesses == 0, "Valkyria process cleanup");
            Console.WriteLine($"M4[04] stopReason={result.Report!.StopReason} nativeInstructions={result.Report.InsnCount}");
        }
        byte[] bytes = new byte[64];
        using (var stream = File.OpenRead(archive)) stream.ReadExactly(bytes);
        byte[] expected = bytes.Select((value, index) => (byte)(value ^ (byte)(255 - index))).ToArray();
        string rows = Encoding.ASCII.GetString(expected);
        Require(Enumerable.Range(0, 4).All(i => rows.AsSpan(i * 16, 8).StartsWith("menu") &&
            rows.Substring(i * 16 + 8, 8).All(char.IsAsciiHexDigit)), "ODN ASCII-hex field evidence");
        var spec = new DeclarativeArchiveSpec
        {
            SpecVersion = 2, Count = new() { Offset = 0, Width = 4 }, DirectoryOffset = 4,
            Entries = new() { NameKind = "fixed", RecordSize = 16, NameLength = 8,
                Offset = new() { Offset = 8, Width = 4 }, StoredLength = new() { Offset = 12, Width = 4 } },
            PayloadTransforms = [new() { Kind = "xor-rolling", Seed = 255, Step = 1, Mode = "sub" }]
        };
        // Verify the rolling transform in isolation; the ODN directory encodes offsets as
        // hexadecimal text and does not fit the declarative binary-integer entry grammar.
        var oracle = agent.VerifyOracleLocalEngine(archive, spec,
            [new() { Stage = "payload", SourceOffset = 0, SourceLength = 64, ExpectedHex = Convert.ToHexStringLower(expected) }]);
        Require(oracle.ExitCode == 0 && OtherData(oracle).GetProperty("verified").GetBoolean(), "ODN rolling oracle " + OtherData(oracle));
        Console.WriteLine("M4[04] PE rolling xor found; oracle=1/1 64 bytes; ASCII-hex offset fields=4/4; declarative archive grammar boundary");
    }

    private static void MapLargeSample(string root, string source, string target, string label, string emu, string trace)
    {
        string area = TopicCEmuTests.NewDir(root, label);
        string targetPath = Path.Combine(source, target);
        var agent = new AgentCommands(area);
        var info = agent.Pe(targetPath, "info");
        var pe = OtherData(info);
        Require(info.ExitCode == 0 && pe.GetProperty("arch").GetString() == "x86", label + " PE info");
        var sections = pe.GetProperty("sections").EnumerateArray().ToArray();
        bool Has(string name, string flag) => sections.Any(s => s.GetProperty("name").GetString() == name && s.GetProperty("flags").GetString() == flag);
        if (label == "QLIE") Require(Has(".text", "RX") && Has(".itext", "RX") && sections.Any(s => s.GetProperty("name").GetString() == ".bss"), "QLIE mapped sections");
        else Require(sections.Any(s => s.GetProperty("name").GetString() == ".data" && s.GetProperty("hasBssTail").GetBoolean()), "Mashiro .data BSS tail");
        Require(PeStaticAnalyzer.TryParseRva(pe.GetProperty("entryPointRva").GetString(), out uint entry), "entry RVA");
        var watch = Stopwatch.StartNew();
        var emuPlan = CoEmuPlanBuilder.Build(source);
        double emuBuildMs = watch.Elapsed.TotalMilliseconds;
        watch.Restart();
        var traceLimits = new CoTraceLimits(MaxSampleBytes: 4L << 30);
        string[] archives = label == "QLIE" ? ["GameData/data0.pack", "GameData/data1.pack", "GameData/data7.pack", "GameData/data8.pack"] :
            ["bg.dat", "bgm.dat", "mov.dat", "mov1.dat", "scr.dat", "se.dat", "st.dat", "sys.dat", "voice.dat"];
        var tracePlan = CoTracePlanBuilder.Build(source, executableRelativePath: target, archiveRelativePaths: archives, limits: traceLimits);
        double traceBuildMs = watch.Elapsed.TotalMilliseconds;
        long emuBytes = emuPlan.Files.Sum(f => f.Bytes);
        Require(emuBytes > 3_000_000_000 && tracePlan.TotalBytes > 3_000_000_000 &&
            emuPlan.Files.Any(f => f.RelativePath == target && f.Kind == "pe-x86"), label + " multi-GB selection");
        string[] tools = [CoTraceContract.Action, CoEmuContract.Action];
        string[] components = [CoTraceContract.Component, CoEmuContract.Component];
        var binding = new CoTaskBinding("scan", "m4-" + label, "", Path.Combine(area, "unpublished"), source, 0,
            "m4-test", "", Directory.CreateDirectory(Path.Combine(area, "policy-stage")).FullName, new(), tools,
            new(TimeSpan.FromMinutes(2), 64, 1024, 9, 2))
        {
            TracePlan = tracePlan, TraceLimits = traceLimits, EmuPlan = emuPlan, EmuLimits = new(),
            Components = new() { [CoTraceContract.Component] = targetPath, [CoEmuContract.Component] = targetPath }
        };
        using var worker = new CoWorkerHost(Path.Combine(area, "no-worker"), binding.StagingRoot, traceDir: trace, traceLimits: traceLimits, emuDir: emu);
        Require(worker.TraceAvailabilityError == null && worker.EmuAvailabilityError == null, label + " dual component availability");
        watch.Restart();
        using var task = new CoTaskPolicy(binding, worker);
        double constructMs = watch.Elapsed.TotalMilliseconds;
        watch.Restart();
        bool accepted = task.Decide(true, [], tools, CoWritePolicy.StageOnly, false, components);
        double decideMs = watch.Elapsed.TotalMilliseconds;
        Console.WriteLine($"M4[05] {label} emuBytes={emuBytes} traceBytes={tracePlan.TotalBytes} emuBuildMs={emuBuildMs:F1} traceBuildMs={traceBuildMs:F1} policyMs={constructMs:F1} decideMs={decideMs:F1}");
        Require(accepted && task.Snapshot() is { State: CoTaskState.Active, CanCommit: false, Counters.ExecutorStartCount: 0 } && decideMs < 200,
            label + " dual authorization/performance");
        using (var host = new CoEmuHost(emu, Directory.CreateDirectory(Path.Combine(area, "native")).FullName))
        {
            host.SetProfileConsent(true);
            var result = host.RunAsync(emuPlan, new(target, [new(entry, "cdecl", [])]))
                .WaitAsync(TimeSpan.FromSeconds(30)).GetAwaiter().GetResult();
            Require(result is { IsolationMode: "appcontainer-zero-cap", Report.Calls.Length: 1, Report.InsnCount: > 0 } &&
                result.Report.StopReason is "returned" or "import-hit" or "unmapped-read" or "unmapped-write" or "unmapped-fetch" or "insn-limit" or "wx-violation" or "privileged-insn" or "stack-imbalance",
                label + " PE safe stop " + result.Code);
            Require(host.ActualProcessStartCount == 1 && host.ActiveProcesses == 0, label + " process cleanup");
            Console.WriteLine($"M4[05] {label} entryRva=0x{entry:X} stopReason={result.Report!.StopReason} nativeInstructions={result.Report.InsnCount} isolation={result.IsolationMode}");
        }
    }
}
