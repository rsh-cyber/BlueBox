using System.IO;
using System.Text;
using System.Text.Json;
using BlueBox.Core;

internal static partial class Task034ReaderTests
{
    static partial void RunPortableProfileTests(string work, Action<string, Action> test)
    {
        test("TASK-034 CLI and MCP resolve protected XP3 and EVB profiles at the executable root from foreign CWD", () =>
        {
            const string title = "TASK-034 independent fixture";
            const string protectedFile = "protected.xp3";
            const string boxedFile = "language-support.xp3";
            const string scriptedMember = "story.ks";
            string runtime = Directory.CreateDirectory(Path.Combine(work, "portable-app")).FullName;
            string foreign = Directory.CreateDirectory(Path.Combine(work, "foreign working directory")).FullName;
            string game = Directory.CreateDirectory(Path.Combine(work, "protected game")).FullName;
            string cli = CopyCli(runtime);
            var profile = Task033Xp3Tests.NewCxProfile(offset: 1029, title: title);
            static byte[] Script(string speaker, string line) =>
                [.. Encoding.UTF8.GetPreamble(), .. Encoding.UTF8.GetBytes($"; Portable profile fixture\n*opening\n[speaker name={speaker}]\n{line}[pl]\n")];
            byte[] translated = Script("花", "我们一起去看晴天吧！");
            byte[] first = new byte[4357];
            byte[] second = new byte[4489];
            new Random(253).NextBytes(first);
            new Random(263).NextBytes(second);
            File.WriteAllBytes(Path.Combine(game, "main.xp3"),
                Xp3Tests.Make("scenario/story.ks", Script("花", "一緒に晴れた空を見に行こう。")));
            Task033Xp3Tests.ProtectedFixture(game, "protected", profile, ("first.bin", first), ("second.bin", second));
            string nested = Task033Xp3Tests.ProtectedFixture(work, "nested-virtual-member", profile,
                (scriptedMember, translated), ("marker.bin", second));
            File.WriteAllBytes(Path.Combine(game, boxedFile), Xp3VirtualBoxTests.Wrap(out _, ("patch.xp3", File.ReadAllBytes(nested))));
            File.WriteAllBytes(Path.Combine(game, "voice.ovk"), SiglusGameTests.Ovk());
            string plan = Path.Combine(work, "protected-reader-plan.json");
            DataJson.Save(plan, new Dictionary<string, string> { ["main.xp3"] = "xp3", [protectedFile] = "xp3", [boxedFile] = "xp3" });

            WritePortableProfile(foreign, profile);
            var wrongRoot = Task029CliTests.InvokeFromDirectory(cli, foreign, "scan", game, "--reader-plan", plan, "--quiet");
            Task029CliTests.Expect(wrongRoot, 0, "scan");
            Require(Protection(wrongRoot.Data, protectedFile).GetProperty("status").GetString() == "profile-unverified" &&
                Protection(wrongRoot.Data, boxedFile).GetProperty("status").GetString() == "profile-unverified",
                "CLI used the profile from the working directory.");

            WritePortableProfile(runtime, profile);
            WritePortableProfile(foreign, Task033Xp3Tests.NewCxProfile(offset: 1091, title: "CWD decoy profile"));
            var direct = Task029CliTests.InvokeFromDirectory(cli, foreign, "scan", game, "--reader-plan", plan, "--quiet");
            Task029CliTests.Expect(direct, 0, "scan");
            CheckProfileVotes(direct.Data, protectedFile, boxedFile, profile.Label);
            string directOutput = Path.Combine(work, "portable-cli-project");
            var extracted = Task029CliTests.InvokeFromDirectory(cli, foreign, "extract", game, "--reader-plan", plan, "--output", directOutput,
                "--no-compose", "--no-semantic", "--quiet");
            Require(extracted.ExitCode is 0 or 2, "CLI profile extraction failed: " + extracted.Json);
            var directProject = ProjectRepository.Open(directOutput);
            CheckProtectedAssets(directProject);
            Require(directProject.Document.PatchDistributions?.Any(proof => proof.Package == boxedFile && proof.VirtualMember == "patch.xp3") == true,
                "Declared patch proof did not retain the verified EVB mount.");
            Require(directProject.Assets.Any(asset => asset.Package == "voice.ovk" && asset.Name == "voice#00002.ogg"),
                "The independent OVK was lost when attached to a profiled XP3 entrance.");

            File.WriteAllBytes(Path.Combine(game, "ethornell.arc"), BgiArchive(true, 12));
            using var client = new Task031McpClient(foreign, quiet: true, executable: cli);
            client.Initialize();
            var scanned = client.Call("bluebox_scan", new { sourceRoot = game, readerPlan = plan }).GetProperty("data");
            CheckProfileVotes(scanned, protectedFile, boxedFile, profile.Label);
            Require(scanned.GetProperty("candidates").EnumerateArray().Single().GetProperty("engineId").GetString() == "bgi",
                "Fixture failed to select a non-Kirikiri main entrance for the merged extraction.");
            string mergedOutput = Path.Combine(work, "portable-mcp-project");
            var merged = client.Call("bluebox_extract", new { sourceRoot = game, readerPlan = plan, output = mergedOutput, noCompose = true, noSemantic = true });
            Require(merged.GetProperty("data").GetProperty("engine").GetString() == "bgi", "MCP did not use the merged entrance.");
            client.End();
            CheckProtectedAssets(ProjectRepository.Open(mergedOutput));
            var child = ProjectRepository.Open(GameEntrances.ChildFolder(mergedOutput, "kirikiri"));
            Require(child.Document.PatchDistributions?.Any(proof => proof.Package == boxedFile && proof.VirtualMember == "patch.xp3") == true,
                "The merged child project lost its declared patch mount.");

            void CheckProtectedAssets(ProjectSession project)
            {
                Require(File.ReadAllBytes(project.Assets.Single(asset => asset.Package == protectedFile && asset.Name == "first.bin").RawPath).SequenceEqual(first) &&
                    File.ReadAllBytes(project.Assets.Single(asset => asset.Package == boxedFile && asset.Name == scriptedMember).RawPath).SequenceEqual(translated),
                    "Portable extraction did not persist the profiled XP3 and mounted script bytes.");
            }
        });
    }

    private static string CopyCli(string runtime)
    {
        string source = Task029CliTests.Locate();
        foreach (string path in Directory.EnumerateFiles(Path.GetDirectoryName(source)!))
            if (Path.GetExtension(path) is ".exe" or ".dll" or ".json" || path == source)
                File.Copy(path, Path.Combine(runtime, Path.GetFileName(path)), overwrite: true);
        return Path.Combine(runtime, Path.GetFileName(source));
    }

    private static void WritePortableProfile(string root, Xp3CxProfile profile)
    {
        string folder = Directory.CreateDirectory(Path.Combine(root, "Data", "profiles")).FullName;
        DataJson.Save(Path.Combine(folder, "Xp3Cx.user.json"), new[]
        {
            new { profile.Mask, profile.Offset, profile.Leaves, profile.Pairs, profile.Singles, profile.Table, profile.Titles }
        });
    }

    private static void CheckProfileVotes(JsonElement scan, string raw, string boxed, string profile)
    {
        foreach (string package in new[] { raw, boxed })
        {
            var evidence = Protection(scan, package);
            Require(evidence.GetProperty("status").GetString() == "profile-verified" &&
                evidence.GetProperty("verifiedProfile").GetString() == profile &&
                evidence.GetProperty("matchingSamples").GetInt32() == 2, "Portable Cx evidence was lost for " + package);
        }
    }

    private static JsonElement Protection(JsonElement scan, string package)
    {
        var candidate = scan.GetProperty("candidates").EnumerateArray().SelectMany(item =>
            item.GetProperty("additionalEntrances").EnumerateArray().Prepend(item))
            .Single(item => item.GetProperty("engineId").GetString() == "kirikiri");
        return candidate.GetProperty("packageCoverage").EnumerateArray().Single(row => row.GetProperty("source").GetString() == package)
            .GetProperty("xp3Protection");
    }
}
