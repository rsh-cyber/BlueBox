using System.IO;
using System.Text;
using System.Text.Json;
using BlueBox.Core;
using static Task029CliTests;

internal static class Task030PatchTests
{
    private const string Dialogue = "文本/台词与原语音.jsonl";
    private const string Categories = "分类索引.json";
    private const string Rules = "organize-rules.json";
    private static readonly string[] NativeFiles = ["bluebox.project.json", "assets.jsonl", Dialogue, Categories, Rules];
    private static readonly byte[] Png = PgdPng.Encode(new() { Width = 1, Height = 1, Bgra = [21, 52, 83, 255] });

    internal static void Run(string root, Action<string, Action> test)
    {
        string work = Path.Combine(root, "task030-patch", Guid.NewGuid().ToString("N"));

        test("TASK-088 pure asset patch and rollback preserve exact compact dialogue bytes and timestamp", () =>
        {
            string area = Path.Combine(work, "reuse");
            var project = Native(Path.Combine(area, "project"));
            string path = Path.Combine(project.Root, Dialogue);
            // Compact legacy spelling would change even if a full round trip preserved all values.
            File.WriteAllText(path, """{"id":"line-1","original":"元の台詞","speaker":"甲","translation":"译文"}""" + "\n");
            File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddDays(-2));
            var stamp = File.GetLastWriteTimeUtc(path);
            var hash = project.Document.DialogueHash = SafeFiles.HashFile(path);
            DataJson.Save(project.ProjectFile, project.Document);
            string patch = SimplePatch(Path.Combine(area, "patch"), "extra.png");
            var index = ProjectRepository.OpenPatchAssets(project.Root, default);
            Require(index.Lines.Count == 0 && index.Document.DialogueCount == 1 && index.Assets.Count == 3,
                "Asset preview materialized dialogue rows.");
            Require(PatchPreflight.Inspect(project.Root, patch) is { CanProceed: true, AddedAssets: 1 }, "Preview failed.");
            var result = CoExtractionPatchService.Patch(project.Root, patch, area);
            CheckUnchanged();
            CoExtractionPatchService.Rollback(project.Root, result.SnapshotId, area);
            CheckUnchanged();

            void CheckUnchanged()
            {
                var reopened = ProjectRepository.Open(project.Root);
                Require(File.GetLastWriteTimeUtc(path) == stamp && SafeFiles.HashFile(path) == hash &&
                    reopened.Document.DialogueHash == hash && reopened.Document.DialogueCount == 1 &&
                    reopened.Document.VoiceLinks == 0 && reopened.Lines.Single() is { Speaker: "甲", Translation: "译文" },
                    "Changed canonical dialogue during asset-only publication or restore.");
            }
        });

        test("TASK-088 asset preview keeps malformed-index failures and patches still rewrite actual edits", () =>
        {
            string area = Path.Combine(work, "changed-index");
            var project = Native(Path.Combine(area, "project"));
            string path = Path.Combine(project.Root, Dialogue);
            string patch = SimplePatch(Path.Combine(area, "patch"), "extra.png");
            byte[] bytes = File.ReadAllBytes(path);
            var hash = project.Document.DialogueHash = SafeFiles.HashFile(path);
            DataJson.Save(project.ProjectFile, project.Document);
            File.WriteAllText(path, "{bad");
            try
            {
                _ = PatchPreflight.Inspect(project.Root, patch);
                throw new InvalidOperationException("Accepted a corrupt index.");
            }
            catch (JsonException) { }
            File.WriteAllBytes(path, bytes);
            SavePatch(patch, new { schemaVersion = 1, dialoguePatches = new[] { new { id = "line-1", translation = "重校" } } });
            Require(PatchPreflight.Inspect(project.Root, patch) is { CanProceed: true, UpdatedDialogue: 1 }, "Missing preview.");
            var changed = CoExtractionPatchService.Patch(project.Root, patch, area);
            var reopened = ProjectRepository.Open(project.Root);
            Require(changed.UpdatedDialogue == 1 && reopened.Lines.Single().Translation == "重校" &&
                reopened.Document.DialogueHash != hash && SafeFiles.HashFile(path) == reopened.Document.DialogueHash,
                "Dialogue edit was not persisted.");
            CoExtractionPatchService.Rollback(project.Root, changed.SnapshotId, area);
            Require(SafeFiles.HashFile(path) == hash, "Original dialogue not restored.");
        });

        test("TASK-088 preview rejects typed corruption despite a matching digest and reads dependent metadata", () =>
        {
            string area = Path.Combine(work, "typed-index");
            var project = Native(Path.Combine(area, "project"));
            string path = Path.Combine(project.Root, Dialogue);
            string patch = SimplePatch(Path.Combine(area, "patch"), "extra.png");
            File.WriteAllText(path, """{"id":"line-1","voicePaths":42}""");
            RejectBadInput();
            File.WriteAllText(path, """{"id":"line-1","voicePaths":[]}""");
            Write(Path.Combine(project.Root, "诊断", BrunsVoiceCandidates.ReportName), "{"u8.ToArray());
            RejectBadInput();

            void RejectBadInput()
            {
                project.Document.DialogueHash = SafeFiles.HashFile(path);
                DataJson.Save(project.ProjectFile, project.Document);
                try { _ = PatchPreflight.Inspect(project.Root, patch); }
                catch (JsonException) { return; }
                throw new InvalidOperationException("Preview silently accepted a corrupt project.");
            }
        });

        test("TASK-088 asset patch persists voice removals from output revalidation", () =>
        {
            string area = Path.Combine(work, "stale-audio");
            var project = Native(Path.Combine(area, "project"));
            string path = Path.Combine(project.Root, Dialogue);
            project.Lines[0].VoicePaths.Add(Path.Combine(project.Root, "gone.wav"));
            project.Document.VoiceLinks = 1;
            CoExtractionProject.Save(project, default);
            var oldHash = SafeFiles.HashFile(path);
            string patch = SimplePatch(Path.Combine(area, "patch"), "extra.png");
            var applied = CoExtractionPatchService.Patch(project.Root, patch, area);
            var stored = DataJson.ReadLines<DialogueLine>(path).Single();
            Require(stored.VoicePaths.Count == 0 && applied.Project.Document.VoiceLinks == 0 &&
                SafeFiles.HashFile(path) != oldHash && applied.Project.Document.DialogueHash == SafeFiles.HashFile(path),
                "Stale voice path survived an output correction.");
            CoExtractionPatchService.Rollback(project.Root, applied.SnapshotId, area);
            Require(SafeFiles.HashFile(path) == oldHash, "Restore changed the original snapshot.");
        });

        test("TASK-030 patch refreshes native browse and voice, then restores all five files byte for byte", () =>
        {
            var project = Native(Path.Combine(work, "roundtrip", "project"));
            Write(Path.Combine(project.Root, Rules), Encoding.UTF8.GetBytes("{\n  \"schemaVersion\": 1\n}\n\n"));
            var baseline = Capture(project.Root);
            var originals = project.Assets.ToDictionary(asset => asset.RawPath, asset => SafeFiles.HashFile(asset.RawPath));
            string patch = Path.Combine(work, "roundtrip", "patch");
            Write(Path.Combine(patch, "补图.png"), Png);
            Write(Path.Combine(patch, "views.json"), Encoding.UTF8.GetBytes("{\"schemaVersion\":1,\"textViews\":{\"bySpeaker\":false}}"));
            SavePatch(patch, new
            {
                schemaVersion = 1,
                provenance = new { agent = "fixture", tool = "review", note = "manual verification" },
                addAssets = new[] { new { path = "补图.png", category = "补图资料", group = "活动", evidence = "原图核对" } },
                assetOverrides = new[] { new { assetId = "image", browseCategory = "校对图片", browseGroup = "原图", categoryEvidence = "原作画集" } },
                dialoguePatches = new[] { new { id = "line-1", speaker = "甲", translation = "重校文本", voiceAssetId = "voice", evidence = "台词表第 1 行" } },
                addDialogue = new[] { new { id = "extra-line", sourceScript = "scenario/start.ks", sourceLine = 2, speaker = "乙", original = "追加台詞", evidence = "台词表第 2 行" } },
                rulesFile = "views.json"
            });

            var applied = Invoke("patch", project.Root, "--patch", patch, "--quiet");
            Expect(applied, 0, "patch");
            string snapshot = Snapshot(project.Root, applied);
            Require(File.Exists(Path.Combine(snapshot, "snapshot.json")), "Patch has no rollback snapshot.");
            var stored = ProjectRepository.Open(project.Root);
            var browsing = ProjectRepository.OpenForBrowse(project.Root);
            var output = ProjectRepository.OpenForOutput(project.Root);
            ResourceGroups.Apply(browsing);
            var corrected = browsing.Assets.Single(asset => asset.Id == "image");
            Require(corrected.Category == "其他图像" && corrected.BrowseCategory == "校对图片" && corrected.BrowseGroup == "原图" &&
                corrected.CategoryEvidence.Contains("原作画集", StringComparison.Ordinal), "Classification correction was lost when reopening the project.");
            Require(stored.Document.AssetCount == stored.Assets.Count && stored.Document.DialogueCount == 2 &&
                stored.Document.DialogueHash == SafeFiles.HashFile(Path.Combine(project.Root, Dialogue)) &&
                stored.Document.VoiceLinks == 1, "Patched counts or dialogue fingerprint differ from the indexes.");
            var added = output.Assets.Single(asset => asset.Name.EndsWith("补图.png", StringComparison.Ordinal));
            Require(Path.GetRelativePath(project.Root, added.RawPath).Replace('\\', '/').StartsWith("资源/ai_patch/", StringComparison.Ordinal) &&
                File.ReadAllBytes(added.RawPath).SequenceEqual(Png), "Added bytes are missing from the dedicated patch subtree.");
            var line = output.Lines.Single(line => line.Id == "line-1");
            Require(line.Speaker == "甲" && line.SpeakerBindingStatus == "named" && line.Translation == "重校文本" &&
                line.SpeakerEvidence?.Contains("台词表第 1 行", StringComparison.Ordinal) == true && line.VoicePaths.Count == 1,
                "Dialogue correction or proved voice was lost on native reopen.");
            using (var audio = ProjectRepository.OpenAudioForPreview(browsing, browsing.Lines.Single(item => item.Id == line.Id), line.VoicePaths[0]))
                Require(audio.ReadByte() == 'R', "Reopened voice is not playable WAV data.");
            Require(output.Lines.Any(item => item.Id == "extra-line" && item.Original == "追加台詞" &&
                item.ExternalSource?.Provenance?.Agent == "fixture"), "Attested dialogue or its provenance was not appended.");
            string patchedCopy = OrganizedCopy(project.Root, added.Id);
            string recategorizedCopy = OrganizedCopy(project.Root, "image");

            var reverted = Invoke("rollback", project.Root, "--quiet");
            Expect(reverted, 0, "rollback");
            CheckFiles(project.Root, baseline);
            Require(originals.All(pair => SafeFiles.HashFile(pair.Key) == pair.Value), "Patch or rollback modified a native source file.");
            Require(!File.Exists(added.RawPath) && !File.Exists(patchedCopy) && !File.Exists(recategorizedCopy) &&
                File.Exists(OrganizedCopy(project.Root, "image")), "Rollback left stale generated files or lost the original organized copy.");
        });

        test("TASK-030 rollback restores the absence of native dialogue, categories, and rules", () =>
        {
            var project = Native(Path.Combine(work, "absent", "project"), organize: false, dialogue: false);
            File.Delete(Path.Combine(project.Root, "assets.jsonl"));
            var baseline = Capture(project.Root);
            string patch = SimplePatch(Path.Combine(work, "absent", "patch"), "new.png");
            Expect(Invoke("patch", project.Root, "--patch", patch, "--quiet"), 0, "patch");
            Require(File.Exists(Path.Combine(project.Root, Categories)), "Patch did not refresh the category index.");
            Expect(Invoke("rollback", project.Root, "--quiet"), 0, "rollback");
            CheckFiles(project.Root, baseline);
            Require(ProjectRepository.OpenForOutput(project.Root).Assets.Count == 0,
                "The pre-organization native project does not reopen after rollback.");
        });

        test("TASK-030 snapshot removal includes both a patched original and its verified preview", () =>
        {
            var project = Native(Path.Combine(work, "preview", "project"));
            var baseline = Capture(project.Root);
            string directory = SimplePatch(Path.Combine(work, "preview", "patch"), "signature-data.bin");
            var applied = Invoke("patch", project.Root, "--patch", Path.Combine(directory, "patch-manifest.json"), "--quiet");
            Expect(applied, 0, "patch");
            var asset = ProjectRepository.Open(project.Root).Assets.Single(item => item.Name == "signature-data.bin");
            Require(Path.GetRelativePath(project.Root, asset.PreviewPath).Replace('\\', '/').StartsWith("PNG/ai_patch/", StringComparison.Ordinal) &&
                File.ReadAllBytes(asset.RawPath).SequenceEqual(Png) && File.ReadAllBytes(asset.PreviewPath).SequenceEqual(Png),
                "The PNG identified by its file signature did not keep a separately verified preview.");
            using (var json = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(Snapshot(project.Root, applied), "snapshot.json"))))
                Require(json.RootElement.GetProperty("addedFiles").GetArrayLength() == 2, "The snapshot did not fingerprint both additions.");
            Expect(Invoke("rollback", project.Root, "--quiet"), 0, "rollback");
            CheckFiles(project.Root, baseline);
            Require(!File.Exists(asset.RawPath) && !File.Exists(asset.PreviewPath), "The rollback did not retire both unchanged additions.");
        });

        test("TASK-030 rollback keeps edited patch files and generated copies", () =>
        {
            var project = Native(Path.Combine(work, "edits", "project"));
            var baseline = Capture(project.Root);
            string patch = Path.Combine(work, "edits", "patch");
            Write(Path.Combine(patch, "changed.png"), Png);
            Write(Path.Combine(patch, "unchanged.png"), Png);
            SavePatch(patch, new { schemaVersion = 1, addAssets = new[] { new { path = "changed.png" }, new { path = "unchanged.png" } } });
            Expect(Invoke("patch", project.Root, "--patch", patch, "--quiet"), 0, "patch");
            var assets = ProjectRepository.Open(project.Root).Assets;
            var changed = assets.Single(asset => asset.Name.EndsWith("changed.png", StringComparison.Ordinal) && !asset.Name.EndsWith("unchanged.png", StringComparison.Ordinal));
            var unchanged = assets.Single(asset => asset.Name.EndsWith("unchanged.png", StringComparison.Ordinal));
            string editedCopy = OrganizedCopy(project.Root, changed.Id);
            string untouchedCopy = OrganizedCopy(project.Root, unchanged.Id);
            byte[] edit = "user edit"u8.ToArray();
            Write(changed.RawPath, edit);
            Write(editedCopy, edit);
            byte[] editedRules = "{\"schemaVersion\":1}\n\n"u8.ToArray();
            Write(Path.Combine(project.Root, Rules), editedRules);

            var reverted = Invoke("rollback", project.Root, "--quiet");
            Expect(reverted, 2, "rollback");
            CheckFiles(project.Root, baseline);
            Require(File.ReadAllBytes(changed.RawPath).SequenceEqual(edit) && File.ReadAllBytes(editedCopy).SequenceEqual(edit),
                "A user edit to an original or generated copy was lost.");
            Require(!File.Exists(unchanged.RawPath) && !File.Exists(untouchedCopy), "An unchanged patch-only file survived rollback.");
            string archive = reverted.Data.GetProperty("preservedMetadata").GetString()!;
            Require(File.ReadAllBytes(Path.Combine(archive, Rules)).SequenceEqual(editedRules),
                "A user edit to a canonical index was lost when restoring its original state.");
        });

        test("TASK-030 explicit rollback restores the selected snapshot and rolls back its newer suffix", () =>
        {
            var project = Native(Path.Combine(work, "suffix", "project"));
            var baseline = Capture(project.Root);
            string first = SimplePatch(Path.Combine(work, "suffix", "first"), "first.png");
            string second = SimplePatch(Path.Combine(work, "suffix", "second"), "second.png");
            var one = Invoke("patch", project.Root, "--patch", first, "--quiet");
            Expect(one, 0, "patch");
            Expect(Invoke("patch", project.Root, "--patch", second, "--quiet"), 0, "patch");
            var added = ProjectRepository.Open(project.Root).Assets.Where(asset => asset.Name is "first.png" or "second.png").ToArray();
            Require(added.Length == 2, "Both patches must produce active additions.");
            string edited = added.Single(asset => asset.Name == "second.png").RawPath;
            byte[] edit = "newer user edit"u8.ToArray();
            Write(edited, edit);

            Expect(Invoke("rollback", project.Root, "--snapshot", one.Data.GetProperty("snapshotId").GetString()!, "--quiet"), 2, "rollback");
            CheckFiles(project.Root, baseline);
            Require(!File.Exists(added.Single(asset => asset.Name == "first.png").RawPath) && File.ReadAllBytes(edited).SequenceEqual(edit),
                "Explicit rollback did not process newer patch files safely.");
            Expect(Invoke("rollback", project.Root, "--quiet"), 1, "rollback");
            CheckFiles(project.Root, baseline);
        });

        test("TASK-030 rollback validates backup bytes before changing the project", () =>
        {
            var project = Native(Path.Combine(work, "tampered-backup", "project"));
            string patch = SimplePatch(Path.Combine(work, "tampered-backup", "patch"), "added.png");
            var applied = Invoke("patch", project.Root, "--patch", patch, "--quiet");
            Expect(applied, 0, "patch");
            var current = Capture(project.Root);
            string added = ProjectRepository.Open(project.Root).Assets.Single(asset => asset.Name == "added.png").RawPath;
            string backup = Directory.GetFiles(Snapshot(project.Root, applied), "assets.jsonl", SearchOption.AllDirectories).Single();
            Write(backup, "tampered backup"u8.ToArray());

            var reverted = Invoke("rollback", project.Root, "--quiet");
            Require(reverted.ExitCode is 1 or 3, "A corrupted index backup was accepted.");
            CheckFiles(project.Root, current);
            Require(File.ReadAllBytes(added).SequenceEqual(Png), "The rollback changed resources before rejecting its backup.");
        });

        test("TASK-030 rejects unsafe project and snapshot paths without touching their witnesses", () =>
        {
            string folder = Path.Combine(work, "escape");
            var project = Native(Path.Combine(folder, "project"));
            string outside = Path.Combine(folder, "outside.png");
            Write(outside, Png);
            string invalid = Path.Combine(folder, "invalid");
            SavePatch(invalid, new { schemaVersion = 1, addAssets = new[] { new { path = "../outside.png" } } });
            var escaping = Invoke("patch", project.Root, "--patch", invalid, "--quiet");
            Require(escaping.ExitCode is 1 or 2, "An escaping asset path was accepted.");
            Require(ProjectRepository.Open(project.Root).Assets.All(asset => asset.Name != "outside.png"), "An escaping asset was indexed.");

            string patch = SimplePatch(Path.Combine(folder, "patch"), "added.png");
            var applied = Invoke("patch", project.Root, "--patch", patch, "--quiet");
            Expect(applied, 0, "patch");
            var current = Capture(project.Root);
            string snapshot = Path.Combine(Snapshot(project.Root, applied), "snapshot.json");
            byte[] original = File.ReadAllBytes(snapshot);
            string manifest = Encoding.UTF8.GetString(original);
            using var json = JsonDocument.Parse(manifest);
            var added = json.RootElement.GetProperty("addedFiles")[0];
            string recordedPath = added.GetProperty("path").GetRawText();
            string tampered = manifest.Replace(recordedPath, "\"../outside.png\"", StringComparison.Ordinal);
            Require(tampered != manifest, "The test did not forge the snapshot path.");
            Write(snapshot, Encoding.UTF8.GetBytes(tampered));
            Require(Invoke("rollback", project.Root, "--quiet").ExitCode is 1 or 3, "A forged snapshot was accepted.");
            CheckFiles(project.Root, current);
            Require(File.ReadAllBytes(outside).SequenceEqual(Png), "A path declared by a forged snapshot was touched.");
            Write(snapshot, original);
            Expect(Invoke("rollback", project.Root, "--quiet"), 0, "rollback");
        });

        test("TASK-030 same-project patches serialize across processes", () =>
        {
            var project = Native(Path.Combine(work, "parallel", "project"));
            var baseline = Capture(project.Root);
            string first = SimplePatch(Path.Combine(work, "parallel", "first"), "parallel-first.png");
            string second = SimplePatch(Path.Combine(work, "parallel", "second"), "parallel-second.png");
            var one = Task.Run(() => Invoke("patch", project.Root, "--patch", first, "--quiet"));
            var two = Task.Run(() => Invoke("patch", project.Root, "--patch", second, "--quiet"));
            Task.WaitAll(one, two);
            Expect(one.Result, 0, "patch");
            Expect(two.Result, 0, "patch");
            var applied = ProjectRepository.Open(project.Root);
            Require(applied.Assets.Count(asset => asset.Name.StartsWith("parallel-", StringComparison.Ordinal)) == 2,
                "Concurrent patches lost or duplicated an asset.");
            Expect(Invoke("rollback", project.Root, "--quiet"), 0, "rollback");
            Require(ProjectRepository.Open(project.Root).Assets.Count == project.Assets.Count + 1, "Latest rollback discarded another patch.");
            Expect(Invoke("rollback", project.Root, "--quiet"), 0, "rollback");
            CheckFiles(project.Root, baseline);
        });

        test("TASK-030 rejects aliased entries and reports unmatched asset IDs", () =>
        {
            var project = Native(Path.Combine(work, "duplicates", "project"));
            var baseline = Capture(project.Root);
            string directory = Path.Combine(work, "duplicates", "patch");
            Write(Path.Combine(directory, "same.png"), Png);
            SavePatch(directory, new { schemaVersion = 1, addAssets = new[] { new { path = "same.png" }, new { path = "SAME.PNG" } } });
            Expect(Invoke("patch", project.Root, "--patch", directory, "--quiet"), 1, "patch");
            CheckFiles(project.Root, baseline);
            SavePatch(directory, new
            {
                schemaVersion = 1,
                assetOverrides = new[] { new { assetId = "unmatched", browseCategory = "不可用" }, new { assetId = "image", browseCategory = "可用" } }
            });
            var applied = Invoke("patch", project.Root, "--patch", directory, "--quiet");
            Expect(applied, 2, "patch");
            Require(applied.Data.GetProperty("updatedAssets").GetInt32() == 1 && applied.Json.GetProperty("warnings").EnumerateArray()
                .Any(warning => warning.GetString()?.Contains("unmatched", StringComparison.Ordinal) == true), "The unmatched override was silently ignored.");
            Expect(Invoke("rollback", project.Root, "--quiet"), 0, "rollback");
            CheckFiles(project.Root, baseline);
        });

        test("TASK-030 dialogue evidence alone preserves the native speaker state", () =>
        {
            var project = Native(Path.Combine(work, "evidence", "project"));
            var line = project.Lines[0];
            line.SpeakerBindingStatus = "unresolved";
            line.DeclaredSpeaker = "未核验";
            line.SpeakerEvidence = "原始脚本证据";
            ScenarioText.Save(project, project.Lines);
            DataJson.Save(project.ProjectFile, project.Document);
            string patch = Path.Combine(work, "evidence", "patch");
            SavePatch(patch, new { schemaVersion = 1, dialoguePatches = new[] { new { id = "line-1", evidence = "补充备注" } } });
            Expect(Invoke("patch", project.Root, "--patch", patch, "--quiet"), 0, "patch");
            var patched = ProjectRepository.OpenForOutput(project.Root).Lines.Single();
            using var json = JsonDocument.Parse(File.ReadAllText(Path.Combine(project.Root, Dialogue)));
            Require(patched.SpeakerBindingStatus == "unresolved" && patched.SpeakerEvidence == "原始脚本证据" && patched.ExternalSpeaker == null &&
                json.RootElement.GetProperty("externalEditEvidence").GetString() == "补充备注", "Evidence alone overwrote the native speaker state.");
        });

        test("TASK-030 a write failure leaves recoverable project bytes", () =>
        {
            var project = Native(Path.Combine(work, "interrupted", "project"));
            var baseline = Capture(project.Root);
            string patch = SimplePatch(Path.Combine(work, "interrupted", "patch"), "recovery.png");
            string marker = Path.Combine(project.Root, ProjectOrganizer.Folder, ".bluebox-organizer");
            using (File.Open(marker, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
                Require(Invoke("patch", project.Root, "--patch", patch, "--quiet").ExitCode is 1 or 3,
                    "The simulated organizer lock did not interrupt patch.");
            Expect(Invoke("patch", project.Root, "--patch", patch, "--quiet"), 0, "patch");
            Require(ProjectRepository.Open(project.Root).Assets.Count(asset => asset.Name == "recovery.png") == 1,
                "Retry retained an uncommitted or duplicated patch asset.");
            Expect(Invoke("rollback", project.Root, "--quiet"), 0, "rollback");
            CheckFiles(project.Root, baseline);
        });

        test("TASK-030 continues an interrupted rollback after native history already reverted", () =>
        {
            var project = Native(Path.Combine(work, "interrupted-rollback", "project"));
            var baseline = Capture(project.Root);
            string patch = SimplePatch(Path.Combine(work, "interrupted-rollback", "patch"), "recovery.png");
            var applied = Invoke("patch", project.Root, "--patch", patch, "--quiet");
            Expect(applied, 0, "patch");
            string snapshot = applied.Data.GetProperty("snapshotId").GetString()!;
            string marker = Path.Combine(project.Root, ProjectOrganizer.Folder, ".bluebox-organizer");
            using (File.Open(marker, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
                Expect(Invoke("rollback", project.Root, "--snapshot", snapshot, "--quiet"), 3, "rollback");
            CheckFiles(project.Root, baseline);
            byte[] lateEdit = "{\"schemaVersion\":1,\"textViews\":{\"bySpeaker\":false}}"u8.ToArray();
            Write(Path.Combine(project.Root, Rules), lateEdit);
            var recovered = Invoke("rollback", project.Root, "--snapshot", snapshot, "--quiet");
            Expect(recovered, 2, "rollback");
            Require(recovered.Data.GetProperty("snapshotId").GetString() == snapshot &&
                ProjectRepository.Open(project.Root).Assets.Count == project.Assets.Count, "Retry did not finish the intended rollback.");
            CheckFiles(project.Root, baseline);
            string archive = recovered.Data.GetProperty("preservedMetadata").GetString()!;
            string[] edits = Directory.GetFiles(archive, Rules, SearchOption.AllDirectories);
            Require(edits.Length == 1 && File.ReadAllBytes(edits[0]).SequenceEqual(lateEdit),
                "Recovery lost an index edit that happened after the initial rollback archive.");
        });

        test("TASK-030 default rollback recovers an interrupted apply without undoing the preceding patch", () =>
        {
            var project = Native(Path.Combine(work, "interrupt-then-rollback", "project"));
            var baseline = Capture(project.Root);
            string first = SimplePatch(Path.Combine(work, "interrupt-then-rollback", "first"), "committed.png");
            string second = SimplePatch(Path.Combine(work, "interrupt-then-rollback", "second"), "uncommitted.png");
            Expect(Invoke("patch", project.Root, "--patch", first, "--quiet"), 0, "patch");
            var committed = Capture(project.Root);
            string marker = Path.Combine(project.Root, ProjectOrganizer.Folder, ".bluebox-organizer");
            using (File.Open(marker, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
                Expect(Invoke("patch", project.Root, "--patch", second, "--quiet"), 3, "patch");
            Expect(Invoke("rollback", project.Root, "--quiet"), 2, "rollback");
            CheckFiles(project.Root, committed);
            Require(ProjectRepository.Open(project.Root).Assets.Any(asset => asset.Name == "committed.png"),
                "Recovering an unfinished patch also removed the previously committed patch.");
            Expect(Invoke("rollback", project.Root, "--quiet"), 0, "rollback");
            CheckFiles(project.Root, baseline);
        });

        test("TASK-030 organizer refuses a stale project session after patch publication", () =>
        {
            var project = Native(Path.Combine(work, "stale-organize", "project"));
            var stale = ProjectRepository.OpenForOutput(project.Root);
            string patch = SimplePatch(Path.Combine(work, "stale-organize", "patch"), "new.png");
            Expect(Invoke("patch", project.Root, "--patch", patch, "--quiet"), 0, "patch");
            var committed = Capture(project.Root);
            bool rejected = false;
            try { ProjectOrganizer.Run(stale); }
            catch (InvalidDataException) { rejected = true; }
            Require(rejected, "A stale organizer session was allowed to overwrite fresh patch history.");
            CheckFiles(project.Root, committed);
            Expect(Invoke("organize", project.Root, "--quiet"), 0, "organize");
            Expect(Invoke("rollback", project.Root, "--quiet"), 0, "rollback");
        });

        test("TASK-030 ordinary organize keeps a pending transaction for explicit recovery", () =>
        {
            var project = Native(Path.Combine(work, "pending-organize", "project"));
            string patch = SimplePatch(Path.Combine(work, "pending-organize", "patch"), "still-pending.png");
            string marker = Path.Combine(project.Root, ProjectOrganizer.Folder, ".bluebox-organizer");
            using (File.Open(marker, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
                Expect(Invoke("patch", project.Root, "--patch", patch, "--quiet"), 3, "patch");
            var before = Capture(project.Root);
            Expect(Invoke("organize", project.Root, "--quiet"), 3, "organize");
            CheckFiles(project.Root, before);
            Expect(Invoke("rollback", project.Root, "--quiet"), 2, "rollback");
        });

        test("TASK-030 refuses read-only imported projects before creating a snapshot", () =>
        {
            var project = Native(Path.Combine(work, "imported", "project"), organize: false, imported: true);
            var baseline = Capture(project.Root);
            string patch = SimplePatch(Path.Combine(work, "imported", "patch"), "new.png");
            Require(Invoke("patch", project.Root, "--patch", patch, "--quiet").ExitCode is 1 or 3,
                "Patch accepted a read-only imported project.");
            CheckFiles(project.Root, baseline);
            Require(!Directory.Exists(Path.Combine(project.Root, "诊断", "回滚快照")), "Read-only project received a snapshot.");
        });
    }

    private static ProjectSession Native(string root, bool organize = true, bool dialogue = true, bool imported = false)
    {
        var project = new ProjectSession { Root = root, Document = new() { Title = "原生项目", Engine = "TASK-030", Imported = imported } };
        Add("image", "original.png", Png, "image", "其他图像");
        Add("voice", "original.wav", Wave(), "audio", "其他音频");
        Add("script", "scenario/start.ks", "元の台詞\n追加台詞\n"u8.ToArray(), "script", "脚本");
        project.Document.AssetCount = project.Assets.Count;
        if (dialogue)
        {
            project.Lines.Add(new() { Id = "line-1", Original = "元の台詞", SourceScript = "scenario/start.ks", SourceLine = 1 });
            ScenarioText.Save(project, project.Lines);
            project.Document.DialogueCount = project.Lines.Count;
        }
        DataJson.Save(project.ProjectFile, project.Document);
        ProjectRepository.WriteAssetIndex(project);
        if (organize) ProjectOrganizer.Run(project);
        return project;

        void Add(string id, string relative, byte[] data, string kind, string category)
        {
            string path = Path.Combine(root, "资源", relative);
            Write(path, data);
            project.Assets.Add(new()
            {
                Id = id, Name = relative, RawPath = path, Kind = kind, Category = category,
                PreviewPath = kind == "image" ? path : "", DecodedSize = data.Length, StoredSize = data.Length,
                Sha256 = SafeFiles.HashFile(path)
            });
        }
    }

    internal static byte[] Wave()
    {
        const int samples = 800;
        using var memory = new MemoryStream();
        using var writer = new BinaryWriter(memory);
        writer.Write("RIFF"u8);
        writer.Write(36 + samples * 2);
        writer.Write("WAVEfmt "u8);
        writer.Write(16);
        writer.Write((short)1);
        writer.Write((short)1);
        writer.Write(8000);
        writer.Write(16000);
        writer.Write((short)2);
        writer.Write((short)16);
        writer.Write("data"u8);
        writer.Write(samples * 2);
        writer.Write(new byte[samples * 2]);
        return memory.ToArray();
    }

    private static string SimplePatch(string directory, string filename)
    {
        Write(Path.Combine(directory, filename), Png);
        SavePatch(directory, new { schemaVersion = 1, addAssets = new[] { new { path = filename } } });
        return directory;
    }

    private static void SavePatch(string directory, object body)
    {
        Directory.CreateDirectory(directory);
        DataJson.Save(Path.Combine(directory, "patch-manifest.json"), body);
    }

    private static void Write(string path, byte[] bytes)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, bytes);
    }

    private static string Snapshot(string root, Invocation applied) =>
        Path.Combine(root, "诊断", "回滚快照", applied.Data.GetProperty("snapshotId").GetString()!);

    private static string OrganizedCopy(string root, string id)
    {
        string folder = Path.Combine(root, ProjectOrganizer.Folder);
        foreach (string line in File.ReadLines(Path.Combine(folder, "资源清单.jsonl")))
        {
            using var json = JsonDocument.Parse(line);
            var asset = json.RootElement;
            if (asset.GetProperty("id").GetString() == id && asset.GetProperty("output").GetString() is { } relative)
                return Path.Combine(folder, relative);
        }
        throw new InvalidDataException("No organized copy for " + id);
    }

    private static Dictionary<string, byte[]?> Capture(string root) => NativeFiles.ToDictionary(relative => relative, relative =>
    {
        string path = Path.Combine(root, relative);
        return File.Exists(path) ? File.ReadAllBytes(path) : null;
    });

    private static void CheckFiles(string root, Dictionary<string, byte[]?> expected)
    {
        foreach (var (relative, bytes) in expected)
        {
            string path = Path.Combine(root, relative);
            Require(bytes == null ? !File.Exists(path) : File.Exists(path) && File.ReadAllBytes(path).SequenceEqual(bytes),
                "Project state differs for " + relative);
        }
    }
}
