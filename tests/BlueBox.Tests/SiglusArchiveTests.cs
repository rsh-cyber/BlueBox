using System.Buffers.Binary;
using System.IO;
using System.Text;
using BlueBox.Core;

internal static class SiglusArchiveTests
{
    private static readonly byte[] TestKey = Convert.FromHexString("18dfe13245ba0c28b80977edd59d1991");
    private const string Config = "#GAMENAME = \"Fixture\"\r\n#CHRKOE.CNT = 4\r\n#CHRKOE.001 = \"桜\", 1, \"\", (01)\r\n";

    internal static void Run(Action<string, Action> test)
    {
        test("Siglus container preserves names and stored scene ranges", () =>
        {
            byte[] sample = MinimalScene();
            using var pack = new MemoryStream(MakePack([("prologue", sample), ("第二幕", sample)]));
            Require(SiglusArchive.TryReadSceneDirectory(pack, out var entries, out bool usesKey, out string issue), issue);
            Require(!usesKey && entries.Select(entry => entry.Name).SequenceEqual(["prologue", "第二幕"]), "Unexpected scene directory");
            Require(entries[0] == new SiglusSceneEntry(0, "prologue", 146, 158), "Incorrect packed offset, length or ordinal");
            Require(SiglusArchive.TryReadScenes(pack, [], out var decoded, out issue), issue);
            Require(decoded.Count == 2 && decoded.All(scene => scene.Data.SequenceEqual(sample)), "Compiled scene bytes differ");
        });
        test("Siglus header rejects a truncated or inconsistent scene directory", () =>
        {
            byte[] pack = MakePack([("s1", MinimalScene())]);
            Require(SiglusArchive.TrySceneHeader(pack.AsSpan(0, 92), pack.Length), "Valid 92-byte header rejected");
            Require(!SiglusArchive.TrySceneHeader(pack.AsSpan(0, 91), pack.Length), "Truncated header accepted");
            Put(pack, 64, 2);
            Require(!SiglusArchive.TrySceneHeader(pack.AsSpan(0, 92), pack.Length), "Mismatched header counts accepted");
            Put(pack, 64, 1);
            Put(pack, 84, 2);
            Require(!SiglusArchive.TrySceneHeader(pack.AsSpan(0, 92), pack.Length), "Unrecognized extra-key flag accepted");
            Put(pack, 84, 0);
            Put(pack, 4, 90);
            Put(pack, 8, 1);
            Put(pack, 16, 1);
            Put(pack, 24, 1);
            Require(!SiglusArchive.TrySceneHeader(pack.AsSpan(0, 92), pack.Length), "Include table overlaps the header");
        });
        test("Siglus directory rejects bad names and entry bounds before decryption", () =>
        {
            byte[] sample = MinimalScene();
            Require(!ValidDirectory(MakePack([("same", sample), ("SAME", sample)])), "Duplicate names accepted");
            Require(!ValidDirectory(MakePack([("../escape", sample)])), "Unsafe scene filename accepted");
            Require(!ValidDirectory(MakePack([("CON", sample)])), "Reserved Windows output name accepted");
            byte[] invalidUtf16 = MakePack([("s1", sample)]);
            invalidUtf16[100] = 0x00;
            invalidUtf16[101] = 0xD8;
            Require(!ValidDirectory(invalidUtf16), "Unpaired surrogate accepted");
            byte[] overrun = MakePack([("s1", sample)]);
            Put(overrun, 108, int.MaxValue);
            Require(!ValidDirectory(overrun), "Out-of-file size accepted");
            Put(overrun, 108, 9);
            Require(!ValidDirectory(overrun), "A scene smaller than the shortest complete LZSS packet was accepted");
            byte[] overlap = MakePack([("a", sample), ("b", sample)]);
            Put(overlap, 120, 1);
            Require(!ValidDirectory(overlap), "Overlapping stored entries accepted");
            byte[] overlapNames = MakePack([("ab", sample), ("cd", sample)]);
            Put(overlapNames, 100, 1);
            Require(!ValidDirectory(overlapNames), "Overlapping scene name slots accepted");
        });
        test("Siglus scene extra key requires matching Gameexe and every compiled scene", () =>
        {
            byte[] sample = MinimalScene();
            using var pack = new MemoryStream(MakePack([("encrypted", sample)], TestKey));
            byte[] config = MakeGameexe(Config, TestKey);
            byte[] wrong = TestKey.ToArray();
            wrong[15] ^= 0x20;
            Require(ValidDirectory(pack.ToArray()), "No key should be needed for the directory");
            Require(SiglusArchive.TryReadScenes(pack, config, out var scenes, out var decodedConfig, out string issue, [wrong, TestKey, TestKey.ToArray()]), issue);
            Require(scenes[0].Data.SequenceEqual(sample) && decodedConfig?.Title == "Fixture", "Selected key did not prove both files");
            Require(!SiglusArchive.TryReadScenes(pack, [], out scenes, out issue, [TestKey]) && scenes.Count == 0,
                "A config-free candidate was accepted");
            Require(!SiglusArchive.TryReadScenes(pack, config, out scenes, out issue, [wrong]) && scenes.Count == 0,
                "An incorrect candidate was accepted");
            Require(!SiglusArchive.TryReadScenes(pack, config, out scenes, out issue, []) && scenes.Count == 0,
                "An absent key was treated as known");
            Require(!SiglusArchive.TryReadScenes(pack, MakeGameexe(Config), out scenes, out issue, [TestKey]) && scenes.Count == 0,
                "A config without the extra key proved an encrypted pack");
            using var brokenPack = new MemoryStream(MakePack([("valid", sample), ("corrupt", new byte[149])], TestKey));
            Require(!SiglusArchive.TryReadScenes(brokenPack, config, out scenes, out issue, [TestKey]) && scenes.Count == 0,
                "The key was accepted without proving every compiled scene");
        });
        test("Siglus requires one distinct extra key even when both candidates decode valid bytes", () =>
        {
            // Changing two history distances by four yields the same compiled bytes.
            // The same changed key byte converts the valid Gameexe value '1' to 'q'.
            byte[] packed = Convert.FromHexString("2b000000850000002384001000400050000185003200128600858f008f0100f1038f028f03040f050c0616");
            byte[] alternate = TestKey.ToArray();
            alternate[15] ^= 0x40;
            byte[] archive = MakePack([("a", MinimalScene())], TestKey)[..(110 + packed.Length)];
            Put(archive, 106, packed.Length);
            Encrypt(packed, SceneMask, TestKey).CopyTo(archive, 110);
            using var pack = new MemoryStream(archive);
            byte[] config = MakeGameexe("#A=1", TestKey);
            Require(SiglusArchive.TryReadScenes(pack, config, out var scenes, out var ini, out string issue, [TestKey])
                && ini?.Settings["A"] == "1", issue);
            Require(SiglusArchive.TryReadScenes(pack, config, out var alternative, out ini, out issue, [alternate])
                && ini?.Settings["A"] == "q" && scenes[0].Data.SequenceEqual(alternative[0].Data), issue);
            Require(!SiglusArchive.TryReadScenes(pack, config, out scenes, out ini, out issue, [TestKey, alternate])
                && scenes.Count == 0 && ini is null, "Ambiguous distinct keys were accepted");
        });
        test("Siglus config exposes settings and explicitly documented character slots", () =>
        {
            byte[] bytes = MakeGameexe(Config + "#MWND.000.X = 1\r\n#MWND.000.X = 2\r\n#CHRKOE.009 = \"Out of range\", 1, \"\", (09)\r\n");
            Require(SiglusArchive.TryReadGameexe(bytes, out var ini, out string issue), issue);
            Require(ini?.Title == "Fixture" && ini.Text.StartsWith(Config, StringComparison.Ordinal) && ini.Settings["MWND.000.X"] == "2", "Config text or repeated setting differs");
            Require(ini!.Characters.Count == 1 && ini.Characters[1] == "桜", "Character evidence is missing or invented");
            byte[] conflictingNames = MakeGameexe(Config + "#CHRKOE.001 = \"Conflicting\", 1, \"\", (01)\r\n");
            Require(SiglusArchive.TryReadGameexe(conflictingNames, out ini, out issue) && ini!.Characters.Count == 0, "Conflicting character names supplied evidence");
            byte[] indexSpelling = MakeGameexe(Config + "#CHRKOE.2 = \"梅\", 1, \"\", (02)\r\n");
            Require(SiglusArchive.TryReadGameexe(indexSpelling, out ini, out issue) && ini!.Characters.GetValueOrDefault(2) == "梅",
                "An unpadded character slot was not resolved by index");
            byte[] conflictingIndexSpellings = MakeGameexe(Config + "#CHRKOE.1 = \"Conflicting\", 1, \"\", (01)\r\n");
            Require(SiglusArchive.TryReadGameexe(conflictingIndexSpellings, out ini, out issue) && ini!.Characters.Count == 0,
                "Conflicting aliases of the same character slot supplied evidence");
            byte[] keyed = MakeGameexe(Config, TestKey);
            Require(!SiglusArchive.TryReadGameexe(keyed, out ini, out issue, [TestKey]) && ini is null, "Encrypted config bypassed companion validation");
            using var companion = new MemoryStream(MakePack([("s1", MinimalScene())], TestKey));
            Require(SiglusArchive.TryReadGameexe(keyed, out ini, out issue, [TestKey], companion) && ini?.Title == "Fixture", issue);
        });
        test("Siglus Gameexe rejects malformed UTF-16 and configuration syntax", () =>
        {
            byte[] invalidUnicode = WrapGameexe(LiteralLzss([0x00, 0xd8]), null);
            Require(!SiglusArchive.TryReadGameexe(invalidUnicode, out var config, out _) && config is null, "Invalid UTF-16 decoded");
            Require(!SiglusArchive.TryReadGameexe(MakeGameexe("words only"), out config, out _) && config is null, "Non-assignment decoded as configuration");
            Require(!SiglusArchive.TryReadGameexe(MakeGameexe("#GAMENAME = \"unclosed"), out config, out _) && config is null, "Unterminated string decoded as configuration");
            byte[] reserved = MakeGameexe(Config);
            reserved[0] = 1;
            Require(!SiglusArchive.TryReadGameexe(reserved, out config, out _) && config is null, "Unrecognized Gameexe header accepted");
        });
        test("Siglus LZSS accepts overlapping history and rejects unsupported tails and overruns", () =>
        {
            // The distance-4, length-4 copy repeats UTF-16LE 'AB' in '#NAME=ABAB'.
            byte[] packed = Convert.FromHexString("1d00000014000000ff23004e0041004d00ff45003d0041004200004200");
            byte[] valid = WrapGameexe(packed, null);
            Require(SiglusArchive.TryReadGameexe(valid, out var config, out string issue), issue);
            Require(config?.Settings["NAME"] == "ABAB", "LZSS history was not decoded");
            byte[] fullFlagGroup = [..LiteralLzss(Encoding.Unicode.GetBytes("#AAA=XYZ")), 0x00];
            Put(fullFlagGroup, 0, fullFlagGroup.Length);
            Require(SiglusArchive.TryReadGameexe(WrapGameexe(fullFlagGroup, null), out config, out issue)
                && config?.Settings["AAA"] == "XYZ", "Canonical empty flag group rejected");
            byte[] badDistance = packed.ToArray();
            badDistance[^2] = 3;
            byte[] overrun = packed.ToArray();
            overrun[^2] = 0x4f;
            byte[] badTail = [..packed, 0xFF];
            Put(badTail, 0, badTail.Length);
            foreach (byte[] broken in new[] { badDistance, overrun, packed[..^1], badTail })
            {
                Require(!SiglusArchive.TryReadGameexe(WrapGameexe(broken, null), out config, out _) && config is null,
                    "Invalid LZSS was accepted");
            }
        });
        test("Siglus scene extraction observes cancellation before reading payloads", () =>
        {
            using var source = new MemoryStream(MakePack([("opening", MinimalScene())]));
            try
            {
                _ = SiglusArchive.TryReadScenes(source, [], out _, out _, cancellationToken: new CancellationToken(true));
            }
            catch (OperationCanceledException)
            {
                return;
            }
            throw new InvalidDataException("Canceled extraction completed");
        });
    }

    private static bool ValidDirectory(byte[] bytes)
    {
        using var source = new MemoryStream(bytes);
        return SiglusArchive.TryReadSceneDirectory(source, out _, out _, out _);
    }

    internal static byte[] MinimalScene()
    {
        byte[] bytes = new byte[133];
        Put(bytes, 0, 132);
        Put(bytes, 4, 132);
        Put(bytes, 8, 1);
        Put(bytes, 12, 132);
        Put(bytes, 20, 132);
        for (int field = 28; field < 132; field += 8)
            Put(bytes, field, 133);
        bytes[132] = 0x16;
        return bytes;
    }

    internal static byte[] MakePack((string Name, byte[] Data)[] scenes, byte[]? key = null)
    {
        // Independent literal-only writer using the published 92-byte pack layout.
        byte[][] names = scenes.Select(scene => Encoding.Unicode.GetBytes(scene.Name)).ToArray();
        byte[][] data = scenes.Select(scene => LiteralLzss(scene.Data)).ToArray();
        int namesIndex = 92;
        int namesStart = namesIndex + names.Length * 8;
        int sceneIndex = namesStart + names.Sum(name => name.Length);
        int dataStart = sceneIndex + data.Length * 8;
        byte[] bytes = new byte[dataStart + data.Sum(payload => payload.Length)];
        Put(bytes, 0, 92);
        Put(bytes, 52, namesIndex);
        Put(bytes, 56, names.Length);
        Put(bytes, 60, namesStart);
        Put(bytes, 64, names.Length);
        Put(bytes, 68, sceneIndex);
        Put(bytes, 72, data.Length);
        Put(bytes, 76, dataStart);
        Put(bytes, 80, data.Length);
        Put(bytes, 84, key is null ? 0 : 1);
        int nameEnd = namesStart;
        int dataEnd = dataStart;
        for (int index = 0; index < scenes.Length; index++)
        {
            byte[] name = names[index];
            byte[] payload = data[index];
            Put(bytes, namesIndex + 8 * index, (nameEnd - namesStart) / 2);
            Put(bytes, namesIndex + 8 * index + 4, name.Length / 2);
            name.CopyTo(bytes, nameEnd);
            nameEnd += name.Length;
            Put(bytes, sceneIndex + 8 * index, dataEnd - dataStart);
            Put(bytes, sceneIndex + 8 * index + 4, payload.Length);
            Encrypt(payload, SceneMask, key).CopyTo(bytes, dataEnd);
            dataEnd += payload.Length;
        }
        return bytes;
    }

    internal static byte[] MakeGameexe(string configuration, byte[]? key = null)
        => WrapGameexe(LiteralLzss(Encoding.Unicode.GetBytes(configuration)), key);

    private static byte[] WrapGameexe(byte[] packed, byte[]? key)
    {
        byte[] bytes = new byte[8 + packed.Length];
        Put(bytes, 4, key is null ? 0 : 1);
        Encrypt(packed, GameexeMask, key).CopyTo(bytes, 8);
        return bytes;
    }

    private static byte[] LiteralLzss(byte[] raw)
    {
        byte[] packed = new byte[8 + raw.Length + (raw.Length + 7) / 8];
        Put(packed, 0, packed.Length);
        Put(packed, 4, raw.Length);
        for (int source = 0, dest = 8; source < raw.Length;)
        {
            int count = Math.Min(8, raw.Length - source);
            packed[dest++] = (byte)((1 << count) - 1);
            raw.AsSpan(source, count).CopyTo(packed.AsSpan(dest, count));
            source += count;
            dest += count;
        }
        return packed;
    }

    private static byte[] Encrypt(byte[] bytes, byte[] mask, byte[]? key)
        => bytes.Select((value, index) => (byte)(value ^ mask[index % mask.Length] ^ (key?[index % 16] ?? 0))).ToArray();

    private static void Put(byte[] data, int offset, int value) => BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(offset), value);

    private static void Require(bool condition, string issue)
    {
        if (!condition)
            throw new InvalidDataException(issue);
    }

    // Test constants are taken from the public table independently of the reader.
    private static readonly byte[] SceneMask = Convert.FromHexString(
        "70f8a6b0a1a5284fb52f48fae1e94bdeb74f62958be00380e7cf0f6b9201ebf8a288ce630438d26d8cd28876a792718f4eb68d017988830af9e92cdb67db9114d59a4e79172308960e1d15f9a5a06f5817c8a946da22fffd871242fba9b8676c916764f9d11ee450646ff20bde40e747f103cc2aad7f3421a06426986ced69f4b523086e7d92f6eb93f07a895ef9f87aafe8a948c2ac116b2b33a7400ddc7da75bcfc831d177528d82ac41b873a54f267c0f39da5b374adea4490b7c17a343ae77066473c043a3185a0f9f024c7e8b019f2dae725413ff96ae0b3458cfe30078bee3f561e4877cfc80afc48d463a5dd036bce5607768084fbbabe27807e873bf");

    private static readonly byte[] GameexeMask = Convert.FromHexString(
        "d829b9163d1a76d0879b2d0c7bd1a919229f91736a35b17ed1b5e7e6d5f506d6babff3453ff161dd4c676a6f74ec7a6f26740edb274ca5f10e2d70c4405d4fda9ec5497bbde8dfeecaf492dee47610dd2a52dc734e548c303d9ab29bb8932955fa7ac9da1097e5b62302dd384c9b1f9ad549e9340f282d1b52395c368956a79614be2ec53e085f47a9df889fd4cc691f309fe7cd8045f3e72a1d16b2f154c86c2b0dd465f7e336d4a53bd1794c54f02ab4b256452eab7b88c5fa74ad03b89ed5f56fdcfa444931f68332ffc2b1e9e1983d6f310dacb108839d0d10d141f900ba1acf1371e486212f2365c345a0c392489deadd312ce9e21022aae1ad2cc42d7f");
}
