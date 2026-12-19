using System.IO;
using System.Text;
using BlueBox.Core;
using static Task029CliTests;
using static BlueBox.Core.Xp3HxNameResolver;

internal static class TopicCExtractNamesTests
{
    internal static void Run(string root, Action<string, Action> test)
    {
        const string domain = "94D4A97C61498621";
        const string startup = "D9FB4859A254D7B9EDA6621CFBE7DFD9D428082090CA08E32A9314E7116548E9";
        var id = new CoHxMemberIdentity("edition", "packs/demo.xp3", new string('A', 64), 17,
            "倁", 0, 17, domain, startup, "F123FEDC");
        var resolver = new Xp3HxNameResolver();

        test("TASK-084 SipHash-2-4 little-endian reference vectors and Hx domains", () =>
        {
            byte[] key = Enumerable.Range(0, 16).Select(x => (byte)x).ToArray();
            Require(SipHash24([], key) == "310E0EDD47DB6F72" &&
                SipHash24(key.AsSpan(0, 15), key) == "E545BE4961CA29A1" &&
                DomainHash("", "") == "D70077739D4B921E" && DomainHash("", "xp3hnp") == domain,
                "SipHash reference bytes differ.");
        });
        test("TASK-084 BLAKE2s-256 keyed, unkeyed, empty, full and split block vectors", () =>
        {
            byte[] sequence = Enumerable.Range(0, 65).Select(x => (byte)x).ToArray();
            Check([], [], "69217A3079908094E11121D042354A7C1F55B6482CA1A51E1B250DFD1ED0EEF9");
            Check("abc"u8, [], "508C5E8C327C14E2E1A72BA34EEB452F37458B209ED63A294D999B4C86675982");
            Check([], sequence[..32], "48A8997DA407876B3D79C0D92325AD3B89CBB754D86AB71AEE047AD345FD2C49");
            Check(sequence[..64], [], "56F34E8B96557E90C1F24B52D0C89D51086ACF1B00F634CF1DDE9233B8EAAA3E");
            Check(sequence, [], "1B53EE94AAF34E4B159D48DE352C7F0661D0A40EDFF95A0B1639B4090E974472");

            static void Check(ReadOnlySpan<byte> input, ReadOnlySpan<byte> key, string expected)
            {
                Span<byte> digest = stackalloc byte[32];
                KirikiriBlake2s.Hash(input, key, digest);
                Require(Convert.ToHexString(digest) == expected, $"BLAKE2s failed, data={input.Length}, key={key.Length}.");
            }
        });
        test("TASK-084 candidate names require both hashes under the same salt", () =>
        {
            const string plain = "6C188406C7226348C717E0F8C6E424BB81BF5429A6591089C1BD044B8FA0567C";
            Require(FileHash("STARTUP.TJS", "xp3hnp") == startup && FileHash("Startup.tjs", "") == plain &&
                resolver.ProbeFiles(startup).SequenceEqual(["startup.tjs"]) &&
                resolver.Resolve(id, true, "TJS") is { NameSource: "candidate-hash", RelativePath: "startup.tjs" } &&
                resolver.Resolve(id with { DomainHash = "D70077739D4B921E", FileHash = plain }, true, "TJS")
                    is { NameSource: "candidate-hash", RelativePath: "startup.tjs" } &&
                resolver.Resolve(id with { FileHash = plain }, true, "TJS").NameSource == "anonymous" &&
                resolver.Resolve(id with { DomainHash = "" }, true, "TJS").NameSource == "anonymous",
                "Salt, case or domain checks failed.");
        });
        test("TASK-084 custom keyed candidates respect UTF-16LE and domain paths", () =>
        {
            byte[] key = Enumerable.Range(0, 32).Select(x => (byte)x).ToArray();
            var custom = new Xp3HxNameResolver(candidateNames: [@"Script\会話.KS"], key: key, extra: "Extra");
            var sample = id with { DomainHash = DomainHash("script", "Extra", key), FileHash = FileHash("会話.ks", "Extra", key) };
            Require(custom.Resolve(sample, true, "UTF-8") is { NameSource: "candidate-hash", RelativePath: "script/会話.ks" }
                && resolver.Resolve(sample, true, "UTF-8").NameSource == "anonymous", "Unexpected keyed candidate result.");
        });
        test("TASK-084 explicit HxNames.lst joins directory and file, rejects conflicting or unsafe hints", () =>
        {
            string folder = Directory.CreateDirectory(Path.Combine(root, "hx-names-lookup")).FullName;
            string list = Path.Combine(folder, "HxNames.lst");
            string dir = $"{domain}:Scenes\\Chapter1/", file = $"{startup}:Intro.tjs";
            File.WriteAllLines(list, [file, dir, file]);
            Require(new Xp3HxNameResolver(folder).Resolve(id, true, "TJS") is
                { NameSource: "hx-names", RelativePath: "Scenes/Chapter1/Intro.tjs" } &&
                resolver.Resolve(id, true, "TJS").NameSource == "candidate-hash", "Name list was ignored or leaked.");
            File.WriteAllLines(list, [$"{domain}:", file]);
            Require(new Xp3HxNameResolver(folder).Resolve(id, true, "TJS").RelativePath == "Intro.tjs",
                "An explicit root was not accepted.");
            foreach (string row in new[] { $"{domain}:other", $"{startup.ToLowerInvariant()}:Other.tjs",
                $"{startup}:../outside", $"{domain}:CON", $"{startup}:LPT1.foo" })
            {
                File.WriteAllLines(list, [dir, file, row, dir, file]);
                Require(new Xp3HxNameResolver(folder).Resolve(id, true, "PSB") is
                    { NameSource: "anonymous", RelativePath: "demo/000017_D9FB4859.psb", Reason: "unsafe-or-conflicting-hx-name" },
                    "An unsafe or conflicting lookup was lost.");
            }
        });
        test("TASK-084 Windows paths, device names, anonymous Adler fallback and plain names", () =>
        {
            var plain = id with { FileHash = "", DomainHash = "", StoredName = @"ui\菜单.wav" };
            Require(resolver.Resolve(plain, false, "WAV") is { NameSource: "outer-plain", RelativePath: "ui/菜单.wav" },
                "Plain name did not survive normalization.");
            foreach (string path in new[] { "", @"..\move", @"a\..\b", ".", "/root", @"\\host\file", "C:bad",
                "AUX", "nul.txt", "COM9.exe", "sub/LPT1", "z/prn.img", "CON .txt", "LPT²", "file:alt", "a//b",
                "x\0y", "bad\ud800", "sub/a*", "a?b", "a|b", "a<b", "a>b", "a\"b", "trail.", "trail ", new string('x', 256) })
            {
                Require(!IsSafePath(path) && resolver.Resolve(plain with { StoredName = path }, false, "unknown")
                    is { NameSource: "anonymous", Reason: "unsafe-name", RelativePath: "demo/000017_F123FEDC.bin" },
                    "Unsafe path was accepted.");
            }
        });
        test("TASK-084 case-insensitive duplicate and repeated disambiguation preserve original resolution", () =>
        {
            var occupied = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "SCRIPTS/INTRO.TJS" };
            var name = new Xp3HxName("scripts/Intro.tjs", "hx-names");
            var unique = resolver.Disambiguate(id, name, occupied.Contains);
            Require(unique is { Collision: true, RelativePath: "scripts/Intro__idx17_D9FB4859.tjs",
                OriginalResolvedPath: "scripts/Intro.tjs" }, "Missing collision evidence.");
            occupied.Add(unique.RelativePath);
            Require(resolver.Disambiguate(id, name, occupied.Contains).RelativePath == "scripts/Intro__idx17_D9FB4859_1.tjs",
                "Repeated collision would overwrite a file.");
            string large = new string('x', 251) + ".txt";
            var cut = resolver.Disambiguate(id, new(large, "outer-plain"), x => x == large);
            Require(cut.RelativePath.Length == 255 && IsSafePath(cut.RelativePath), "Collision suffix exceeded NTFS length.");
        });
        test("TASK-084 verified signatures determine anonymous extensions and ignore bytes past 64", () =>
        {
            (byte[] Bytes, string Name, string Extension)[] samples =
            [
                ([0x89, .. "PNG\r\n\x1A\n"u8], "PNG", "png"), ("RIFF1234WEBP"u8.ToArray(), "WebP", "webp"),
                ("TLG5.0"u8.ToArray(), "TLG", "tlg"), ("PSB\0"u8.ToArray(), "PSB", "psb"),
                ("PIMG"u8.ToArray(), "PIMG", "pimg"), ("OggS"u8.ToArray(), "OGG", "ogg"),
                ("RIFF1234WAVE"u8.ToArray(), "WAV", "wav"),
                (Convert.FromHexString("3026B2758E66CF11A6D900AA0062CE6C"), "WMV", "wmv"),
                ([0, 0, 1, 0xba], "MPG", "mpg"), ([0, 0, 0, 24, .. "ftypisom"u8], "MP4", "mp4"),
                ("TJS2100\0"u8.ToArray(), "TJS", "tjs"), ("mdf\0"u8.ToArray(), "MDF", "mdf"),
                ([255, 216, 255], "JPEG", "jpg"), ("劇本"u8.ToArray(), "UTF-8", "txt"),
                ([255, 254, 65, 0], "UTF-16LE", "txt"), ([254, 255, 0, 65], "UTF-16BE", "txt"),
                (Encoding.Unicode.GetBytes("imagediffmap"), "UTF-16LE", "txt"),
                ([254, 254, 2, 255, 254], "KirikiriText", "txt"), (new byte[64], "unknown", "bin"),
                ([.. Encoding.UTF8.GetBytes(new string('x', 63) + "劇"), 0xff], "UTF-8", "txt")
            ];
            foreach (var sample in samples)
            {
                string magic = Magic(sample.Bytes);
                var name = resolver.Resolve(id with { DomainHash = "" }, true, magic);
                Require(magic == sample.Name && name.RelativePath == "demo/000017_D9FB4859." + sample.Extension,
                    $"Incorrect magic or extension for {sample.Name}.");
            }
        });
    }
}
