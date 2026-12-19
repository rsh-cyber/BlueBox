using System.Buffers.Binary;
using System.IO;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using BlueBox.Core;
using BlueBox.Core.Workflows;

namespace BlueBox.Tests;

internal static class Task071MusicaTests
{
    private const string MovieMember = "ending.mpg";
    private const string VoiceMember = "sk/sk4086.ogg";
    private const byte Mask = 0x5a;
    private const byte Rotation = 43;
    private static readonly Encoding Japanese = DataJson.Japanese;
    private static readonly StringComparer Names = StringComparer.OrdinalIgnoreCase;
    private static readonly MethodInfo Feistel = typeof(ArchiveBlowfish).GetMethod("Feistel", BindingFlags.Instance | BindingFlags.NonPublic)!;

    internal static void Run(string root, Action<string, Action> test)
    {
        string work = Directory.CreateDirectory(Path.Combine(root, "task071-musica")).FullName;
        test("TASK-071 numbered PAZ movie validates its index and streams a split member above 256 MiB", () => LargeMovie(work));
        test("TASK-071 numbered Mashiro clear directory requires decrypted MPEG headers for all entries", () => ClearDirectoryMovie(work));
        test("TASK-071 CP932 Musica dialogue binds the voice bank and cites stage, CG, portrait and animation images", () => Scenario(work));
        test("TASK-071 installed-game noise filtering requires a readable package and a static web directory", () => Noise(work));

        if (Environment.GetEnvironmentVariable("BLUEBOX_TEST_TASK071_MASHIRO") is { Length: > 0 } sample)
            test("TASK-071 retail Mashiro PAZ scan, script evidence and MP4 export", () => Retail(work, sample));
    }

    private static void LargeMovie(string work)
    {
        string source = Directory.CreateDirectory(Path.Combine(work, "large-movie")).FullName;
        string archive = Path.Combine(source, "mov1.dat");
        string copied = Path.Combine(source, "verified-output.mpg");
        const int length = 256 * 1024 * 1024 + 65;
        const int firstVolume = 128 * 1024 + 3;
        byte[] table = Enumerable.Range(0, 256).Select(value => unchecked((byte)(value + Rotation))).ToArray();
        byte[] header = Header("mov", table, [(MovieMember, length, length + 3)], Mask);
        try
        {
            using (var output = File.Create(archive))
            {
                output.Write(header);
                output.SetLength(header.Length + firstVolume);
                output.Position = header.Length;
                output.WriteByte(0x65);
                output.Position = output.Length - 1;
                output.WriteByte(0x91);
            }
            using (var next = File.Create(archive + "A"))
            {
                next.SetLength(length + 3 - firstVolume);
                next.WriteByte(0x07);
                next.Position = next.Length - 4;
                next.WriteByte(0xe1);
            }

            var candidate = Scan(source);
            Require(candidate.PackageReaders.TryGetValue(archive, out string? reader) && reader == "PAZ" &&
                candidate.PackageCoverage.Any(row => row.Source == "mov1.dat" && row.DirectoryEntries == 1),
                "The numeric movie stem did not identify the PAZ profile and member.");
            var slice = CatalogArchives.Read(archive, "PAZ", default, null, source).Single();
            Require(slice.Decoded is null && slice.OpenPayload is not null && slice.Length == length && slice.Regions?.Count == 2,
                "The large movie was not exposed as a bounded stream across two source regions.");
            string digest = SafeFiles.CopyPayload(slice.OpenPayload!, slice.Length, copied, default);
            using var expected = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var block = new byte[128 * 1024];
            block.AsSpan().Fill(UndoMovie(0));
            (int Offset, byte Value)[] changed = [(0, 0x65), (firstVolume - 1, 0x91), (firstVolume, 0x07), (length - 1, 0xe1)];
            for (int pos = 0; pos < length; pos += block.Length)
            {
                var portion = block.AsSpan(0, Math.Min(length - pos, block.Length));
                foreach (var (at, value) in changed)
                    if (at >= pos && at - pos < portion.Length) portion[at - pos] = UndoMovie(value);
                expected.AppendData(portion);
                portion.Fill(UndoMovie(0));
            }
            Require(new FileInfo(copied).Length == length && digest == Convert.ToHexString(expected.GetHashAndReset()),
                "Movie bytes, global cipher phase, or padding changed across the volume boundary.");

            string badArchive = Path.Combine(source, "mov2.dat");
            byte[] badHeader = header.ToArray();
            badHeader[^1] ^= 0x53;
            using (var bad = File.Create(badArchive))
            {
                bad.Write(badHeader);
                bad.SetLength(badHeader.Length + 1);
            }
            Require(!Scan(source).PackageReaders.ContainsKey(badArchive), "A numbered archive with an invalid PAZ directory passed the probe.");
        }
        finally { Directory.Delete(source, recursive: true); }
    }

    private static byte UndoMovie(byte value) => unchecked((byte)((value ^ Mask) - Rotation));

    private static void ClearDirectoryMovie(string work)
    {
        string source = Directory.CreateDirectory(Path.Combine(work, "clear-index-movie")).FullName;
        byte[] open = Convert.FromHexString("9EE6DE5A2BC742F349524EEEC18F93355254A87205728024E53343F2235B257D");
        byte[] second = Convert.FromHexString("9DB253A53447AA2CD0947329889013CCFEF9EDB13AE1088C73381DD919126791");
        byte[] clear = Convert.FromHexString("000001BA21000100018169DB000001BB000C8169DB04E1FFE0E931C0C0200000");
        byte[] header = Header("mov", new byte[256], [("opening.mpg", 32, 32), ("second.mpg", 32, 32)], 0, clearMovieIndex: true);
        string valid = Path.Combine(source, "mov1.dat");
        string invalid = Path.Combine(source, "mov2.dat");
        File.WriteAllBytes(valid, [.. header, .. open, .. second]);
        second[4] ^= 0xff;
        File.WriteAllBytes(invalid, [.. header, .. open, .. second]);
        var scan = new GameScanner().ScanDetails(source, null, default);
        Require(scan.Findings.Any(finding => finding.File.Path == valid && finding.Format == "PAZ" && finding.Entries == 2 && finding.NativeReadable) &&
            !scan.Findings.Any(finding => finding.File.Path == invalid && finding.Format == "PAZ" && finding.NativeReadable),
            "The clear-directory reader did not require the Mashiro profile to validate each movie header.");
        var members = CatalogArchives.Read(valid, "PAZ", default, null, source).ToArray();
        Require(members.Length == 2, "The clear directory lost one of its members.");
        foreach (var slice in members)
        {
            Require(slice.OpenPayload != null && slice.Decoded == null, "The movie payload was not streamed.");
            using var payload = slice.OpenPayload!();
            byte[] decoded = new byte[slice.Length];
            payload.ReadExactly(decoded);
            Require(decoded.SequenceEqual(clear) && payload.ReadByte() == -1, "Clear directory mode changed the RC4 movie bytes.");
        }
    }

    private static void Scenario(string work)
    {
        string source = Directory.CreateDirectory(Path.Combine(work, "scenario")).FullName;
        string output = Path.Combine(work, "scenario-output");
        const string voiced = "待って。\\nすぐ行く。\t続き";
        string script = ".stage\t* bg01.png 0 0\r\n" +
            ".stage\t* event01.png 0 0\r\n" +
            ".stage\tunknown menu_button.png 0 0\r\n" +
            ".char load 15 sk\\uniform\\pose.png\r\n" +
            ".animation load 10 anim\\bg\\street\r\n" +
            ".animation load 14 anim\\char\\blink\r\n" +
            ".animation load 5 anim\\title01\r\n" +
            ".playVoice sk\\ambience.ogg\r\n" +
            $".message\t123\tsk\\sk4086.ogg\t桜乃\t{voiced}\r\n" +
            ".message\t133\t\t\t道が続く。\n" +
            ".message\t143\tsk\\absent.ogg\t桜乃\tどうしたの？\r\n" +
            ".select 帰る:leave 待つ:stay\r\n.end";
        var png = PgdPng.Encode(new PgdRaster { Width = 1, Height = 1, Bgra = [41, 2, 3, 255] });
        var ogg = Task034IntakeTests.Opus();
        const string malformed = ".message\t900\tsk\\sk4086.ogg\t桜乃\tこの行は確定しない。\r\n" +
            ".message\t901\tsk\\sk4086.ogg\t桜乃\tテキスト\0混在";
        WritePackage(source, "scr.dat", ("story.sc", Japanese.GetBytes(script)), ("broken.sc", Japanese.GetBytes(malformed)));
        WritePackage(source, "voice.dat", (VoiceMember, ogg), ("sk/ambience.ogg", ogg));
        WritePackage(source, "se.dat", (VoiceMember, ogg));
        WritePackage(source, "bg.dat", ("bg01.png", png), ("event01.png", png));
        WritePackage(source, "st.dat", ("sk/uniform/pose.png", png), ("anim/bg/street/01.png", png), ("anim/bg/street/02.png", png),
            ("anim/char/blink/01.png", png));
        WritePackage(source, "sys.dat", ("anim/title01/01.png", png), ("menu_button.png", png));

        var result = Extract(Scan(source), output);
        var project = result.Project;
        var scriptAsset = project.Assets.Single(asset => asset.Name == "story.sc");
        var voice = project.Assets.Single(asset => asset.Package == "voice.dat" && asset.Name == VoiceMember);
        var named = project.Lines.Single(line => line.TextId == 123);
        int offset = Japanese.GetByteCount(script.AsSpan(0, script.IndexOf(".message", StringComparison.Ordinal)));
        Require(scriptAsset.Kind == "script" && result.Text.ParsedScripts == 1 && result.Text.FailedScripts == 1 &&
            result.Text.NamedLines == 2 && result.Text.VoiceBindings == 1 && project.Lines.Count == 5 &&
            named.Original == "待って。\nすぐ行く。\t続き" && named.Speaker == "桜乃" && named.SourceScript == scriptAsset.Id &&
            named.ScriptOffset == offset && named.VoiceCall?.ByteOffset == offset && named.VoiceCall.Reference == VoiceMember &&
            named.VoiceStatus == "script-path" && named.VoicePaths.Single() == voice.RawPath,
            "Musica text, byte provenance, exact voice-bank selection, or CP932 fields were lost.");
        Require(project.Lines.Any(line => line.Kind == "narration" && line.Speaker.Length == 0 && line.VoicePaths.Count == 0) &&
            project.Lines.Any(line => line.TextId == 143 && line.VoiceStatus == "missing-reference") &&
            project.Lines.Where(line => line.Kind == "choice").Select(line => line.Original).SequenceEqual(["帰る", "待つ"]),
            "The parser did not preserve narration and choices or attributed an absent voice path.");

        void Image(string name, string category, string command)
        {
            var asset = project.Assets.Single(item => item.Name == name);
            Require(asset.BrowseCategory == category && project.Document.ScriptResourceUses!.Any(use =>
                use.AssetId == asset.Id && use.ScriptId == scriptAsset.Id && use.Category == category && use.Operation == command),
                "Missing image classification evidence for " + name);
        }

        Image("bg01.png", "背景", ".stage");
        Image("event01.png", "CG", ".stage");
        Image("sk/uniform/pose.png", "立绘", ".char load");
        Image("anim/bg/street/01.png", "背景", ".animation load");
        Image("anim/bg/street/02.png", "背景", ".animation load");
        Image("anim/char/blink/01.png", "立绘", ".animation load");
        Image("anim/title01/01.png", "界面", ".animation load");
        Require(project.Assets.Single(asset => asset.Name == "menu_button.png").BrowseCategory == "界面" &&
            project.Document.ScriptResourceUses!.All(use => use.ScriptId == scriptAsset.Id && use.Reference != "menu_button.png") &&
            result.Organization?.ConfirmedVoice == 1 && ProjectRepository.Open(output).Lines.Single(line => line.TextId == 123).VoicePaths.Count == 1,
            "PAZ system image classification or the persisted voice binding was lost.");
    }

    private static void Noise(string work)
    {
        string packaged = Directory.CreateDirectory(Path.Combine(work, "online-promo")).FullName;
        string onlyWeb = Directory.CreateDirectory(Path.Combine(work, "only-web")).FullName;
        string mixed = Directory.CreateDirectory(Path.Combine(work, "online-game-data")).FullName;
        var picture = PgdPng.Encode(new PgdRaster { Width = 1, Height = 1, Bgra = [8, 2, 3, 255] });
        foreach (string root in new[] { packaged, onlyWeb, mixed })
        {
            Directory.CreateDirectory(Path.Combine(root, "online", "img"));
            File.WriteAllBytes(Path.Combine(root, "unins000.exe"), "MZ"u8.ToArray());
            File.WriteAllBytes(Path.Combine(root, "uninstall-game.exe"), "MZ"u8.ToArray());
            File.WriteAllText(Path.Combine(root, "online", "index.html"), "<!doctype html><title>Game Guide</title>");
            File.WriteAllText(Path.Combine(root, "online", "style.css"), "body { color: black; }");
            File.WriteAllBytes(Path.Combine(root, "online", "img", "button.png"), picture);
        }
        var scenario = ("story.sc", Japanese.GetBytes(".message\t1\t\t\t秋の始まり。\r\n.end"));
        WritePackage(packaged, "scr.dat", scenario);
        WritePackage(mixed, "scr.dat", scenario);
        WritePackage(Path.Combine(mixed, "online"), "bg.dat", ("level.png", picture));

        ScanInventory Inspect(string path) => new GameScanner().ScanDetails(path, null, default);
        bool Has(ScanInventory report, string name) => report.Files.Any(file => Names.Equals(file.Name, name));
        var a = Inspect(packaged);
        var b = Inspect(onlyWeb);
        var c = Inspect(mixed);
        Require(b.Files.Single(file => file.Name == "unins000.exe").PeripheralKind == "卸载程序" &&
            b.Files.Single(file => file.Name == "button.png").PeripheralKind == "静态网页目录资源" &&
            c.Files.Single(file => file.Name == "button.png").PeripheralKind == null,
            "静态网页的判据或外围文件的记录丢失。");
        Require(!Has(a, "unins000.exe") && !Has(a, "button.png") && Has(a, "uninstall-game.exe") &&
            Has(b, "unins000.exe") && Has(b, "button.png") &&
            !Has(c, "unins000.exe") && Has(c, "button.png") && Has(c, "bg.dat"),
            "The scan removed unrelated game files or retained verified setup and promotion noise.");
    }

    private static void Retail(string work, string source)
    {
        string output = Path.Combine(work, "retail");
        try
        {
            var candidate = Scan(source);
            Require(candidate.PackageCoverage.Any(row => row is { Source: "mov.dat", Format: "PAZ", DirectoryEntries: 5 }) &&
                candidate.PackageCoverage.Any(row => row is { Source: "mov1.dat", Format: "PAZ", DirectoryEntries: > 0 }) &&
                candidate.PackageCoverage.All(row => !Names.Equals(row.Source, "unins000.exe") &&
                    !row.Source.Replace('\\', '/').StartsWith("online/", StringComparison.OrdinalIgnoreCase)),
                "Retail Mashiro scan missed a movie PAZ or included setup and promotion files.");
            var result = Extract(candidate, output);
            var project = result.Project;
            var movies = project.Assets.Where(asset => asset.Package is "mov.dat" or "mov1.dat").ToArray();
            int named = project.Lines.Count(line => line.Speaker.Length != 0);
            int voices = project.Lines.Count(line => line.VoiceStatus == "script-path" && line.VoicePaths.Count == 1);
            int speakers = project.Lines.Where(line => line.Speaker.Length > 0).Select(line => line.Speaker).Distinct().Count();
            int declaredLines = project.Lines.Count(line => line.Kind is "dialogue" or "narration");
            var imageUses = (project.Document.ScriptResourceUses ?? []).Where(use => use.Category is "背景" or "CG" or "立绘" or "界面").ToArray();
            int linkedImages = imageUses.Select(use => use.AssetId).Distinct().Count();
            int rejected = project.Document.PackageCoverage.Sum(row => row.RejectedEntries);
            int otherImages = project.Assets.Count(asset => asset.Kind == "image" && asset.BrowseCategory == "其他图像");
            Console.WriteLine($"  Mashiro PAZ: {project.Assets.Count} assets, {movies.Length} movies/{result.Organization?.VideoMp4} MP4, " +
                $"{result.Text.ParsedScripts}/{result.Text.ScriptFiles} scripts, {project.Lines.Count} lines ({declaredLines} messages), " +
                $"{named} named/{speakers} speakers, {voices} voice bindings/{result.Organization?.ConfirmedVoice} confirmed, " +
                $"{linkedImages} images cited/{otherImages} unclassified, {rejected} rejects.");
            Console.WriteLine("  Mashiro image references: " + string.Join(", ", imageUses.GroupBy(use => (use.Operation, use.Category))
                .Select(group => $"{group.Key.Operation} {group.Key.Category}={group.Select(use => use.AssetId).Distinct().Count()}")));
            foreach (var movie in movies.Where(asset => !asset.CanPreview || asset.VideoMp4.Length == 0))
                Console.WriteLine($"  {movie.Package}/{movie.Name}: {movie.Error} {movie.VideoIssue}");

            var retailMovies = movies.Where(asset => asset.Package == "mov.dat").ToArray();
            var patchMovies = movies.Where(asset => asset.Package == "mov1.dat").ToArray();
            Require(retailMovies.Length == 5 && patchMovies.Length > 0 &&
                retailMovies.Single(asset => asset.Name == "Mashiro_ED.mpg").DecodedSize == 286646276 &&
                retailMovies.All(asset => asset.Kind == "video" && asset.Error.Length == 0 && asset.CanPreview && asset.VideoMp4.Length > 0) &&
                patchMovies.All(asset => asset.Kind == "video" && asset.Error.Length == 0 && asset.DecodedSize > 65536 &&
                    HasMpegHeadersAcrossBlock(Path.Combine(output, asset.RawPath)) &&
                    (asset.VideoMp4.Length > 0 && asset.CanPreview || asset.VideoIssue.Length > 0)) &&
                rejected == 0 &&
                project.Document.PackageCoverage.Where(row => row.Format == "PAZ").All(row => row.Unexported == 0),
                "A retail PAZ entry or verified MP4 was missing.");
            Require(project.Assets.All(asset => !Names.Equals(asset.Package, "unins000.exe") &&
                    !asset.Package.Replace('\\', '/').StartsWith("online/", StringComparison.OrdinalIgnoreCase)),
                "Retail promotion or uninstall files entered the project.");
            Require(result.Text.ParsedScripts == 29 && result.Text.ScriptFiles == 29 && result.Text.FailedScripts == 0 &&
                declaredLines == 57544 && named == 36261 && speakers > 0 && voices > 22000 &&
                result.Organization?.ConfirmedVoice > 22000 && linkedImages > 1000 && otherImages < 100 &&
                imageUses.Any(use => use.Operation == ".stage" && use.Category == "背景") &&
                imageUses.Any(use => use.Operation == ".stage" && use.Category == "CG") &&
                imageUses.Any(use => use.Operation == ".char load" && use.Category == "立绘") &&
                imageUses.Any(use => use.Operation == ".animation load" && use.Category == "背景") &&
                project.Assets.Count(asset => asset.Package == "scr.dat" && asset.Kind == "script") == 29 &&
                project.Lines.Any(line => line.VoiceCall?.Reference == VoiceMember && line.VoicePaths.Count == 1),
                "Retail script, named dialogue, voice, or image coverage dropped below the PAZ source audit.");
        }
        finally { if (Directory.Exists(output)) Directory.Delete(output, recursive: true); }
    }

    private static GameCandidate Scan(string source) => new GameScanner().Scan(source).Candidates.Single(game =>
        game.CanExtract && game.PackageReaders.Values.Contains("PAZ"));

    private static ProjectExtractionResult Extract(GameCandidate candidate, string output) =>
        Task.Run(() => ProjectWorkflow.ExtractAsync(candidate, output, autoCompose: false, enableSemantic: false))
            .GetAwaiter().GetResult();

    private static bool HasMpegHeadersAcrossBlock(string path)
    {
        if (!File.Exists(path)) return false;
        using var input = File.OpenRead(path);
        if (input.Length < 65536 + 16) return false;
        ReadOnlySpan<byte> packStart = [0, 0, 1, 0xBA];
        Span<byte> head = stackalloc byte[16];
        input.ReadExactly(head);
        if (!head.StartsWith(packStart)) return false;
        input.Position = 65536;
        input.ReadExactly(head);
        return head.StartsWith(packStart);
    }

    private static void WritePackage(string root, string file, params (string Name, byte[] Data)[] members)
    {
        string bank = Path.GetFileNameWithoutExtension(file);
        using var output = File.Create(Path.Combine(root, file));
        output.Write(Header(bank, null, members.Select(member => (member.Name, member.Data.Length, Align(member.Data.Length))).ToArray(), Mask));
        foreach (var member in members)
        {
            var padded = new byte[Align(member.Data.Length)];
            member.Data.CopyTo(padded, 0);
            Encrypt(padded, Key(bank, "Data"));
            ApplyMask(padded, Mask);
            output.Write(padded);
        }
    }

    private static byte[] Header(string bank, byte[]? table, (string Name, int Length, int Aligned)[] members, byte mask, bool clearMovieIndex = false)
    {
        int length = Align(sizeof(int) + (table?.Length ?? 0) + members.Sum(member => Japanese.GetByteCount(member.Name) + 25));
        int marker = clearMovieIndex ? 32 : 0;
        using var output = new MemoryStream(marker + length + 4);
        using var writer = new BinaryWriter(output);
        if (clearMovieIndex)
        {
            writer.Write("mashiroiro\0"u8);
            output.Position = marker;
        }
        writer.Write((uint)length ^ ((uint)mask * 0x01010101u));
        writer.Write(members.Length);
        if (table != null) writer.Write(table);
        long offset = marker + length + 4L;
        foreach (var member in members)
        {
            writer.Write(Japanese.GetBytes(member.Name));
            writer.Write((byte)0);
            writer.Write(offset);
            writer.Write(member.Length);
            writer.Write(member.Length);
            writer.Write(member.Aligned);
            writer.Write(0);
            offset += member.Aligned;
        }
        output.SetLength(marker + length + 4L);
        byte[] header = output.ToArray();
        if (!clearMovieIndex)
        {
            Encrypt(header.AsSpan(4), Key(bank, "Index"));
            ApplyMask(header.AsSpan(4), mask);
        }
        return header;
    }

    private static void Encrypt(Span<byte> data, byte[] key)
    {
        var cipher = new ArchiveBlowfish(key);
        var encrypt = Feistel.CreateDelegate<Func<uint, uint, int, int, (uint Left, uint Right)>>(cipher);
        for (int i = 0; i < data.Length; i += 8)
        {
            var block = data.Slice(i, 8);
            var (left, right) = encrypt(BinaryPrimitives.ReadUInt32LittleEndian(block), BinaryPrimitives.ReadUInt32LittleEndian(block[4..]), 0, 1);
            BinaryPrimitives.WriteUInt32LittleEndian(block, left);
            BinaryPrimitives.WriteUInt32LittleEndian(block[4..], right);
        }
    }

    private static void ApplyMask(Span<byte> bytes, byte mask)
    {
        for (int i = 0; i < bytes.Length; i++) bytes[i] ^= mask;
    }

    private static byte[] Key(string bank, string field)
    {
        using var stream = typeof(LegacyArchives).Assembly.GetManifestResourceStream("BlueBox.MusicaPazProfiles")!;
        using var profiles = JsonDocument.Parse(stream);
        var known = profiles.RootElement.EnumerateArray().Single(profile => profile.GetProperty("Title").GetString() == "Haru no Ashioto");
        return known.GetProperty("Keys").GetProperty(bank).GetProperty(field).GetBytesFromBase64();
    }

    private static int Align(int length) => (length + 7) & ~7;

    private static void Require(bool ok, string message)
    {
        if (!ok) throw new InvalidOperationException(message);
    }
}
