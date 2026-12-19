using System.IO;
using System.Security.Cryptography;
using BlueBox.Core;

internal static partial class Task067Xp3ModernTests
{
    private static readonly string[] Families =
        ["HxCrypt", "HxCryptLite", "SenrenCxCrypt", "CabbageCxCrypt", "NanaCxCrypt", "RiddleCxCrypt", "YuzuCrypt"];

    internal static void Run(string root, Action<string, Action> test)
    {
        string directory = Directory.CreateDirectory(Path.Combine(root, "task067")).FullName;
        RunHxPayload(test);
        Task067HxIndexTests.Run(directory, test);
        Task067YuzuVectors.Run(test);
        RunArchives(directory, test);
        test("TASK-067 built-in catalogue supplies every modern XP3 family without Formats.dat", () =>
        {
            var profiles = Xp3CxCatalog.Load(directory);
            RequireFamilies(profiles.Profiles);
        });
        test("TASK-067 profile directory accepts more than the prior 128 external slots", () =>
        {
            string large = Directory.CreateDirectory(Path.Combine(directory, "large-catalog")).FullName;
            var shape = MakeHxVectorProfile(Xp3ModernKind.SenrenCxCrypt, 0);
            var rows = Enumerable.Range(0, 160).Select(i => new
            {
                Mask = 0x10000 + i, shape.Offset, shape.Leaves, shape.Pairs, shape.Singles, shape.Table,
                Titles = new[] { $"fixture {i}" }
            }).ToArray();
            DataJson.Save(Path.Combine(large, "Xp3Cx.user.json"), rows);
            var catalog = Xp3CxCatalog.Load(large);
            Require(catalog.Profiles.Length == Xp3NekoProfile.Profiles.Value.Length + rows.Length &&
                catalog.Diagnostics.Length == 0, "External profiles were clipped at the legacy limit.");
        });
        test("TASK-103 built-in RiddleCxCrypt profiles retain both payload keys and the verified Riddle Joker parameters", () =>
        {
            var profiles = Xp3ModernProfile.Catalog.Value.Where(p => p.Kind == Xp3ModernKind.RiddleCxCrypt).ToArray();
            Require(profiles.Length >= 2 && profiles.All(p => p.Parameters is { Key1: not 0, Key2: not 0 }),
                "A built-in RiddleCxCrypt profile is missing a payload key.");
            var joker = profiles.Single(p => p.Parameters.Titles.Contains("Riddle Joker")).Parameters;
            Require(joker is { Mask: 280, Offset: 271, RandomSeed: 2463534242, StartupTjsNotEncrypted: true,
                    Key1: 0xAAAAAAAA, Key2: 0x55555555 } &&
                joker.NameListKey is [2660206490, 3437206417, 2258490061, 2497682059, 3184993560, 3577860684] &&
                Convert.ToHexString(SHA256.HashData(joker.Table)) == "FE193F70A83E4BF2DEABB7AF6EDFF1EC336D2D1A16F3D96D69213F12D6FBEDAA",
                "The embedded Riddle Joker profile diverged from the verified catalogue.");
        });
        if (Environment.GetEnvironmentVariable("BLUEBOX_TEST_GARBRO_V148") is { Length: > 0 } stock)
            test("TASK-103 Riddle Joker matches the original GARbro v148 fingerprint", () =>
            {
                var parsed = Xp3CxGarbroProfiles.Read(File.ReadAllBytes(stock), default);
                var referenceProfile = parsed.Profiles.OfType<Xp3ModernProfile>().Single(p => p.Parameters.Titles.Contains("Riddle Joker"));
                var embedded = Xp3ModernProfile.Catalog.Value.Single(p => p.Parameters.Titles.Contains("Riddle Joker"));
                Require(referenceProfile.Fingerprint == embedded.Fingerprint, "Riddle Joker parameters differ from GARbro v148.");
            });
        if (Environment.GetEnvironmentVariable("BLUEBOX_TEST_GARBRO2_V148") is { Length: > 0 } reference)
            test("TASK-067 v148 imports each modern XP3 family using the data-only reader", () =>
            {
                var parsed = Xp3CxGarbroProfiles.Read(File.ReadAllBytes(reference), default);
                RequireFamilies(parsed.Profiles);
                int priorFamilies = parsed.Profiles.Count(profile => profile is not Xp3ClassicProfile classic ||
                    classic.Kind is Xp3ClassicKind.XorCrypt or Xp3ClassicKind.HashCrypt or Xp3ClassicKind.HybridCrypt or
                        Xp3ClassicKind.FestivalCrypt);
                Require(parsed.Profiles.OfType<Xp3ModernProfile>().Count() == 37 && priorFamilies == 260 &&
                    parsed.Rejected == 29 && Xp3CxCatalog.MaxExternalProfiles == 1024,
                    "The GARbro2 v148 catalogue lost valid entries or changed its configured limit.");
                var embedded = Xp3CxCatalog.Load(directory).Profiles.OfType<Xp3ModernProfile>().ToArray();
                var imported = parsed.Profiles.OfType<Xp3ModernProfile>().ToArray();
                var expected = embedded.SelectMany(p => p.Parameters.Titles.Select(title => (title, p.Fingerprint)))
                    .ToDictionary(pair => pair.title, pair => pair.Fingerprint, StringComparer.Ordinal);
                Require(embedded.Length == 36 && expected.Count == 37, "Embedded modern title inventory changed.");
                foreach (var profile in imported)
                {
                    var row = profile.Parameters;
                    string title = row.Titles.Single();
                    // Only the legacy GARbro2 entry has zeroes. Compare every other field without changing the import.
                    string fingerprint = title == "Riddle Joker" && row is { Kind: Xp3ModernKind.RiddleCxCrypt, Key1: 0, Key2: 0 }
                        ? Xp3ModernProfile.Create(row with { Key1 = 0xAAAAAAAA, Key2 = 0x55555555 })!.Fingerprint
                        : profile.Fingerprint;
                    Require(expected.Remove(title, out var original) && original == fingerprint,
                        $"Embedded modern profile differs from the reference for {title}.");
                }
                Require(expected.Count == 0, "The import lost a modern title alias.");
                string external = Directory.CreateDirectory(Path.Combine(directory, "external-v148")).FullName;
                File.Copy(reference, Path.Combine(external, "Formats.dat"));
                var merged = Xp3CxCatalog.Load(external);
                var distinct = embedded.Concat(imported).Select(p => p.Fingerprint).ToHashSet(StringComparer.Ordinal);
                var actual = merged.Profiles.OfType<Xp3ModernProfile>().Select(p => p.Fingerprint).ToArray();
                Require(merged.Diagnostics.All(message => !message.Contains("外置配置总量上限", StringComparison.Ordinal)) &&
                    actual.Length == distinct.Count && distinct.SetEquals(actual), "External profiles were truncated or duplicated.");
            });
        if (Environment.GetEnvironmentVariable("BLUEBOX_TEST_TASK067_REAL") is { Length: > 0 } sample)
            RunRealArchives(directory, sample, test);
        if (Environment.GetEnvironmentVariable("BLUEBOX_TEST_RIDDLE_JOKER") is { Length: > 0 } jokerRoot)
            RunRiddleArchives(directory, jokerRoot, test);
    }

    private static void RequireFamilies(IEnumerable<IXp3PayloadProfile> profiles)
    {
        var labels = profiles.Select(profile => profile.Label).ToArray();
        foreach (string name in Families)
            Require(labels.Any(label => label.Contains(name + "（", StringComparison.Ordinal)), "Missing modern XP3 profile family: " + name);
    }

    private static void Require(bool valid, string message)
    {
        if (!valid) throw new InvalidDataException(message);
    }
}
