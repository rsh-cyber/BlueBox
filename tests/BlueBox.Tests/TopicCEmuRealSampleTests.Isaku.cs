using System.Buffers.Binary;
using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using BlueBox.Core;
using BlueBox.Desktop;

internal static partial class TopicCEmuRealSampleTests
{
    private const string IsakuTarget = "AI5WIN.exe";
    private const int IsakuRecordSize = 28;
    private const string IsakuMusic = "MUSIC.arc";
    private const string IsakuVoice = "VOICE.ARC";

    private static void RunIsaku(string root, string? source, string emu, string trace, Action<string, Action> test)
    {
        if (source == null)
        {
            Console.WriteLine("SKIP M4-1 ISAKU MUSIC: sample unavailable");
            Console.WriteLine("SKIP M4-2 ISAKU VOICE: sample unavailable");
            return;
        }

        test("M4-1 ISAKU MUSIC / trace, PE, native directory oracle and confirmed archive extraction", () =>
            Guarded(source, () =>
            {
                string work = Directory.CreateDirectory(Path.Combine(root, "isaku-music")).FullName;
                string portable = Directory.CreateDirectory(Path.Combine(work, "portable")).FullName;
                var commands = new AgentCommands(portable);
                string original = Path.Combine(source, IsakuMusic);
                string target = Path.Combine(source, IsakuTarget);

                var tracePlan = CoTracePlanBuilder.Build(source, IsakuTarget, archiveRelativePaths: [IsakuMusic]);
                IsakuCheck(tracePlan.Files.Where(file => file.Kind == "archive").Select(file => file.RelativePath)
                    .SequenceEqual([IsakuMusic], StringComparer.OrdinalIgnoreCase), "MUSIC not explicitly selected for trace");
                using (var host = new CoTraceHost(trace, Directory.CreateDirectory(Path.Combine(work, "trace-stage")).FullName))
                {
                    host.SetProfileConsent(true);
                    var result = host.RunAsync(tracePlan).GetAwaiter().GetResult();
                    var report = result.Report;
                    var reads = report?.ArchiveReads.Where(read => read.RelativePath.Equals(IsakuMusic, StringComparison.OrdinalIgnoreCase)).ToArray() ?? [];
                    var callers = reads.SelectMany(read => read.Clusters).Select(cluster => cluster.Caller).Distinct().ToArray();
                    Console.WriteLine($"M4-1 Layer1 trace: code={result.Code}, detail={result.Detail}, isolation={result.IsolationMode}, stop={report?.StopReason ?? "no-report"}, targetExit={report?.Target.ExitCode}, rawReads={report?.Diagnostics.TotalRawReads ?? 0}, musicReadCalls={reads.Sum(read => read.TotalReadCalls)}, musicReadBytes={reads.Sum(read => read.TotalBytesRead)}, clusters={reads.Sum(read => read.Clusters.Length)}, callers={(callers.Length == 0 ? "(none)" : string.Join(",", callers))}");
                    IsakuCheck(result.Code is "ok" or "trace-target-failed" &&
                        result.IsolationMode == "appcontainer-zero-cap" && result.ProcessId > 0 && report != null,
                        "Layer 1 did not produce an isolated target observation");
                    // Real startup may request other game resources first. Report the actual
                    // observation, while keeping the explicit one-archive authorization intact.
                }

                var info = IsakuData(commands.Pe(target, "info"), "PE info");
                var disasm = IsakuData(commands.Pe(target, "disasm", rva: "0x4C00", count: 32), "PE disasm");
                var instructions = disasm.GetProperty("instructions").EnumerateArray().ToArray();
                var compact = instructions.Select(row => row.GetProperty("text").GetString()!.Replace(" ", "", StringComparison.Ordinal).ToLowerInvariant()).ToArray();
                IsakuCheck(info.GetProperty("arch").GetString() == "x86" && instructions.Length == 32 &&
                    compact.Contains("xorecx,0aa55aa55h") && compact.Contains("xorecx,55aa55aah") &&
                    compact.Contains("ret8"), "disassembly did not contain the expected fixed-record loop");
                Console.WriteLine($"M4-1 StageA: arch=x86, section={disasm.GetProperty("sectionName").GetString()}, rva=0x4c00, instructions={instructions.Length}, xor-immediates=2, ret8=true");

                var emuPlan = CoEmuPlanBuilder.Build(source);
                byte[] truth;
                using (var host = new CoEmuHost(emu, Directory.CreateDirectory(Path.Combine(work, "emu-stage")).FullName))
                {
                    host.SetProfileConsent(true);
                    truth = IsakuEmulate(host, emuPlan, IsakuMusic, 4, 2);
                    IsakuCheck(host.ActualProcessStartCount == 1 && host.ActiveProcesses == 0, "MUSIC emulator launch accounting");
                }
                int firstSize = BinaryPrimitives.ReadInt32LittleEndian(truth.AsSpan(20, 4));
                int firstOffset = BinaryPrimitives.ReadInt32LittleEndian(truth.AsSpan(24, 4));
                IsakuCheck(Encoding.ASCII.GetString(truth.AsSpan(0, 20)).TrimEnd('\0') == "ELFLOGO1.WAV" &&
                    firstSize == 146162 && firstOffset == 2944, "MUSIC first native record differs from known sample");
                Console.WriteLine($"M4-1 StageB: readback={truth.Length}, firstName=ELFLOGO1.WAV, storedLength={firstSize}, offset={firstOffset}");
                var spec = IsakuSpec();
                IsakuOracle(commands, original, spec,
                    [IsakuCase(4, truth.AsSpan(0, IsakuRecordSize)), IsakuCase(32, truth.AsSpan(IsakuRecordSize, IsakuRecordSize))],
                    "M4-1");

                string blind = Directory.CreateDirectory(Path.Combine(work, "blind")).FullName;
                string archive = Path.Combine(blind, "blind_music.m4arc");
                File.Copy(original, archive);
                IsakuCheck(SafeFiles.HashFile(original).Equals(SafeFiles.HashFile(archive), StringComparison.OrdinalIgnoreCase),
                    "blind copy differs from the original");
                var scan = commands.Scan(blind);
                var scanData = JsonSerializer.SerializeToElement(scan.Data, DataJson.LineOptions);
                IsakuCheck(scanData.GetProperty("entrances").EnumerateArray().All(entry => !entry.GetProperty("canExtract").GetBoolean()) &&
                    scanData.GetProperty("localEngineMatches").GetArrayLength() == 0, "built-in reader or prior confirmed rule can extract the blind copy");
                Console.WriteLine("M4-1 blind scan: canExtract=false, localEngineMatches=0");

                var rule = IsakuRule(spec, ".m4arc");
                IsakuDryRun(commands, archive, rule, 10, "M4-1");
                string staged = Directory.CreateDirectory(Path.Combine(work, "staged")).FullName;
                using (var stream = File.OpenRead(archive))
                {
                    var member = DeclarativeArchiveReader.ReadMembers(stream, blind, spec, default).First();
                    IsakuCheck(member.Name == "ELFLOGO1.WAV" && member.StoredSize == firstSize && member.Offset == firstOffset,
                        "declarative first member differs from native record");
                    // Native readback supplies the independent coordinates for this
                    // untransformed WAV. Check the declarative path against that range.
                    stream.Position = firstOffset;
                    byte[] witness = new byte[firstSize];
                    stream.ReadExactly(witness);
                    IsakuCheck(witness.AsSpan().SequenceEqual(LocalEngineVerifier.ReplayBytes(member.Decode(), default)) &&
                        IsakuWav(member.Name, witness), "first witness WAV disagrees with its native directory coordinates");
                    File.WriteAllBytes(Path.Combine(staged, member.Name), witness);
                }
                string intake = Path.Combine(work, "intake");
                var ingested = IsakuData(commands.Ingest(staged, intake, sourceRoot: blind), "MUSIC ingest");
                var witnessAsset = ProjectRepository.Open(intake).Assets.Single();
                IsakuCheck(ingested.GetProperty("assets").GetInt32() == 1 && ingested.GetProperty("rejected").GetInt32() == 0 &&
                    witnessAsset.Kind == "audio" && witnessAsset.ExternalMediaFormat == "wav" && witnessAsset.Error.Length == 0 &&
                    witnessAsset.Sha256.Equals(SafeFiles.HashFile(Path.Combine(staged, "ELFLOGO1.WAV")), StringComparison.OrdinalIgnoreCase) &&
                    IsakuData(commands.Probe(witnessAsset.RawPath, "audio"), "ingested WAV probe").GetProperty("verified").GetBoolean(),
                    "witness was not accepted by the ingest pipeline");
                var store = new LocalEngineStore(portable);
                var proposed = IsakuData(commands.LocalEnginePropose(archive, intake, rule), "MUSIC local-engine propose");
                string id = proposed.GetProperty("proposal").GetProperty("id").GetString()!;
                IsakuCheck(proposed.GetProperty("confirmationRequired").GetBoolean() && store.List().Confirmed.Count == 0,
                    "proposal did not await explicit confirmation");
                var confirmed = store.ConfirmProposal(id);
                IsakuCheck(confirmed.Verification is { IndependentlyReproduced: true, ValidAssets: 1, ValidRate: 1 } &&
                    store.List().Confirmed.Single().Id == id, "witness replay or confirmation failed");
                Console.WriteLine("M4-1 proposal: ingested=1, independentlyReproduced=true, confirmed=1");

                string output = Path.Combine(work, "extracted");
                var extracted = IsakuData(commands.ExtractAsync(blind, output, compose: false, enableSemantic: false)
                    .GetAwaiter().GetResult(), "MUSIC ExtractAsync");
                var project = ProjectRepository.Open(output);
                IsakuCheck(File.Exists(Path.Combine(output, "bluebox.project.json")) &&
                    extracted.GetProperty("resolutionTier").GetString() == LocalEngineResolution.Mechanical &&
                    extracted.GetProperty("localEngineMatches").EnumerateArray().Any(match => match.GetProperty("id").GetString() == id) &&
                    project.Assets.Count == 105, "confirmed mechanical extraction did not export all 105 members");
                using var moduleReport = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(output, "诊断", "提取模块报告.json")));
                IsakuCheck(moduleReport.RootElement.GetProperty("decoders").GetProperty("local-declarative").GetInt32() == 105,
                    "extraction did not route 105 members through local-declarative");
                // Verify the raw files independently and compare every one with its
                // directory member and original archive payload.
                using var music = File.OpenRead(archive);
                var members = DeclarativeArchiveReader.ReadMembers(music, blind, spec, default).ToArray();
                var byName = project.Assets.ToDictionary(asset => asset.OriginalName ?? asset.Name, StringComparer.OrdinalIgnoreCase);
                int failedAssets = 0;
                foreach (var member in members)
                {
                    if (!byName.TryGetValue(member.Name, out var asset) ||
                        !asset.Name.EndsWith(".wav", StringComparison.OrdinalIgnoreCase) || !File.Exists(asset.RawPath))
                    {
                        failedAssets++;
                        continue;
                    }
                    byte[] raw = File.ReadAllBytes(asset.RawPath);
                    byte[] expected = LocalEngineVerifier.ReplayBytes(member.Decode(), default);
                    var audio = IsakuData(commands.Probe(asset.RawPath, "audio"), "project WAV probe");
                    if (!raw.AsSpan().SequenceEqual(expected) || !IsakuWav(member.Name, raw) ||
                        !audio.GetProperty("verified").GetBoolean() || !audio.GetProperty("boundaryConfirmed").GetBoolean())
                        failedAssets++;
                }
                Console.WriteLine($"M4-1 full extraction: reader=local-declarative, directory={members.Length}, assets={project.Assets.Count}, verifiedWav={members.Length-failedAssets}, failedAssets={failedAssets}");
                IsakuCheck(members.Length == 105 && failedAssets == 0, "full-project asset and audio gate failed");
            }));

        test("M4-2 ISAKU VOICE / native first, middle and last oracle, dry-run and directory performance", () =>
            Guarded(source, () =>
            {
                string work = Directory.CreateDirectory(Path.Combine(root, "isaku-voice")).FullName;
                var commands = new AgentCommands(Directory.CreateDirectory(Path.Combine(work, "portable")).FullName);
                var spec = IsakuSpec();
                string voice = Path.Combine(source, IsakuVoice);
                var plan = CoEmuPlanBuilder.Build(source);
                int[] records = [0, 4143, 8285];
                List<LocalEngineOracleCase> cases = [];
                using (var host = new CoEmuHost(emu, Directory.CreateDirectory(Path.Combine(work, "emu-stage")).FullName))
                {
                    host.SetProfileConsent(true);
                    foreach (int index in records)
                    {
                        long offset = 4L + index * IsakuRecordSize;
                        byte[] truth = IsakuEmulate(host, plan, IsakuVoice, offset, 1);
                        cases.Add(IsakuCase(offset, truth));
                    }
                    IsakuCheck(host.ActualProcessStartCount == 3 && host.ActiveProcesses == 0, "VOICE emulator launch accounting");
                }
                IsakuOracle(commands, voice, spec, cases.ToArray(), "M4-2");
                using var input = File.OpenRead(voice);
                var watch = Stopwatch.StartNew();
                var members = DeclarativeArchiveReader.ReadMembers(input, source, spec, default).ToArray();
                watch.Stop();
                Console.WriteLine($"M4-2 full directory: rows={members.Length}, elapsedMs={watch.Elapsed.TotalMilliseconds:F2}, size={input.Length}");
                IsakuCheck(members.Length == 8286 && watch.ElapsedMilliseconds < 2000, "VOICE directory count or timing exceeded acceptance");
                foreach (int index in records)
                {
                    var member = members[index];
                    byte[] truth = Convert.FromHexString(cases[Array.IndexOf(records, index)].ExpectedHex!);
                    byte[] wav = LocalEngineVerifier.ReplayBytes(member.Decode(), default);
                    IsakuCheck(member.Name == Encoding.ASCII.GetString(truth.AsSpan(0, 20)).TrimEnd('\0') &&
                        member.StoredSize == BinaryPrimitives.ReadInt32LittleEndian(truth.AsSpan(20, 4)) &&
                        member.Offset == BinaryPrimitives.ReadInt32LittleEndian(truth.AsSpan(24, 4)) &&
                        member.Name.EndsWith(".wav", StringComparison.OrdinalIgnoreCase) &&
                        wav.Length >= 38 && wav.AsSpan(12, 4).SequenceEqual("fmt "u8) &&
                        BinaryPrimitives.ReadUInt16LittleEndian(wav.AsSpan(20, 2)) == 0x11 && IsakuWav(member.Name, wav),
                        "VOICE native directory metadata or sampled WAV differs");
                }
                Console.WriteLine("M4-2 sampled directory records and WAV payload gate: 3/3 (0,4143,8285), sourceCodec=IMA ADPCM");
                IsakuDryRun(commands, voice, IsakuRule(spec, ".arc"), 32, "M4-2");
            }));
    }

    private static DeclarativeArchiveSpec IsakuSpec() => new()
    {
        SpecVersion = 2,
        Count = new() { Offset = 0, Width = 4 },
        DirectoryOffset = 4,
        DirectoryResetPerEntry = true,
        DirectoryTransforms = [new() { Kind = "xor-const", KeyHex = new string('5', 40) + "55aa55aaaa55aa55" }],
        Entries = new()
        {
            NameLength = 20, RecordSize = IsakuRecordSize,
            StoredLength = new() { Offset = 20, Width = 4 }, Offset = new() { Offset = 24, Width = 4 }
        }
    };

    private static LocalEngineProposal IsakuRule(DeclarativeArchiveSpec spec, string extension) => new()
    {
        Name = "ELF ISAKU fixed 28-byte directory",
        EngineId = "m4-isaku-directory",
        ExecutionKind = "declarative-archive",
        Extensions = [extension],
        DeclarativeSpec = spec
    };

    private static byte[] IsakuEmulate(CoEmuHost host, CoEmuPlan plan, string archive, long offset, uint count)
    {
        int length = checked((int)count * IsakuRecordSize);
        var request = new CoEmuRequestSpec(IsakuTarget,
            [new(0x4c00, "stdcall", [new("output-ptr"), new("const", Value: count)])],
            Inputs: [new("records", "file-slice", RelPath: archive, Offset: offset, Length: length)],
            Output: new(length, InitFromInput: "records"), Readbacks: [new("output", length)]);
        IsakuCheck(request.ValidateAgainst(plan, new()) == null, "native record request was outside the frozen plan");
        var result = host.RunAsync(plan, request).GetAwaiter().GetResult();
        Console.WriteLine($"M4 native record readback: archive={archive}, offset={offset}, length={length}, code={result.Code}, isolation={result.IsolationMode}, insns={result.Report?.InsnCount}, stop={result.Report?.StopReason}");
        IsakuCheck(result is { Ok: true, Report.Ok: true, Report.Readbacks.Length: 1, IsolationMode: "appcontainer-zero-cap" },
            "isolated CPU record decode failed: " + result.Code);
        var read = result.Report!.Readbacks[0];
        byte[] bytes = Convert.FromHexString(read.Hex);
        IsakuCheck(read.Length == length && bytes.Length == length &&
            Convert.ToHexString(SHA256.HashData(bytes)).Equals(read.Sha256, StringComparison.OrdinalIgnoreCase),
            "native readback length or SHA-256 disagreement");
        return bytes;
    }

    private static LocalEngineOracleCase IsakuCase(long offset, ReadOnlySpan<byte> truth) => new()
    {
        Stage = "directory", SourceOffset = offset, SourceLength = IsakuRecordSize,
        RelativePosition = 0, ExpectedHex = Convert.ToHexString(truth)
    };

    private static void IsakuOracle(AgentCommands commands, string source, DeclarativeArchiveSpec spec,
        LocalEngineOracleCase[] cases, string label)
    {
        var result = commands.VerifyOracleLocalEngine(source, spec, cases);
        var data = JsonSerializer.SerializeToElement(result.Data, DataJson.LineOptions);
        bool verified = data.GetProperty("verified").GetBoolean();
        Console.WriteLine($"{label} verify-oracle: exitCode={result.ExitCode}, verified={verified}, realSliceCaseCount={data.GetProperty("realSliceCaseCount").GetInt32()}, expectedSource=native-emu");
        IsakuCheck(result.ExitCode == 0 && verified && data.GetProperty("realSliceCaseCount").GetInt32() == cases.Length &&
            data.GetProperty("cases").EnumerateArray().All(item => item.GetProperty("matched").GetBoolean() &&
                item.GetProperty("inputSource").GetString() == "source-slice" && item.GetProperty("relativePosition").GetInt64() == 0),
            "directory oracle verification failed");
    }

    private static void IsakuDryRun(AgentCommands commands, string source, LocalEngineProposal rule, int count, string label)
    {
        var result = commands.DryRunLocalEngine(source, rule, count);
        var data = JsonSerializer.SerializeToElement(result.Data, DataJson.LineOptions);
        var summary = data.GetProperty("summary");
        Console.WriteLine($"{label} dry-run: exitCode={result.ExitCode}, sampled={summary.GetProperty("sampledCount").GetInt32()}, verified={summary.GetProperty("verifiedCount").GetInt32()}, failed={summary.GetProperty("failedCount").GetInt32()}, readyForProposal={summary.GetProperty("readyForProposal").GetBoolean()}");
        IsakuCheck(result.ExitCode == 0 && summary.GetProperty("sampledCount").GetInt32() == count &&
            summary.GetProperty("verifiedCount").GetInt32() == count && summary.GetProperty("failedCount").GetInt32() == 0 &&
            summary.GetProperty("readyForProposal").GetBoolean() &&
            data.GetProperty("samples").EnumerateArray().All(item => item.GetProperty("verifiedKind").GetString() == "wav"),
            "dry-run WAV acceptance failed");
    }

    private static bool IsakuWav(string name, byte[] payload) =>
        payload.Length >= 12 && payload.AsSpan(0, 4).SequenceEqual("RIFF"u8) &&
        payload.AsSpan(8, 4).SequenceEqual("WAVE"u8) &&
        LocalEngineVerifier.VerifiedPayloadKind(name, payload, default) == "wav";

    private static JsonElement IsakuData(AgentResult result, string operation)
    {
        IsakuCheck(result.ExitCode == 0, operation + " failed: " + result.ExitCode);
        return JsonSerializer.SerializeToElement(result.Data, DataJson.LineOptions);
    }

    private static void IsakuCheck(bool condition, string reason)
    {
        if (!condition) throw new InvalidDataException(reason);
    }
}
