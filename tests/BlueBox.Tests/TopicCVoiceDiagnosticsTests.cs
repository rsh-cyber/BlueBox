using System.Buffers.Binary;
using System.IO;
using System.Text;
using System.Text.Json;
using BlueBox.Core;
using static Task029CliTests;

internal static partial class TopicCIntakeAuditTests
{
    private static void RegisterVoiceDiagnosticsTests(string root, Action<string, Action> test)
    {
        test("TASK-095 verified references, bound tracks, bound lines and three mixed effect candidates stay separate", () =>
        {
            var folder = Path.Combine(root, "mixed-voice");
            var set = new Inputs(folder);
            string[] refs = ["first、second|FX", "second|FX、first", "first、first|FX", "first、second、first", "first"];
            set.Add("scene.ks", Encoding.UTF8.GetBytes(string.Join("\n", refs.Select((id, i) =>
                $"[speaker name=案内][voice storage=\"{id}\"]台詞{i}[p]"))));
            set.Add("first.wav", Task030PatchTests.Wave(), "voice.xp3");
            set.Add("second.wav", Task030PatchTests.Wave(), "voice.xp3");
            var progress = new List<CoStepProgress>();
            var lookup = CoScriptVoiceStage.Audit(folder, set.Rows, null, 0, default, publish: false, progress: progress.Add);
            Require(lookup.Audio.Length == 0 && progress.Count > 0 && progress.All(p => p.Stage == "script-lookup"),
                "Lookup counted pending voice candidates as decoded tracks.");
            progress.Clear();
            var host = new CoPimgStage();
            var result = host.Audit(folder, [.. set.Rows], null, default, progress: progress.Add);
            Require(result.Summary is { MainDialogueCount: 5, NamedLineCount: 5, SpeakerCount: 1, VoiceReferences: 10,
                    VerifiedPlayable: 7, BoundTracks: 4, BoundLines: 2, DistinctBoundTracks: 2,
                    PlaybackVerification: "not-measured", MixedCandidateLines: 3, EffectCandidate: 3 } &&
                result.Lines.Select(l => l.VoiceName).SequenceEqual(refs) &&
                result.Lines.Take(3).All(l => l.VoicePaths.Count == 0 && l.VoiceStatus == "effect-candidate") &&
                result.Lines[3].VoicePaths.SequenceEqual(["first.wav", "second.wav", "first.wav"]) &&
                result.Lines[4].VoicePaths.SequenceEqual(["first.wav"]),
                "Mixed references, original order, or conservative binding lost.");
            var steps = progress.Where(p => p.Stage == "audio-verify").ToArray();
            Require(steps.Select(p => p.CompletedItems).SequenceEqual([0, 1, 2]) &&
                steps.All(p => p.TotalItems == 2 && p.LastProgressAtUtc != null && p.ReusedItems == 0),
                "Track progress did not reflect the two actual files.");
            progress.Clear();
            var repeated = host.Audit(folder, [.. set.Rows], null, default, progress: progress.Add);
            Require(repeated.Summary.Metrics is { AudioChecks: 2, CacheHits: 2, ScriptMilliseconds: >= 0,
                    AudioMilliseconds: >= 0, BindingMilliseconds: >= 0 } &&
                progress.Last() is { Stage: "audio-verify", TotalItems: 2, CompletedItems: 2, ReusedItems: 2 },
                "Verified track reuse missing from progress or timing summary.");
            DataJson.Save(Path.Combine(folder, "voice-progress.json"), new { steps, repeated.Summary });

            var final = new CoPimgStage();
            var targets = set.Rows.Select(row => row.Identity).DistinctBy(id => id.Archive)
                .Select(id => new CoHxTarget(Path.GetFileNameWithoutExtension(id.Archive),
                    Path.Combine(folder, id.Archive), id.ArchiveSha256, id.Archive)).ToArray();
            foreach (var row in set.Rows)
                final.RememberExtraction("card", targets.Single(t => t.RelativePath == row.Identity.Archive), row);
            progress.Clear();
            var stems = final.VoiceStems(folder, "card", "edition", default, progress.Add);
            Require(stems is { Length: 2 } && progress.Count > 0 && progress.All(p => p.Stage == "script-lookup"),
                "Direct voice extraction did not report script lookup.");
            progress.Clear();
            var batch = final.Batch(folder, "card", "edition", targets, default, progress.Add);
            Require(batch.Audit?.Summary.BoundTracks == 4 &&
                progress.Where(p => p.Stage == "audio-verify").Select(p => p.CompletedItems).SequenceEqual([0, 1, 2]),
                "Implicit finalization audit did not report its track checks.");
        });

        test("TASK-095 14 synthetic audio failures preserve structured diagnostics and never enter the proof cache", () =>
        {
            var folder = Path.Combine(root, "failed-audio");
            var set = new Inputs(folder);
            static byte[] BrokenWave(int index, byte value)
            {
                byte[] wave = Task030PatchTests.Wave();
                wave[index] = value;
                return wave;
            }
            static byte[] BrokenFlac(ulong frames, ulong rate = 8000)
            {
                byte[] flac = FlacSilence();
                BinaryPrimitives.WriteUInt64BigEndian(flac.AsSpan(18), rate << 44 | 15UL << 36 | frames);
                return flac;
            }
            byte[] opus = Task034IntakeTests.Opus();
            opus[^1] ^= 1;
            (string Name, byte[] Bytes)[] cases =
            [
                ("foreign.ogg", "not audio"u8.ToArray()), ("riff.wav", "RIFF"u8.ToArray()),
                ("page.ogg", "OggS"u8.ToArray()), ("short.flac", "fLaC"u8.ToArray()),
                ("truncated.wav", Task030PatchTests.Wave()[..^2]), ("align.wav", BrokenWave(32, 7)),
                ("encoding.wav", BrokenWave(20, 7)), ("rate.wav", BrokenWave(28, 1)),
                ("vorbis.ogg", ValkyriaEvidenceTests.CopyVorbisTone()[..^4]), ("crc.opus", opus),
                ("zero.flac", BrokenFlac(256, 0)), ("empty.flac", BrokenFlac(0)),
                ("huge.flac", BrokenFlac(134217729)), ("mismatch.flac", BrokenFlac(257))
            ];
            foreach (var (name, bytes) in cases) set.Add(name, bytes, "voice.xp3");
            set.Add("anonymous.bin", Task030PatchTests.Wave(), "voice.xp3");
            set.Add("scene.ks", Encoding.UTF8.GetBytes(string.Join("\n", cases.Select((item, i) =>
                $"[speaker name=案内][voice storage=\"{Path.GetFileNameWithoutExtension(item.Name)}\"]台詞{i}[p]"))));
            var host = new CoPimgStage();
            var progress = new List<CoStepProgress>();
            var audit = host.Audit(folder, [.. set.Rows], null, default, progress: progress.Add);
            var failed = audit.Audio.Where(a => a.Status == "audio-decode-failed").ToArray();
            Require(failed.Length == 14 && audit.Summary is { FailedAudioFiles: 14, VerifiedAudioFiles: 1,
                    AudioDecodeFailed: 14, VerifiedPlayable: 0, BoundTracks: 0, BoundLines: 0 } &&
                audit.Summary.AudioFailureReasons.Values.Sum() == 14 &&
                failed.All(f => f.Codec.Length > 0 && f.DecodeStage != "verified" && !string.IsNullOrEmpty(f.FailureReason)) &&
                failed.Single(f => f.RelativePath == "huge.flac") is { DecodeStage: "flac-info", DeclaredFrames: 134217729,
                    FailureReason: "pcm-limit", DecodedFrames: null } &&
                failed.Single(f => f.RelativePath == "mismatch.flac").DeclaredFrames == 257 &&
                audit.Audio.Single(f => f.RelativePath == "anonymous.bin") is { DeclaredFrames: 800, DecodedFrames: 800 },
                "Strict failures were accepted or lost diagnostic codes and frame counts.");
            var steps = progress.Where(p => p.Stage == "audio-verify").ToArray();
            Require(steps.All(p => p.TotalItems == 15) &&
                steps.Select(p => p.CompletedItems).SequenceEqual(Enumerable.Range(0, 16)),
                "Failed checks or extensionless audio skewed track progress.");
            var again = host.Audit(folder, [.. set.Rows], null, default);
            Require(again.Summary is { FailedAudioFiles: 14, Metrics: { CacheHits: 1, AudioChecks: 15 } },
                "Failed audio cached as a successful proof.");
            using var saved = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(folder, again.Summary.Summary)));
            Require(saved.RootElement.GetProperty("audioFailureReasons").EnumerateObject().Sum(p => p.Value.GetInt32()) == 14,
                "Failure counts missing from persisted summary.");
            int found = 0;
            foreach (var json in File.ReadLines(Path.Combine(folder, again.Summary.Manifest)))
            {
                using var row = JsonDocument.Parse(json);
                if (row.RootElement.GetProperty("kind").GetString() != "audio") continue;
                var data = row.RootElement.GetProperty("data");
                if (data.GetProperty("status").GetString() != "audio-decode-failed") continue;
                Require(data.GetProperty("decodeStage").GetString() != "verified" && data.GetProperty("codec").GetString() != null &&
                    data.TryGetProperty("declaredFrames", out _) && data.TryGetProperty("decodedFrames", out _) &&
                    !string.IsNullOrEmpty(data.GetProperty("failureReason").GetString()), "Failure manifest is incomplete.");
                found++;
            }
            Require(found == 14, "Some failed tracks disappeared from the manifest.");
        });
    }
}
