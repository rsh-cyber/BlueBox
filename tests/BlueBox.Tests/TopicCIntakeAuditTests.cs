using System.Buffers.Binary;
using System.IO;
using System.IO.Compression;
using System.Text;
using BlueBox.Core;
using static Task029CliTests;

internal static partial class TopicCIntakeAuditTests
{
    private sealed class Inputs(string root)
    {
        internal readonly List<CoHxReceipt> Rows = [];
        internal string FileName(string relative) => SafeFiles.Child(root, "extract/" + relative);
        internal void Add(string relative, byte[] data, string archive = "scn.xp3")
        {
            string file = FileName(relative);
            string hash = SafeFiles.WriteNew(file, data);
            var id = new CoHxMemberIdentity("edition", archive, new string('A', 64), Rows.Count + 1,
                relative, -1, 0, "", "", MappedPayload.Adler(data).ToString("X8"));
            Rows.Add(new(id, "verified", data.LongLength, hash, id.ExpectedAdler32,
                Xp3HxNameResolver.Magic(data), relative, "outer-plain"));
        }
        internal CoScriptVoiceResult Audit(int? scripts = null, int? voices = null, CancellationToken token = default) =>
            CoScriptVoiceStage.Audit(root, Rows, scripts, voices, token);
    }

    internal static void Run(string root, Action<string, Action> test)
    {
        RegisterLayerTests(root, test);
        RegisterMediaTests(root, test);
        RegisterVoiceDiagnosticsTests(root, test);
        RegisterAnonymousTextTests(root, test);
        test("TASK-086 KAG plain and all TextStream modes retain speakers, choice locations and TJS candidates", () =>
        {
            string folder = Path.Combine(root, "audit-kag");
            var set = new Inputs(folder);
            const string script = "[speaker name=案内]台詞[p]\n[link target=*a]選択[endlink]\n旁白[p]";
            set.Add("base.ks", Encoding.UTF8.GetBytes(script));
            for (byte mode = 0; mode <= 2; mode++)
                set.Add($"text{mode}.ks", Task039bStandPresetTests.EncodeTextStream(script, mode));
            set.Add("dummy_check.ks", "テスト[p]"u8.ToArray());
            set.Add("sysscn/menu.ks", "選單[p]"u8.ToArray());
            set.Add("init.tjs", "throw new Exception();"u8.ToArray());
            set.Add("compiled.bin", "TJS2100\0DATA"u8.ToArray());
            set.Add("unknown.scn", [0, 1, 0, 3, 7, 31]);
            File.WriteAllText(set.FileName("untrusted.ks"), "unauthorized[p]");
            var result = set.Audit();
            Require(result.Summary is { Status: "verified", KagScripts: 6, MainDialogueCount: 8, ChoiceCount: 4,
                TjsCandidates: 2, UnknownScriptCandidates: 1, SystemOrTestCount: 2, LocatedLines: 14,
                NamedLineCount: 4, SpeakerCount: 1 } && result.Lines.All(l => l.SourceLine > 0 && l.SourceScope != "") &&
                result.Lines.Single(l => l.SourceScript == "dummy_check.ks") is
                    { SourceLine: 1, SourceScope: "lines[0].entries[0]", Kind: "test-text", Speaker: "" } &&
                result.Lines.Single(l => l.SourceScript == "sysscn/menu.ks") is
                    { SourceLine: 1, SourceScope: "lines[0].entries[0]", Kind: "system-text", Speaker: "" } &&
                result.Lines.All(l => l.SourceScript != "untrusted.ks") &&
                set.Rows.All(r => SafeFiles.HashFile(set.FileName(r.RelativePath)) == r.Sha256), "KAG counts or provenance.");
            string manifest = Path.Combine(folder, result.Summary.Manifest);
            string hash = SafeFiles.HashFile(manifest);
            Require(set.Audit().Summary.LocatedLines == 14 && SafeFiles.HashFile(manifest) == hash,
                "Duplicate audit changed the manifest.");
            try { set.Audit(token: new CancellationToken(true)); throw new Exception("Cancellation ignored."); }
            catch (OperationCanceledException) { }
            Require(SafeFiles.HashFile(manifest) == hash && !Directory.EnumerateFiles(folder, "*.part").Any(),
                "Cancellation overwrote the prior checkpoint.");
            File.WriteAllBytes(set.FileName("base.ks"), new byte[Encoding.UTF8.GetByteCount(script)]);
            try { set.Audit(); throw new Exception("Same-length script change accepted."); }
            catch (InvalidDataException ex) when (ex.Message == "input-changed") { }
        });

        test("TASK-086 PSB v2/v3, MDF and LZ4 keep language slots, offsets, patches and reject PIMG as dialogue", () =>
        {
            string folder = Path.Combine(root, "audit-psb");
            var set = new Inputs(folder);
            byte[] sample = Task033AtriMediaTests.SceneFixture();
            set.Add("scn/side.psb", PsbScenarioTests.ScenarioFixture(2));
            set.Add("scn/main.bin", Mdf(sample));
            set.Add("patch/main.scn", Lz4(sample), "unencrypted.xp3");
            set.Add("evimage/one.psb", TopicCComposePlanTests.Fixture("csv-stack"), "evimage.xp3");
            set.Add("stand.mtn", [0, 0, 0, 0], "unencrypted.xp3");
            Require(CoScriptVoiceStage.IsPimg(folder, set.Rows[3], default) &&
                !CoScriptVoiceStage.IsPimg(folder, set.Rows[0], default), "PIMG and PSB mixed.");
            var result = set.Audit();
            Require(result.Summary is { Status: "verified", PsbScenarios: 3, MainDialogueCount: 5, PatchDialogueCount: 0, ExternalDialogueCount: 2,
                    MultilingualRows: >= 2, VariantCount: >= 4, NamedLineCount: > 0, MotionContainers: 1, UnknownScriptCandidates: 0 } &&
                result.Summary.ExternalComparison is { UniqueVoicePairs: 1, ChangedTextPairs: 0, ChangedSpeakerPairs: 0,
                    MatchingScopePairs: 1 } &&
                result.Summary.ScriptArchives.Single(s => s.Archive == "unencrypted.xp3") is
                    { Body: 2, VoiceReferences: 1, Scripts: 1 } &&
                result.Lines.All(l => l.SourceScope.StartsWith("scenes[", StringComparison.Ordinal) && l.ScriptOffset > 0) &&
                result.Lines.Any(l => l is { Speaker: "Narrator A", ScriptVariants.Count: 2, SourceLayer: "external", PatchOnly: false }) &&
                result.VoiceStems.Contains("line_01") && result.VoiceStems.Contains("one") && result.VoiceStems.Contains("two"),
                "Scenario roles, offsets or references missing.");
            DataJson.Save(Path.Combine(root, "audit-synthetic-scripts.json"), result.Summary);
        });

        test("TASK-086 PSB selectors are independently located choices, never counted as body or guessed voices", () =>
        {
            var set = new Inputs(Path.Combine(root, "audit-selects"));
            set.Add("main.scn", Selects());
            var result = set.Audit();
            Require(result.Summary is { MainDialogueCount: 1, ChoiceCount: 2, NamedLineCount: 1, VoiceReferences: 0 } &&
                result.Lines.Select(l => l.Kind).SequenceEqual(["dialogue", "choice", "choice"]) &&
                result.Lines[2].SourceScope == "scenes[0].selects[1]" && result.Lines[2].ScriptOffset > 0 &&
                result.Lines[2].ScriptVariants?.Single().Text == "Go back" && result.Lines[2].Original == "戻る",
                "Choice labels, localization, kind or source offsets lost.");
        });

        test("TASK-086 nine choices do not pass as body dialogue", () =>
        {
            var set = new Inputs(Path.Combine(root, "audit-choice"));
            set.Add("broken.ks", Encoding.UTF8.GetBytes(string.Join("\n",
                Enumerable.Range(1, 9).Select(n => $"[link target=*r{n}]选项{n}[endlink]"))));
            Require(set.Audit().Summary is { Status: "script-body-missing", ChoiceCount: 9, MainDialogueCount: 0 },
                "Choice-only loss was accepted.");
        });

        test("TASK-113 twenty four Opus streams share a decoder but each yields its own verified measurement", () =>
        {
            var samples = new Inputs(Path.Combine(root, "audit-opus-batch"));
            var opus = Task034IntakeTests.Opus();
            for (int i = 0; i < 24; ++i) samples.Add($"snd{i}.opus", opus, "voice.xp3");
            samples.Add("broken.opus", opus[..^1], "voice.xp3");
            var result = samples.Audit();
            Require(result.Summary is { VerifiedAudioFiles: 24, FailedAudioFiles: 1,
                Metrics: { BatchConfirmedTracks: 24, OpusConfirmedTracks: 24, OpusBatches: 1, IndividualRechecks: 0 } } &&
                result.Audio.Take(24).All(p => p.Format == "ogg-opus" && p.Samples > 0 && p.Samples == p.DeclaredFrames &&
                    p.Samples == p.DecodedFrames) && result.Audio.Last().Status == "audio-decode-failed",
                "Opus batch missing or evidence not isolated: " + System.Text.Json.JsonSerializer.Serialize(result.Summary.Metrics));
        });

        test("TASK-113 individual Opus fallback requires exact positive frames and isolates a damaged neighbor", () =>
        {
            var samples = new Inputs(Path.Combine(root, "audit-opus-fallback"));
            var opus = Task034IntakeTests.Opus();
            samples.Add("valid.opus", opus, "voice.xp3");
            samples.Add("broken.opus", opus[..^1], "voice.xp3");
            var result = samples.Audit();
            Require(result.Summary is { VerifiedAudioFiles: 1, FailedAudioFiles: 1,
                    Metrics: { OpusBatches: 0, OpusConfirmedTracks: 0, IndividualRechecks: 1 } } &&
                result.Audio.Single(a => a.RelativePath == "valid.opus") is
                    { Status: "verified-playable", Samples: 960, DeclaredFrames: 960, DecodedFrames: 960 } &&
                result.Audio.Single(a => a.RelativePath == "broken.opus").Status == "audio-decode-failed",
                "Opus fallback changed the verified track or accepted a truncated neighbor.");
            Require(CoScriptVoiceStage.OpusFrameIssue(960, 960) == null &&
                CoScriptVoiceStage.OpusFrameIssue(960, 959) == "opus-frame-mismatch" &&
                CoScriptVoiceStage.OpusFrameIssue(960, 961) == "opus-frame-mismatch" &&
                CoScriptVoiceStage.OpusFrameIssue(null, 960) == "opus-frame-mismatch" &&
                CoScriptVoiceStage.OpusFrameIssue(0, 0) == "empty-pcm",
                "Individual Opus measurement accepted missing or mismatched frames.");
            var proof = result.Audio.Single(a => a.Status == "verified-playable");
            Require(!CoScriptVoiceStage.ExactOggBatch([opus.ToArray(), opus.ToArray()],
                [proof with { Samples = 959 }, proof with { Samples = 961 }], default),
                "Opposing one-frame errors canceled out across Opus streams.");
        });

        test("TASK-113 independent multiplexed decode accounts for each stream, not just total PCM", () =>
        {
            var tone = ValkyriaEvidenceTests.CopyVorbisTone();
            var proof = new CoVoiceAudioProof("a", "ogg-vorbis", 1, 8000, 1280, "pending-overlap", "") { Codec = "vorbis" };
            bool Check(CoVoiceAudioProof a, CoVoiceAudioProof b, byte[] second) =>
                CoScriptVoiceStage.ExactOggBatch([tone.ToArray(), second.ToArray()], [a, b], default);
            Require(Check(proof, proof, tone) && !Check(proof with { Samples = 1281 }, proof with { Samples = 1279 }, tone)
                && !Check(proof, proof with { SampleRate = 16000 }, tone)
                && !Check(proof, proof with { Channels = 2 }, tone) && !Check(proof, proof, tone[..^1]),
                "Independent stream measurements did not guard length, channels and rate.");
            try { CoScriptVoiceStage.ExactOggBatch([tone, tone], [proof, proof], new(true)); }
            catch (OperationCanceledException) { return; }
            throw new Exception("Batched decoder ignored cancellation.");
        });

        test("TASK-086 Vorbis overlap requires an independent exact decode and cannot hide missing frames", () =>
        {
            int calls = 0;
            long Confirm() { calls++; return 152108; }
            Require(CoScriptVoiceStage.ConfirmedVorbisTrim(152556, 152108, 0xB8, Confirm) &&
                CoScriptVoiceStage.ConfirmedVorbisTrim(189376, 189016, 0xB8, () => 189016) &&
                !CoScriptVoiceStage.ConfirmedVorbisTrim(152556, 152108, 0xB8, () => 152107) &&
                !CoScriptVoiceStage.ConfirmedVorbisTrim(152556, 152108, 0xB8, () => 0) &&
                !CoScriptVoiceStage.ConfirmedVorbisTrim(152107, 152108, 0xB8, Confirm) &&
                !CoScriptVoiceStage.ConfirmedVorbisTrim(154156, 152108, 0xB8, Confirm) &&
                !CoScriptVoiceStage.ConfirmedVorbisTrim(152556, 152108, 0x8B, Confirm) && calls == 1,
                "Vorbis overlap verification did not require exact PCM length.");
        });

        test("TASK-086 full PCM, Vorbis, Opus, FLAC decoding and six disjoint reference states", () =>
        {
            var set = new Inputs(Path.Combine(root, "audit-voices"));
            var ogg = ValkyriaEvidenceTests.CopyVorbisTone();
            var opus = Task034IntakeTests.Opus();
            var wav = Task030PatchTests.Wave();
            var flac = FlacSilence();
            string[] refs = ["modified|MOD", "dialog", "answer", "music", "track", "absent", "dup", "&f.dynamic",
                "forged", "cut", "bad", "half", "broken", "track|xx_風呂", "../escape"];
            set.Add("references.ks", Encoding.UTF8.GetBytes(string.Join("\n",
                refs.Select(id => $"[voice storage=\"{id}\"]Test[p]"))));
            foreach (var (name, bytes) in new (string, byte[])[]
            {
                ("track.wav", wav), ("dialog.ogg", ogg), ("answer.opus", opus), ("music.flac", flac),
                ("first/dup.wav", wav), ("second/dup.wav", wav), ("modified.wav", wav), ("forged.ogg", "fake audio"u8.ToArray()),
                ("cut.ogg", ogg[..^4]), ("bad.opus", [.. opus[..^1], (byte)(opus[^1] ^ 1)]),
                ("half.wav", wav[..^1]), ("broken.flac", flac[..^3])
            }) set.Add(name, bytes, "voice.xp3");
            var sample = set.Audit(voices: 1);
            Require(!sample.Summary.SampleLimited && sample.Summary.VerifiedAudioFiles == 7 &&
                sample.Summary.FailedAudioFiles == 5 && sample.Summary.MissingReference == 1 &&
                sample.VoiceStems.Contains("music") && !sample.VoiceStems.Contains("escape") &&
                sample.VoiceStems[0] == "dialog" && sample.VoiceStems[^1] == "modified", "Unsafe or clipped stem list.");
            var result = set.Audit();
            DataJson.Save(Path.Combine(root, "audit-synthetic-voices.json"), new { result.Summary, result.Audio });
            Require(result.Summary is { VerifiedPlayable: 4, EffectCandidate: 2, MissingReference: 1, DynamicCall: 2,
                    AmbiguousReference: 1, AudioDecodeFailed: 5, VerifiedAudioFiles: 7, FailedAudioFiles: 5 } &&
                result.Lines.Count(l => l.VoicePaths.Count != 0) == 4 &&
                result.Audio.Any(p => p is { Format: "ogg-opus", Samples: 960, SampleRate: 48000 }) &&
                result.Audio.Any(p => p is { Format: "ogg-vorbis", Samples: > 0 }) &&
                result.Audio.Any(p => p is { Format: "flac", Samples: 256, Channels: 1, SampleRate: 8000 }),
                $"Voice proofs incorrect: {string.Join(", ", result.Audio.Select(a => a.RelativePath + "=" + a.Format))}");
        });
    }

    private static byte[] Selects()
    {
        static byte[] Table(params int[] values) =>
            [0x10, .. BitConverter.GetBytes(values.Length), 0x10, .. values.SelectMany(v => BitConverter.GetBytes(v))];
        static byte[] Objects(int[]? fields, params byte[][] objects)
        {
            int at = 0;
            int[] starts = objects.Select(item => { int n = at; at += item.Length; return n; }).ToArray();
            return [(byte)(fields == null ? 0x20 : 0x21), .. (fields == null ? Array.Empty<byte>() : Table(fields)),
                .. Table(starts), .. objects.SelectMany(item => item)];
        }
        static byte[] Text(byte id) => [0x15, id];
        var body = Objects(null, Text(0), Text(0), Text(1));
        var options = Objects(null, Objects([3], Text(2)), Objects([3], Objects(null, Text(3), Text(4))));
        var scene = Objects([1, 2], Objects(null, body), options);
        var root = Objects([0], Objects(null, scene));
        var bases = new Dictionary<int, int> { [0] = 0 };
        var parents = new Dictionary<int, int>();
        var leaves = new List<int>();
        foreach (string field in new[] { "scenes", "texts", "selects", "text" })
        {
            int node = 0;
            foreach (byte ch in Encoding.ASCII.GetBytes(field))
            {
                int next = bases[node] + ch;
                parents[next] = node;
                bases.TryAdd(next, 256 * bases.Count);
                node = next;
            }
            parents[bases[node]] = node;
            leaves.Add(bases[node]);
        }
        int n = parents.Keys.Max() + 1;
        byte[] names = [.. Table(Enumerable.Range(0, n).Select(k => bases.GetValueOrDefault(k)).ToArray()),
            .. Table(Enumerable.Range(0, n).Select(k => parents.GetValueOrDefault(k)).ToArray()), .. Table(leaves.ToArray())];
        List<byte> strings = [];
        List<int> offsets = [];
        foreach (string value in new[] { "甲", "選択してください", "進む", "戻る", "Go back" })
        {
            offsets.Add(strings.Count);
            strings.AddRange(Encoding.UTF8.GetBytes(value + "\0"));
        }
        byte[] table = Table(offsets.ToArray());
        int objects = 40 + names.Length, indices = objects + root.Length, text = indices + table.Length, end = text + strings.Count;
        int[] pointers = [2, 40, 40, indices, text, end, end, end, objects];
        return [.. "PSB\0"u8, .. pointers.SelectMany(p => BitConverter.GetBytes(p)), .. names, .. root, .. table, .. strings];
    }

    private static byte[] Mdf(byte[] plain)
    {
        using var result = new MemoryStream();
        result.Write("mdf\0"u8);
        result.Write(BitConverter.GetBytes(plain.Length));
        using (var z = new ZLibStream(result, CompressionLevel.Optimal, true)) z.Write(plain);
        return result.ToArray();
    }

    private static byte[] Lz4(byte[] plain)
    {
        var frame = new byte[15 + plain.Length];
        new byte[] { 4, 34, 77, 24, 0x60, 0x70 }.CopyTo(frame, 0);
        frame[6] = (byte)(Lz4Frame.Hash32(frame.AsSpan(4, 2)) >> 8);
        BinaryPrimitives.WriteUInt32LittleEndian(frame.AsSpan(7), (uint)plain.Length | 0x80000000u);
        plain.CopyTo(frame, 11);
        return frame;
    }

    // One constant subframe, 256 silent mono 16-bit samples at 8000 Hz.
    private static byte[] FlacSilence()
    {
        byte[] stream = new byte[42];
        "fLaC"u8.CopyTo(stream);
        stream[4] = 0x80;
        stream[7] = 34;
        stream[8] = stream[10] = 1;
        BinaryPrimitives.WriteUInt64BigEndian(stream.AsSpan(18), 8000UL << 44 | 15UL << 36 | 256UL);
        byte[] frame = [0xff, 0xf8, 0x84, 8, 0, 0, 0, 0, 0, 0, 0];
        frame[5] = (byte)Crc(frame.AsSpan(0, 5), 8, 7);
        BinaryPrimitives.WriteUInt16BigEndian(frame.AsSpan(9), (ushort)Crc(frame.AsSpan(0, 9), 16, 0x8005));
        return [.. stream, .. frame];

        static int Crc(ReadOnlySpan<byte> bytes, int width, int polynomial)
        {
            int result = 0;
            foreach (byte b in bytes)
            {
                result ^= b << (width - 8);
                for (int bit = 0; bit < 8; bit++)
                    result = ((result << 1) ^ ((result & (1 << (width - 1))) == 0 ? 0 : polynomial)) & ((1 << width) - 1);
            }
            return result;
        }
    }
}
