using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using BlueBox.Core;

internal static partial class Task054PostFieldTestFixTests
{
    private static void RunEvidence(string root, Action<string, Action> test)
    {
        test("TASK-054 ingest verifies independently decoded media alongside retained originals", () =>
        {
            var fixture = new EvidenceFixture(root, stage =>
            {
                File.WriteAllBytes(Path.Combine(stage, "picture.gal"), UnknownOriginal);
                File.WriteAllBytes(Path.Combine(stage, "scene.lsb"), UnknownOriginal);
                File.WriteAllBytes(Path.Combine(stage, "second.gal"), UnknownOriginal);
            });
            var pending = fixture.Propose();
            AssertProof(pending, 1, 0, 1, 0, 0);
            AssertProof(fixture.Store.ConfirmProposal(pending.Id), 1, 0, 1, 0, 0);
            RequireEvidence(ProjectRepository.Open(fixture.Project).Assets.Count == 4, "The raw originals were not retained.");
        });

        test("TASK-054 retained originals alone cannot establish evidence or a patch gain", () =>
        {
            var ingest = new EvidenceFixture(root, stage =>
            {
                File.Delete(Path.Combine(stage, "base.png"));
                File.WriteAllBytes(Path.Combine(stage, "picture.gal"), UnknownOriginal);
            });
            var patch = new EvidenceFixture(root);
            string snapshot = patch.Patch(["picture.gal"], stage => File.WriteAllBytes(Path.Combine(stage, "picture.gal"), UnknownOriginal));
            RejectEvidence(() => ingest.Propose(), "有效率");
            RejectEvidence(() => patch.Propose(snapshot), "净增量");
        });

        test("TASK-054 an admitted PNG cannot be counted after its indexed kind is forged as other", () =>
        {
            var fixture = new EvidenceFixture(root, stage => File.WriteAllBytes(Path.Combine(stage, "second.png"), EvidencePng(91)));
            var project = ProjectRepository.Open(fixture.Project);
            var image = project.Assets.Single(asset => asset.Name == "second.png");
            RequireEvidence(image.Kind == "image" && image.ExternalMediaFormat == "png", "The fixture did not exercise a checked PNG.");
            image.Kind = "other";
            ProjectRepository.WriteAssetIndex(project);
            RejectEvidence(() => fixture.Propose(), "媒体类型");
        });

        test("TASK-054 a valid PNG cannot prove the different media format claimed by its index", () =>
        {
            var fixture = new EvidenceFixture(root);
            var project = ProjectRepository.Open(fixture.Project);
            var image = project.Assets.Single();
            image.ExternalMediaFormat = "wav";
            ProjectRepository.WriteAssetIndex(project);
            RejectEvidence(() => fixture.Propose(), "媒体格式");
        });

        test("TASK-054 actual PSB model metadata remains a verified derivative", () =>
        {
            var fixture = PsbEvidenceFixture(root);
            var project = ProjectRepository.Open(fixture.Project);
            var metadata = project.Assets.Single(asset => asset.State == PsbResources.ModelMetadataTag);
            RequireEvidence(metadata.Kind == "other" && metadata.ExternalMediaFormat == "json" &&
                metadata.ExternalParentAssetId == "portrait.psb", "The decoder did not produce the expected metadata fixture.");
            RequireEvidence(fixture.Propose().Verification.ValidAssets == project.Assets.Count(asset => asset.Kind == "image") + 1,
                "PSB metadata was lost from verified derivatives.");
        });

        test("TASK-054 verified PSB model metadata requires its real indexed parent", () =>
        {
            var fixture = PsbEvidenceFixture(root);
            var project = ProjectRepository.Open(fixture.Project);
            var parent = project.Assets.Single(asset => asset.Id == "portrait.psb");
            project.Assets.Remove(parent);
            ProjectRepository.WriteAssetIndex(project);
            RejectEvidence(() => fixture.Propose(), "PSB");

            parent.ExternalMediaFormat = null;
            project.Assets.Add(parent);
            ProjectRepository.WriteAssetIndex(project);
            RejectEvidence(() => fixture.Propose(), "PSB");
        });

        foreach (var (caseName, tamper) in new (string, Action<EvidenceFixture, AssetRecord>)[]
        {
            ("blank name", (_, asset) => asset.Name = " "),
            ("out-of-project path", (fixture, asset) =>
            {
                asset.RawPath = Path.Combine(fixture.Home, "outside.gal");
                File.WriteAllBytes(asset.RawPath, UnknownOriginal);
            }),
            ("missing file", (_, asset) => File.Delete(asset.RawPath)),
            ("wrong SHA-256", (_, asset) => File.WriteAllBytes(asset.RawPath, [1, 1, 1, 1, 1, 1])),
            ("wrong size", (_, asset) => asset.StoredSize = ++asset.DecodedSize),
            ("zero claimed size", (_, asset) => asset.StoredSize = asset.DecodedSize = 0),
            ("executable content", (_, asset) => ReplaceEvidenceBytes(asset, "MZ disguised as a picture"u8.ToArray())),
            ("shell script content", (_, asset) => ReplaceEvidenceBytes(asset, "#!/bin/sh\n"u8.ToArray())),
            ("executable name", (_, asset) => asset.OriginalName = "run.exe"),
            ("code name", (_, asset) => RenameOriginal(asset, "run.py")),
            ("supported media name", (_, asset) => RenameOriginal(asset, "unreadable.png")),
            ("forged media kind", (_, asset) => asset.Kind = "image"),
            ("forged unknown state", (_, asset) => asset.State = "pending"),
            ("real decoder error", (_, asset) => asset.Error = "decoder failed during read"),
            ("damaged PNG header", (_, asset) => ReplaceEvidenceBytes(asset, EvidencePng(71)[..32])),
            ("valid PNG disguised as unknown", (_, asset) => ReplaceEvidenceBytes(asset, EvidencePng(71)))
        })
        {
            test("TASK-054 retained original rejects " + caseName, () =>
            {
                var fixture = new EvidenceFixture(root, stage => File.WriteAllBytes(Path.Combine(stage, "picture.gal"), UnknownOriginal));
                var project = ProjectRepository.Open(fixture.Project);
                tamper(fixture, project.Assets.Single(asset => asset.Name == "picture.gal"));
                ProjectRepository.WriteAssetIndex(project);
                RejectEvidence(() => fixture.Propose(), "产物");
            });
        }

        test("TASK-054 a selected patch includes prior audio and dialogue but excludes later outputs", () =>
        {
            var fixture = new EvidenceFixture(root, stage => File.WriteAllBytes(Path.Combine(stage, "picture.gal"), UnknownOriginal));
            string audio = fixture.Patch(["voice.nwa"], stage => File.WriteAllBytes(Path.Combine(stage, "voice.nwa"), EvidenceNwa()));
            string dialogue = fixture.Patch(["scene.ks", "scene.lsb"], stage =>
            {
                File.WriteAllText(Path.Combine(stage, "scene.ks"), "Recovered dialogue");
                File.WriteAllBytes(Path.Combine(stage, "scene.lsb"), UnknownOriginal);
            }, addDialogue: true);
            string image = fixture.Patch(["new.png", "new.gal"], stage =>
            {
                File.WriteAllBytes(Path.Combine(stage, "new.png"), EvidencePng(24));
                File.WriteAllBytes(Path.Combine(stage, "new.gal"), UnknownOriginal);
            });
            var pending = fixture.Propose(image);
            _ = fixture.Patch(["later.png"], stage => File.WriteAllBytes(Path.Combine(stage, "later.png"), EvidencePng(32)));
            AssertProof(fixture.Propose(audio), 2, 0, 2, 1, 0);
            AssertProof(fixture.Propose(dialogue), 3, 1, 4, 1, 1);
            var confirmed = fixture.Store.ConfirmProposal(pending.Id);
            AssertProof(confirmed, 4, 1, 5, 1, 0);
            RequireEvidence(confirmed.EvidenceSha256 == pending.EvidenceSha256, "Later work modified the earlier evidence.");
        });

        test("TASK-054 older raw audio, decoded preview, and script bytes are reverified", () =>
        {
            var fixture = new EvidenceFixture(root);
            _ = fixture.Patch(["voice.nwa", "scene.ks", "scene.lsb"], stage =>
            {
                File.WriteAllBytes(Path.Combine(stage, "voice.nwa"), EvidenceNwa());
                File.WriteAllText(Path.Combine(stage, "scene.ks"), "Recovered dialogue");
                File.WriteAllBytes(Path.Combine(stage, "scene.lsb"), UnknownOriginal);
            }, addDialogue: true);
            string selected = fixture.Patch(["new.png"], stage => File.WriteAllBytes(Path.Combine(stage, "new.png"), EvidencePng(24)));
            var project = ProjectRepository.Open(fixture.Project);
            var voice = project.Assets.Single(asset => asset.Name == "voice.nwa");
            var scene = project.Assets.Single(asset => asset.Name == "scene.ks");
            var originalScript = project.Assets.Single(asset => asset.Name == "scene.lsb");
            RequireEvidence(voice.RawPath != voice.PreviewPath && File.Exists(voice.PreviewPath), "The fixture did not produce a decoded preview.");
            AssertProof(fixture.Propose(selected), 4, 1, 5, 1, 0);
            foreach (string path in new[] { voice.RawPath, voice.PreviewPath, scene.RawPath, originalScript.RawPath })
            {
                byte[] original = File.ReadAllBytes(path);
                File.AppendAllText(path, "tamper");
                RejectEvidence(() => fixture.Propose(selected), "产物");
                File.WriteAllBytes(path, original);
            }
            ReplaceEvidenceBytes(scene, Encoding.UTF8.GetBytes("Forged dialogue"));
            ProjectRepository.WriteAssetIndex(project);
            RejectEvidence(() => fixture.Propose(selected), "产物");
        });

        test("TASK-054 changing the prior dialogue index invalidates a later patch proof", () =>
        {
            var fixture = new EvidenceFixture(root, stage => File.WriteAllText(Path.Combine(stage, "scene.ks"), "Recovered dialogue"));
            _ = fixture.Patch([], _ => { }, addDialogue: true);
            string selected = fixture.Patch(["new.png"], stage => File.WriteAllBytes(Path.Combine(stage, "new.png"), EvidencePng(24)));
            var project = ProjectRepository.Open(fixture.Project);
            project.Lines.Single().Original = "Forged dialogue";
            CoExtractionProject.Save(project, default);
            RejectEvidence(() => fixture.Propose(selected), "台词");
        });

        test("TASK-054 a later patch cannot hide prior external assets or dialogue missing from the live index", () =>
        {
            var fixture = new EvidenceFixture(root, stage => File.WriteAllText(Path.Combine(stage, "scene.ks"), "Recovered dialogue"));
            _ = fixture.Patch([], _ => { }, addDialogue: true);
            string selected = fixture.Patch(["new.png"], stage => File.WriteAllBytes(Path.Combine(stage, "new.png"), EvidencePng(24)));
            var project = ProjectRepository.Open(fixture.Project);
            var baseArt = project.Assets.Single(asset => asset.Name == "base.png");
            project.Assets.Remove(baseArt);
            ProjectRepository.WriteAssetIndex(project);
            RejectEvidence(() => fixture.Propose(selected), "增量索引");
            project.Assets.Add(baseArt);
            project.Lines.Clear();
            CoExtractionProject.Save(project, default);
            RejectEvidence(() => fixture.Propose(selected), "增量索引");
        });

        test("TASK-054 a later snapshot cannot bless a rehashed earlier patch asset", () =>
        {
            var fixture = new EvidenceFixture(root);
            _ = fixture.Patch(["earlier.png"], stage => File.WriteAllBytes(Path.Combine(stage, "earlier.png"), EvidencePng(19)));
            var project = ProjectRepository.Open(fixture.Project);
            var earlier = project.Assets.Single(asset => asset.Name == "earlier.png");
            ReplaceEvidenceBytes(earlier, EvidencePng(90));
            earlier.PreviewSha256 = earlier.Sha256;
            earlier.PreviewByteLength = earlier.DecodedSize;
            ProjectRepository.WriteAssetIndex(project);
            string selected = fixture.Patch(["new.png"], stage => File.WriteAllBytes(Path.Combine(stage, "new.png"), EvidencePng(24)));
            RejectEvidence(() => fixture.Propose(selected), "快照收据");
        });

        test("TASK-054 cumulative and selected-patch rates each enforce the 90 percent threshold", () =>
        {
            byte[] weak = new byte[32];
            "YSTB"u8.CopyTo(weak);
            var highCumulative = new EvidenceFixture(root, stage =>
            {
                for (byte i = 1; i <= 20; i++) File.WriteAllBytes(Path.Combine(stage, $"{i}.png"), EvidencePng(i));
            });
            string lowPatch = highCumulative.Patch(["new.png", "unchecked.ybn"], stage =>
            {
                File.WriteAllBytes(Path.Combine(stage, "new.png"), EvidencePng(101));
                File.WriteAllBytes(Path.Combine(stage, "unchecked.ybn"), weak);
            });
            RejectEvidence(() => highCumulative.Propose(lowPatch), "有效率");
            var lowCumulative = new EvidenceFixture(root, stage => File.WriteAllBytes(Path.Combine(stage, "unchecked.ybn"), weak));
            string highPatch = lowCumulative.Patch(["new.png"], stage => File.WriteAllBytes(Path.Combine(stage, "new.png"), EvidencePng(101)));
            RejectEvidence(() => lowCumulative.Propose(highPatch), "有效率");
            var threshold = new EvidenceFixture(root, stage =>
            {
                for (byte i = 1; i <= 7; i++) File.WriteAllBytes(Path.Combine(stage, $"{i}.png"), EvidencePng(i));
                File.WriteAllBytes(Path.Combine(stage, "unchecked.ybn"), weak);
            });
            string valid = threshold.Patch(["new.png"], stage => File.WriteAllBytes(Path.Combine(stage, "new.png"), EvidencePng(101)));
            AssertProof(threshold.Propose(valid), 9, 0, 10, 1, 0);
        });

        test("TASK-054 a legacy draft with changed cumulative evidence requires review of a fresh proposal", () =>
        {
            var fixture = new EvidenceFixture(root);
            string selected = fixture.Patch(["new.png"], stage => File.WriteAllBytes(Path.Combine(stage, "new.png"), EvidencePng(24)));
            var current = fixture.Propose(selected);
            var asset = ProjectRepository.Open(fixture.Project).Assets.Single(asset => asset.Name == "new.png");
            byte[] legacy = JsonSerializer.SerializeToUtf8Bytes(new
            {
                asset.Id, asset.Name, asset.OriginalName, asset.ArchiveMember, asset.RawPath, asset.PreviewPath,
                RawDigest = asset.Sha256, PreviewDigest = (string?)null, Valid = true
            }, DataJson.LineOptions);
            string legacyDigest = Convert.ToHexString(SHA256.HashData([.. legacy, (byte)'\n']));
            var original = current with
            {
                EvidenceSha256 = legacyDigest,
                Verification = current.Verification with { ValidAssets = 1, OutputCount = 1 }
            };
            File.WriteAllText(Path.Combine(fixture.Home, "Data", "engine-library", "pending.jsonl"),
                JsonSerializer.Serialize(original, DataJson.LineOptions) + "\n");
            RejectEvidence(() => fixture.Store.ConfirmProposal(original.Id), "重新提交");
            RequireEvidence(fixture.Store.List().Pending.Single().Id == original.Id && fixture.Store.List().Confirmed.Count == 0,
                "Confirmation changed the legacy draft before review of the cumulative proof.");
            var fresh = fixture.Propose(selected, original.LineageId);
            var confirmed = fixture.Store.ConfirmProposal(fresh.Id);
            AssertProof(confirmed, 2, 0, 2, 1, 0);
            RequireEvidence(confirmed.EvidenceSha256 != legacyDigest, "The confirmed record retained a digest covering only one patch.");
        });
    }

    private static readonly byte[] UnknownOriginal = [0, 3, 17, 91, 44, 93];

    private static EvidenceFixture PsbEvidenceFixture(string root) => new(root, stage =>
    {
        File.WriteAllBytes(Path.Combine(stage, "portrait.psb"), Task027PipelineTests.AffineFixture());
        for (byte i = 1; i <= 20; i++) File.WriteAllBytes(Path.Combine(stage, $"{i}.png"), EvidencePng(i));
    });

    private sealed class EvidenceFixture
    {
        private readonly string source;

        internal string Home { get; }
        internal string Project { get; }
        internal LocalEngineStore Store { get; }

        internal EvidenceFixture(string root, Action<string>? addStage = null)
        {
            Home = Directory.CreateDirectory(Path.Combine(root, "evidence-" + Guid.NewGuid().ToString("N")[..12])).FullName;
            string game = Directory.CreateDirectory(Path.Combine(Home, "game")).FullName;
            string stage = Directory.CreateDirectory(Path.Combine(Home, "staged")).FullName;
            source = Path.Combine(game, "sample.bb054");
            Project = Path.Combine(Home, "project");
            File.WriteAllBytes(source, "BB54 sample archive"u8.ToArray());
            File.WriteAllBytes(Path.Combine(stage, "base.png"), EvidencePng(42));
            addStage?.Invoke(stage);
            _ = new AgentCommands(Home).Ingest(stage, Project, sourceRoot: game);
            Store = new(Home);
        }

        internal LocalEngineRecord Propose(string? snapshot = null, string? lineageId = null) => Store.Propose(new()
        {
            Name = "TASK-054 evidence", EngineId = "task054-evidence", ExecutionKind = "ai-recipe",
            Extensions = [".bb054"], MagicHex = "42423534", AlgorithmNotes = "Read the sample resource directory.",
            BoundSnapshotId = snapshot, LineageId = lineageId
        }, source, Project);

        internal string Patch(string[] paths, Action<string> write, bool addDialogue = false)
        {
            string stage = Directory.CreateDirectory(Path.Combine(Home, "patch-" + Guid.NewGuid().ToString("N")[..12])).FullName;
            write(stage);
            DataJson.Save(Path.Combine(stage, "patch-manifest.json"), new
            {
                schemaVersion = 1,
                addAssets = paths.Select(path => new { path }).ToArray(),
                addDialogue = addDialogue ? new[] { new { id = "verified-line", sourceScript = "scene.ks", sourceLine = 1,
                    speaker = "Test speaker", original = "Recovered dialogue" } } : null
            });
            return CoExtractionPatchService.Patch(Project, stage, Home).SnapshotId;
        }
    }

    private static byte[] EvidencePng(byte color) => PgdPng.Encode(new() { Width = 1, Height = 1, Bgra = [color, 83, 123, 255] });

    private static byte[] EvidenceNwa() => SiglusGameTests.Nwa();

    private static void ReplaceEvidenceBytes(AssetRecord asset, byte[] bytes)
    {
        File.WriteAllBytes(asset.RawPath, bytes);
        asset.StoredSize = asset.DecodedSize = bytes.Length;
        asset.Sha256 = Convert.ToHexString(SHA256.HashData(bytes));
    }

    private static void RenameOriginal(AssetRecord asset, string name)
    {
        string path = Path.Combine(Path.GetDirectoryName(asset.RawPath)!, name);
        File.Move(asset.RawPath, path);
        asset.RawPath = path;
        asset.Id = asset.OriginalName = asset.Name = name;
    }

    private static void AssertProof(LocalEngineRecord record, int assets, int lines, int outputs, int netAssets, int netLines)
    {
        var proof = record.Verification;
        RequireEvidence(proof.ValidAssets == assets && proof.ValidDialogue == lines && proof.OutputCount == outputs &&
            proof.ValidRate == (assets + lines) / (double)outputs && proof.NetAddedAssets == netAssets && proof.NetAddedDialogue == netLines,
            $"Expected assets={assets}, lines={lines}, outputs={outputs}, net={netAssets}/{netLines}. Actual {proof}.");
    }

    private static void RejectEvidence(Action action, string errorFragment)
    {
        try { action(); }
        catch (InvalidDataException error) when (error.Message.Contains(errorFragment, StringComparison.Ordinal)) { return; }
        throw new InvalidOperationException("Expected rejection containing " + errorFragment);
    }

    private static void RequireEvidence(bool condition, string reason)
    {
        if (!condition) throw new InvalidOperationException(reason);
    }
}
