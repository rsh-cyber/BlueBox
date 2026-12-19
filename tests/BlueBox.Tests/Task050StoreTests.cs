using System.Buffers.Binary;
using System.IO;
using System.Text;
using BlueBox.Core;

internal static class Task050StoreTests
{
    internal static void Run(string root, Action<string, Action> test)
    {
        test("TASK-050 proposal source must be in the game's recorded source root", () =>
        {
            var fixture = new Fixture(root);
            string unrelated = Path.Combine(fixture.Home, "unrelated.bb050");
            File.Copy(fixture.Source, unrelated);
            Reject(() => fixture.Store.Propose(fixture.Recipe, unrelated, fixture.Project), "源");
            Require(fixture.Store.List().Pending.Count == 0, "An unrelated source was accepted.");
        });

        test("TASK-050 claimed magic is checked against the archive bytes", () =>
        {
            var fixture = new Fixture(root);
            Reject(() => fixture.Propose(fixture.Recipe with { MagicHex = "41424344" }), "魔数");
            Require(fixture.Store.List().Pending.Count == 0, "A bad source signature was persisted.");
        });

        test("TASK-050 image bytes must decode even when the asset index claims the right digest", () =>
        {
            var fixture = new Fixture(root);
            var project = ProjectRepository.Open(fixture.Project);
            var image = project.Assets.Single();
            File.WriteAllBytes(image.RawPath, Png(19)[..32]);
            image.DecodedSize = new FileInfo(image.RawPath).Length;
            image.Sha256 = SafeFiles.HashFile(image.RawPath);
            ProjectRepository.WriteAssetIndex(project);
            Reject(() => fixture.Propose(fixture.Recipe), "产物");
        });

        test("TASK-050 an indexed empty output disqualifies otherwise valid evidence", () =>
        {
            var fixture = new Fixture(root);
            var project = ProjectRepository.Open(fixture.Project);
            var output = project.Assets.Single();
            string empty = Path.Combine(Path.GetDirectoryName(output.RawPath)!, "empty.png");
            File.WriteAllBytes(empty, []);
            project.Assets.Add(new()
            {
                Id = "empty.png", Name = "empty.png", RawPath = empty, Kind = "image",
                ExternalMediaFormat = "png", Sha256 = SafeFiles.HashFile(empty)
            });
            ProjectRepository.WriteAssetIndex(project);
            Reject(() => fixture.Propose(fixture.Recipe), "产物");
        });

        test("TASK-050 audio container claims require a complete nonempty sound payload", () =>
        {
            var fixture = new Fixture(root, stage => File.WriteAllBytes(Path.Combine(stage, "voice.wav"), Wave()));
            var pending = fixture.Propose(fixture.Recipe);
            Require(pending.Verification.ValidAssets == 2, "The valid PCM track was not decoded.");
            var project = ProjectRepository.Open(fixture.Project);
            var audio = project.Assets.Single(asset => asset.Name == "voice.wav");
            File.WriteAllBytes(audio.RawPath, Wave()[..44]);
            audio.DecodedSize = new FileInfo(audio.RawPath).Length;
            audio.Sha256 = SafeFiles.HashFile(audio.RawPath);
            ProjectRepository.WriteAssetIndex(project);
            Reject(() => fixture.Propose(fixture.Recipe), "产物");
        });

        test("TASK-050 patch dialogue gains require matching script lines and distinct content", () =>
        {
            var fixture = new Fixture(root, stage => File.WriteAllText(Path.Combine(stage, "scene.ks"), "Recovered line"));
            string snapshot = fixture.PatchDialogue("recovered-one");
            var valid = fixture.Propose(fixture.Recipe with { BoundSnapshotId = snapshot });
            var project = ProjectRepository.Open(fixture.Project);
            Require(valid.Verification.NetAddedDialogue == 1 && valid.Verification.NetAddedAssets == 0 &&
                project.Lines.Single().Speaker == "Named Speaker", "The positive dialogue delta or its speaker was lost.");
            string duplicate = fixture.PatchDialogue("recovered-copy");
            Reject(() => fixture.Propose(fixture.Recipe with { BoundSnapshotId = duplicate }), "净增量");
            project = ProjectRepository.Open(fixture.Project);
            project.Lines.Single(line => line.Id == "recovered-copy").Original = "invented line";
            CoExtractionProject.Save(project, CancellationToken.None);
            Reject(() => fixture.Propose(fixture.Recipe with { BoundSnapshotId = duplicate }), "台词产物");
        });

        test("TASK-050 compiled script signatures alone provide no extraction evidence", () =>
        {
            foreach (var (name, header) in new[]
            {
                ("fake.ybn", "YSTB"u8.ToArray()),
                ("fake-legacy.ybn", "YSTL"u8.ToArray()),
                ("fake.bsc", "BurikoCompiledScriptVer1.00"u8.ToArray())
            })
            {
                byte[] opaque = new byte[64];
                header.CopyTo(opaque, 0);
                var fixture = new Fixture(root, stage => File.WriteAllBytes(Path.Combine(stage, name), opaque));
                Require(ProjectRepository.Open(fixture.Project).Assets.Any(asset =>
                    asset.Name == name && asset.ExternalMediaFormat == "script-binary" && asset.Error.Length == 0),
                    "The fixture did not exercise a common-intake retained script.");
                Reject(() => fixture.Propose(fixture.Recipe), "产物");
                Require(!LocalEngineVerifier.IsVerifiedPayload(new(fixture.Source, name, 0, opaque.Length, opaque), default),
                    "A signature-only compiled script proved the live extraction path.");
            }
        });

        test("TASK-050 replay binds verified archive member names and decoded bytes", () =>
        {
            var fixture = new Fixture(root);
            var recipe = Declarative(fixture.Recipe);
            File.WriteAllBytes(fixture.Source, Archive("other.png", Png(19)));
            Reject(() => fixture.Propose(recipe), "复现");
            File.WriteAllBytes(fixture.Source, Archive("witness.png", Png(29)));
            Reject(() => fixture.Propose(recipe), "复现");
            File.WriteAllBytes(fixture.Source, Archive("witness.png", Png(19)));
            var pending = fixture.Propose(recipe);
            Require(pending.Verification.IndependentlyReproduced, "The valid archive was not independently replayed.");
        });

        test("TASK-050 the live probe decodes native TLG pixels and refuses truncated image data", () =>
        {
            byte[] tlg = Tlg();
            var fixture = new Fixture(root, stage => File.WriteAllBytes(Path.Combine(stage, "still.tlg"), tlg));
            File.WriteAllBytes(fixture.Source, Archive("still.tlg", tlg));
            var pending = fixture.Propose(Declarative(fixture.Recipe));
            var record = fixture.Store.ConfirmProposal(pending.Id);
            string game = Path.GetDirectoryName(fixture.Source)!;
            var valid = LocalEngineArchiveReader.ReadSample(fixture.Source, game, record, default).Single();
            Require(LocalEngineVerifier.IsVerifiedPayload(valid, default), "A converted TLG witness failed the live probe.");

            File.WriteAllBytes(fixture.Source, Archive("still.tlg", tlg[..^1]));
            var corrupt = LocalEngineArchiveReader.ReadSample(fixture.Source, game, record, default).Single();
            Require(!LocalEngineVerifier.IsVerifiedPayload(corrupt, default), "A truncated TLG passed the live probe.");
        });

        test("TASK-050 converted previews must reproduce from their real original bytes", () =>
        {
            byte[] tlg = Tlg();
            var fixture = new Fixture(root, stage => File.WriteAllBytes(Path.Combine(stage, "still.tlg"), tlg));
            var project = ProjectRepository.Open(fixture.Project);
            var still = project.Assets.Single(asset => asset.Name == "still.tlg");
            byte[] correctPreview = File.ReadAllBytes(still.PreviewPath);
            File.WriteAllBytes(still.PreviewPath, Png(251));
            still.PreviewSha256 = SafeFiles.HashFile(still.PreviewPath);
            still.PreviewByteLength = new FileInfo(still.PreviewPath).Length;
            ProjectRepository.WriteAssetIndex(project);
            Reject(() => fixture.Propose(fixture.Recipe), "产物");

            File.WriteAllBytes(still.PreviewPath, correctPreview);
            still.PreviewSha256 = SafeFiles.HashFile(still.PreviewPath);
            still.PreviewByteLength = correctPreview.Length;
            File.WriteAllBytes(still.RawPath, tlg[..^1]);
            still.Sha256 = SafeFiles.HashFile(still.RawPath);
            still.DecodedSize = tlg.Length - 1;
            ProjectRepository.WriteAssetIndex(project);
            Reject(() => fixture.Propose(fixture.Recipe), "产物");
        });

        test("TASK-050 a valid proposal stays pending until confirmation and deletion is immediate", () =>
        {
            var fixture = new Fixture(root);
            var pending = fixture.Propose(fixture.Recipe);
            var list = fixture.Store.List();
            Require(list.Pending.Single().Id == pending.Id && list.Confirmed.Count == 0 && pending.ConfirmedUtc == null,
                "The proposal bypassed pending status.");
            Require(pending.SourcePackageSha256 == SafeFiles.HashFile(fixture.Source) && pending.SourceSampleSize == 16 &&
                pending.SourceHeaderHex == "42423530010002000300040005000600" && pending.BoundSnapshotId == "ingest",
                "The source evidence was not calculated from disk.");
            Require(fixture.Store.ReadConfirmed(default).Count == 0, "A pending proposal was visible to scans.");
            var confirmed = fixture.Store.ConfirmProposal(pending.Id);
            Require(confirmed.ConfirmedUtc != null && fixture.Store.List().Pending.Count == 0 &&
                fixture.Store.ReadConfirmed(default).Single().Id == pending.Id,
                "Confirmation did not publish the pending proposal.");
            Require(fixture.Store.DeleteRecord(confirmed.Id) && fixture.Store.ReadConfirmed(default).Count == 0,
                "Deleted record remained available for scans.");
        });

        test("TASK-050 confirmation refuses a changed source fingerprint", () =>
        {
            var fixture = new Fixture(root);
            var pending = fixture.Propose(fixture.Recipe);
            File.AppendAllText(fixture.Source, "changed");
            Reject(() => fixture.Store.ConfirmProposal(pending.Id), "改变");
            Require(fixture.Store.List().Pending.Single().Id == pending.Id &&
                fixture.Store.List().Confirmed.Count == 0, "Changed evidence became active.");
        });

        test("TASK-050 simultaneous store operations preserve every proposal and activation", () =>
        {
            var fixtures = Enumerable.Range(0, 4).Select(_ => new Fixture(root)).ToArray();
            var store = fixtures[0].Store;
            string portableRoot = fixtures[0].Home;
            var pending = fixtures.Select((fixture, index) => Task.Run(() =>
                store.Propose(fixture.Recipe with { Name = $"Proposal {index}" }, fixture.Source, fixture.Project))).ToArray();
            Task.WaitAll(pending);
            var activations = pending.Select(proposal => Task.Run(() =>
                new LocalEngineStore(portableRoot).ConfirmProposal(proposal.Result.Id))).ToArray();
            Task.WaitAll(activations);
            var inventory = store.List();
            Require(inventory.Pending.Count == 0 && inventory.Confirmed.Count == 4 &&
                inventory.Confirmed.Select(record => record.Id).ToHashSet().SetEquals(pending.Select(proposal => proposal.Result.Id)),
                "Concurrent stores lost a record or published a stale pending shadow.");
        });

        test("TASK-050 an asset rename or duplicate patch payload provides no net gain", () =>
        {
            var fixture = new Fixture(root);
            string duplicate = fixture.Patch("copy.png", 19);
            Reject(() => fixture.Propose(fixture.Recipe with { BoundSnapshotId = duplicate }), "净增量");
        });

        test("TASK-050 evidence cannot be borrowed from a later patch for a metadata-only snapshot", () =>
        {
            var fixture = new Fixture(root);
            string metadata = fixture.PatchMetadata();
            _ = fixture.Patch("new.png", 27);
            Reject(() => fixture.Propose(fixture.Recipe with { BoundSnapshotId = metadata }), "净增量");
        });

        test("TASK-050 a newer index digest cannot replace the selected snapshot's file receipt", () =>
        {
            var fixture = new Fixture(root);
            string patch = fixture.Patch("new.png", 27);
            var project = ProjectRepository.Open(fixture.Project);
            var image = project.Assets.Single(asset => asset.Name == "new.png");
            File.WriteAllBytes(image.RawPath, Png(28));
            image.Sha256 = SafeFiles.HashFile(image.RawPath);
            image.DecodedSize = new FileInfo(image.RawPath).Length;
            ProjectRepository.WriteAssetIndex(project);
            Reject(() => fixture.Propose(fixture.Recipe with { BoundSnapshotId = patch }), "SHA-256");
        });

        test("TASK-050 rollback revokes pending and confirmed proposals from every removed snapshot", () =>
        {
            var fixture = new Fixture(root);
            var retained = fixture.Propose(fixture.Recipe);
            string first = fixture.Patch("first.png", 27);
            string last = fixture.Patch("last.png", 31);
            var firstPending = fixture.Propose(fixture.Recipe with { BoundSnapshotId = first });
            var lastPending = fixture.Propose(fixture.Recipe with { BoundSnapshotId = last });
            Require(firstPending.Verification.NetAddedAssets == 1 && lastPending.Verification.NetAddedAssets == 1,
                "The net new assets were not scoped to their respective snapshots.");
            fixture.Store.ConfirmProposal(firstPending.Id);
            fixture.Store.ConfirmProposal(lastPending.Id);
            _ = fixture.Propose(fixture.Recipe with { BoundSnapshotId = last });
            _ = CoExtractionPatchService.Rollback(fixture.Project, first, fixture.Home);
            var list = fixture.Store.List();
            Require(list.Pending.Single().Id == retained.Id && list.Confirmed.Count == 0,
                "Rollback kept a revoked proposal or removed unrelated ingest evidence.");
        });
    }

    private sealed class Fixture
    {
        public string Home { get; }
        public string Source { get; }
        public string Project { get; }
        public LocalEngineStore Store { get; }
        public LocalEngineProposal Recipe { get; } = new()
        {
            Name = "TASK-050 store witness", EngineId = "task050-store", ExecutionKind = "ai-recipe",
            Extensions = [".bb050"], MagicHex = "42423530", Summary = "Fixture archive",
            AlgorithmNotes = "Read the sample directory and inspect each member."
        };

        public Fixture(string root, Action<string>? addStage = null)
        {
            Home = Directory.CreateDirectory(Path.Combine(root, "task050-store-" + Guid.NewGuid().ToString("N")[..12])).FullName;
            string game = Directory.CreateDirectory(Path.Combine(Home, "game")).FullName;
            string stage = Directory.CreateDirectory(Path.Combine(Home, "stage")).FullName;
            Source = Path.Combine(game, "sample.bb050");
            Project = Path.Combine(Home, "project");
            File.WriteAllBytes(Source, Convert.FromHexString("42423530010002000300040005000600"));
            File.WriteAllBytes(Path.Combine(stage, "witness.png"), Png(19));
            addStage?.Invoke(stage);
            _ = new AgentCommands(Home).Ingest(stage, Project, sourceRoot: game);
            Store = new(Home);
        }

        public LocalEngineRecord Propose(LocalEngineProposal proposal) => Store.Propose(proposal, Source, Project);

        public string Patch(string name, byte color)
        {
            string patch = Directory.CreateDirectory(Path.Combine(Home, "patch-" + name)).FullName;
            File.WriteAllBytes(Path.Combine(patch, name), Png(color));
            DataJson.Save(Path.Combine(patch, "patch-manifest.json"), new { schemaVersion = 1, addAssets = new[] { new { path = name } } });
            return CoExtractionPatchService.Patch(Project, patch, Home).SnapshotId;
        }

        public string PatchMetadata()
        {
            string patch = Directory.CreateDirectory(Path.Combine(Home, "patch-metadata")).FullName;
            DataJson.Save(Path.Combine(patch, "patch-manifest.json"), new
            {
                schemaVersion = 1,
                assetOverrides = new[] { new { assetId = "witness.png", browseGroup = "替代分组", categoryEvidence = "任务样本" } }
            });
            string id = CoExtractionPatchService.Patch(Project, patch, Home).SnapshotId;
            Require(id.Length > 0, "The metadata patch did not publish a snapshot.");
            return id;
        }

        public string PatchDialogue(string id)
        {
            string patch = Directory.CreateDirectory(Path.Combine(Home, "patch-" + id)).FullName;
            DataJson.Save(Path.Combine(patch, "patch-manifest.json"), new
            {
                schemaVersion = 1,
                addDialogue = new[] { new { id, sourceScript = "scene.ks", sourceLine = 1, speaker = "Named Speaker", original = "Recovered line" } }
            });
            string snapshot = CoExtractionPatchService.Patch(Project, patch, Home).SnapshotId;
            Require(snapshot.Length > 0, "The dialogue patch did not publish a snapshot.");
            return snapshot;
        }
    }

    private static byte[] Png(byte color) => PgdPng.Encode(new() { Width = 1, Height = 1, Bgra = [color, 52, 91, 255] });

    private static byte[] Tlg() => [.. "TLG5.0\0raw\x1a"u8, 3, 1, 0, 0, 0, 1, 0, 0, 0, 1, 0, 0, 0, 18, 0, 0, 0,
        1, 1, 0, 0, 0, 3, 1, 1, 0, 0, 0, 7, 1, 1, 0, 0, 0, 12];

    private static LocalEngineProposal Declarative(LocalEngineProposal basis) => basis with
    {
        ExecutionKind = "declarative-archive",
        AlgorithmNotes = "",
        DeclarativeSpec = new()
        {
            Count = new() { Offset = 4, Width = 4 },
            DirectoryOffset = 8,
            Entries = new()
            {
                NameKind = "fixed", NameLength = 16, RecordSize = 24,
                Offset = new() { Offset = 16, Width = 4 },
                StoredLength = new() { Offset = 20, Width = 4 }
            }
        }
    };

    private static byte[] Wave() => Convert.FromHexString(
        "524946462600000057415645666D74201000000001000100401F0000803E0000020010006461746102000000A000");

    private static byte[] Archive(string name, byte[] payload)
    {
        byte[] result = new byte[32 + payload.Length];
        "BB50"u8.CopyTo(result);
        BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(4), 1);
        Encoding.UTF8.GetBytes(name).CopyTo(result, 8);
        BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(24), 32);
        BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(28), (uint)payload.Length);
        payload.CopyTo(result, 32);
        return result;
    }

    private static void Reject(Action action, string reason)
    {
        try { action(); }
        catch (InvalidDataException error) when (error.Message.Contains(reason, StringComparison.Ordinal)) { return; }
        catch (ArgumentException error) when (error.Message.Contains(reason, StringComparison.Ordinal)) { return; }
        throw new InvalidOperationException("A proposal should have been rejected for " + reason + ".");
    }

    private static void Require(bool condition, string description)
    {
        if (!condition) throw new InvalidOperationException(description);
    }
}
