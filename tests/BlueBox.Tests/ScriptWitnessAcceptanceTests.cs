using System.IO;
using System.Text;
using System.Text.Json;
using BlueBox.Core;
using static Task029CliTests;

internal static class ScriptWitnessAcceptanceTests
{
    internal static void Run(string work, Action<string, Action> test)
    {
        test("Source witness reads choices and evidence independently of dialogue manifest and accepts repairs", () =>
        {
            string staged = Directory.CreateDirectory(Path.Combine(work, "witness-input")).FullName;
            string project = Path.Combine(work, "witness-project");
            string patch = Directory.CreateDirectory(Path.Combine(work, "witness-patch")).FullName;
            File.WriteAllText(Path.Combine(staged, "story.txt"), "line\t\tHello\\nworld\nmenu\t<First><Next>\nplay\tcue\n", new UTF8Encoding(false));
            var witnesses = new[] { new ScriptWitness("story.txt", [
                new("message", @"^line\t(?<speaker>[^\t]*)\t(?<text>.+)$", EscapedNewlines: true),
                new("choice", @"^menu\t", @"<(?<text>[^>]+)>"), new("voice-call", @"^play\t")]) };
            DataJson.Save(Path.Combine(staged, ExternalIngest.ManifestName), new
            {
                schemaVersion = 1, scriptWitnesses = witnesses,
                dialogue = new[] { new { sourceScript = "story.txt", sourceLine = 1, original = @"Hello\nworld", kind = "dialogue" } }
            });
            var ingest = Invoke("ingest", staged, "--output", project, "--quiet");
            Expect(ingest, 2, "ingest");
            var initial = ingest.Data.GetProperty("scriptAcceptance");
            Require(initial.GetProperty("state").GetString() == "needs-review" &&
                initial.GetProperty("messages").GetInt32() == 1 && initial.GetProperty("choices").GetInt32() == 2 &&
                initial.GetProperty("missingEntries").GetInt32() == 2 && initial.GetProperty("kindMismatches").GetInt32() == 1 &&
                initial.GetProperty("textMismatches").GetInt32() == 1 && initial.GetProperty("standaloneVoiceCalls").GetInt32() == 1,
                "Source counts were inferred from the submitted lines or their classifications.");

            DataJson.Save(Path.Combine(patch, "patch-manifest.json"), new
            {
                schemaVersion = 1, addDialogue = new[] { "First", "Next" }.Select(text =>
                    new { sourceScript = "story.txt", sourceLine = 2, original = text, kind = "choice" })
            });
            var repaired = Invoke("patch", project, "--patch", patch, "--quiet");
            Require(repaired.Data.GetProperty("scriptAcceptance").GetProperty("missingEntries").GetInt32() == 0,
                "Patch did not recheck source choices.");
            var diagnosis = Invoke("diagnose", project, "--quiet");
            Require(diagnosis.Data.GetProperty("scriptAcceptance").GetProperty("missingEntries").GetInt32() == 0,
                "Diagnose did not use the project witness.");

            DataJson.Save(Path.Combine(staged, ExternalIngest.ManifestName), new
            {
                schemaVersion = 1, scriptWitnesses = witnesses, dialogue = new object[]
                {
                    new { sourceScript = "story.txt", sourceLine = 1, original = "Hello\nworld", rawOriginal = @"Hello\nworld", kind = "narration" },
                    new { sourceScript = "story.txt", sourceLine = 2, original = "First", kind = "choice" },
                    new { sourceScript = "story.txt", sourceLine = 2, original = "Next", kind = "choice" }
                }
            });
            var complete = Invoke("ingest", staged, "--output", project + "-complete", "--quiet");
            var accepted = complete.Data.GetProperty("scriptAcceptance");
            Require(accepted.GetProperty("state").GetString() == "matched-declared-rules" &&
                accepted.GetProperty("standaloneVoiceCalls").GetInt32() == 1 &&
                accepted.GetProperty("verifiedVoiceBindings").GetInt32() == 0, "Valid source evidence did not match.");
            File.AppendAllText(Path.Combine(project + "-complete", "资源", "story.txt"), "changed");
            var stale = Invoke("diagnose", project + "-complete", "--quiet");
            Require(stale.Data.GetProperty("scriptAcceptance").GetProperty("unreadableRulesOrScripts").GetInt32() == 1,
                "Diagnose accepted a stale source digest.");
        });
        test("Source witness distinguishes explicit verified and missing voice references and validates option order", () =>
        {
            string staged = Directory.CreateDirectory(Path.Combine(work, "witness-voice")).FullName;
            Directory.CreateDirectory(Path.Combine(staged, "sounds"));
            File.WriteAllBytes(Path.Combine(staged, "sounds", "ok.ogg"), Task023Fsb5Tests.VorbisTone());
            File.WriteAllText(Path.Combine(staged, "story.txt"), "A|ok.ogg|Yes\nA|absent.ogg|No\nmenu <L><R>\n", new UTF8Encoding(false));
            DataJson.Save(Path.Combine(staged, ExternalIngest.ManifestName), new
            {
                schemaVersion = 1,
                scriptWitnesses = new[] { new ScriptWitness("story.txt", [
                    new("message", @"^(?<speaker>[^|]+)\|(?<voice>[^|]+)\|(?<text>.+)$", VoiceRoot: "sounds"),
                    new("choice", "^menu", @"<(?<text>[^>]+)>")]) },
                dialogue = new object[] {
                    new { sourceScript = "story.txt", sourceLine = 1, original = "Yes", speaker = "A", voiceRelativePath = "sounds/ok.ogg" },
                    new { sourceScript = "story.txt", sourceLine = 2, original = "No", speaker = "B" },
                    new { sourceScript = "story.txt", sourceLine = 3, original = "R", kind = "choice" },
                    new { sourceScript = "story.txt", sourceLine = 3, original = "L", kind = "choice" }
                }
            });
            var result = Invoke("ingest", staged, "--output", Path.Combine(work, "voice-project"), "--quiet");
            var report = result.Data.GetProperty("scriptAcceptance");
            Require(report.GetProperty("explicitVoiceReferences").GetInt32() == 2 &&
                report.GetProperty("verifiedVoiceBindings").GetInt32() == 1 && report.GetProperty("voiceMismatches").GetInt32() == 1 &&
                report.GetProperty("speakerMismatches").GetInt32() == 1 && report.GetProperty("textMismatches").GetInt32() == 2,
                "Explicit bindings, speakers or source order were inferred from project row counts.");
        });
        test("Source witness reports unrecorded legacy coverage and locates unknown input fields", () =>
        {
            string staged = Directory.CreateDirectory(Path.Combine(work, "witness-schema")).FullName;
            string project = Path.Combine(work, "witness-legacy");
            File.WriteAllText(Path.Combine(staged, "s.txt"), "hello\n", new UTF8Encoding(false));
            DataJson.Save(Path.Combine(staged, ExternalIngest.ManifestName), new { schemaVersion = 1, dialogue = "lines.jsonl" });
            string index = Path.Combine(staged, "lines.jsonl");
            File.WriteAllText(index, "\n{\"sourceScript\":\"s.txt\",\"sourceLine\":1,\"original\":\"hello\",\"originalLanguage\":\"x\"}");
            var rejected = Invoke("ingest", staged, "--output", project, "--quiet");
            string error = rejected.Json.GetProperty("error").GetProperty("message").GetString()!;
            Require(error.Contains("lines.jsonl:2") && error.Contains("originalLanguage"), "JSONL error lacks its source row or field.");
            File.WriteAllText(index, "{\"sourceScript\":\"s.txt\",\"sourceLine\":1,\"original\":\"hello\"}");
            var accepted = Invoke("ingest", staged, "--output", project, "--quiet").Data.GetProperty("scriptAcceptance");
            Require(accepted.GetProperty("state").GetString() == "unrecorded" &&
                accepted.GetProperty("messages").ValueKind == JsonValueKind.Null, "Legacy data claimed source coverage.");
        });
    }
}
