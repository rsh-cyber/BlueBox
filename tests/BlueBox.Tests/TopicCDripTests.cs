using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using BlueBox.Core;
using static Task029CliTests;

internal static class TopicCDripTests
{
    private const string Edition = "AD0380CD231849EA961932880E124EFA";
    private const string Component = "FB76AA6682605AE8853686A49A4ACD528A77916C22B17B7BDDE9BC20B36F734C";

    // These synthetic lanes reduce to seed XOR lane number. The inner frame overflows and overwrites its own saved value.
    internal static byte[] CreateJson() => JsonSerializer.SerializeToUtf8Bytes(new
    {
        version = 1,
        holder_words = new uint[] { 0, 0, 0xA5C30670, 0x51938178, 15, 8 },
        context_u32 = new uint[] { 1, 3, 5, 7 },
        hxv4_key = Bytes(0, 32),
        hxv4_nonce0 = Bytes(32, 24),
        hxv4_nonce1 = Bytes(56, 24),
        lanes = Enumerable.Range(0, 128).Select(index => new
        {
            index,
            records = new uint[][]
            {
                [0, 0x17DB0], [0, 0x17E60], [0, 0x17C60], [uint.MaxValue, 0x17DA0], [0, 0x17DE0],
                [0, 0x17E60], [0, 0x51D90], [0, 0x17CB0], [(uint)index, 0x17E80], [0, 0x51D90]
            }
        })
    });

    private static string Bytes(int start, int count) =>
        Convert.ToHexString(Enumerable.Range(start, count).Select(i => (byte)i).ToArray());

    internal static void Run(string root, Action<string, Action> test)
    {
        test("TASK-083 external Drip conversion preserves provenance, content and task binding", () =>
        {
            string folder = Directory.CreateDirectory(Path.Combine(root, "c04-drip")).FullName;
            string source = Path.Combine(folder, "drip_program.json");
            byte[] input = CreateJson();
            File.WriteAllBytes(source, input);
            var profile = Xp3CoCompatProfile.ReadExternal(source, Edition, Component);
            var worker = Xp3CoCompatProfile.Parse(input, Edition, Component, Xp3CoCompatProfile.Worker);
            Require(profile.Source == "external-drip-json" && worker.Source == "isolated-worker-derived" &&
                profile.EditionId == Edition && profile.BootstrapSha256 == Component &&
                profile.JsonSha256 == Convert.ToHexString(SHA256.HashData(input)) && profile.JsonSha256 == worker.JsonSha256 &&
                profile.Key.Length == 32 && profile.Nonce0.Length == 24 && profile.Nonce1.Length == 24 &&
                !profile.Nonce0.SequenceEqual(profile.Nonce1), "Invalid profile identity or key sizes.");
            Require(File.ReadAllBytes(source).SequenceEqual(input) && Directory.EnumerateFileSystemEntries(folder).Single() == source,
                "External profile or folder modified.");
            Require(JsonSerializer.Serialize(profile) == "{}", "Profile secrets exposed by default serialization.");
            Reject(() => Xp3CoCompatProfile.Parse(input, "invalid", Component, Xp3CoCompatProfile.External));
            Reject(() => Xp3CoCompatProfile.Parse(input, Edition, "invalid", Xp3CoCompatProfile.Worker));
            Reject(() => Xp3CoCompatProfile.Parse(input, Edition, Component, "unknown"));
        });

        test("TASK-083 Drip known answers cover mode, nested frames, prefix, split and boundary bytes", () =>
        {
            const ulong key = 0x55FFC6D391FFFA88UL;
            var profile = Parse(CreateJson());
            // Direct arithmetic for the synthetic lanes gives splits 20 and 23. Mode 1 adds changes at offsets 2 and 33.
            string[] answers =
            [
                "801607807FE9F87F807D510C7F82AEF381818181A4A4A4A4A4A4A4A4A4A4A4A4A4A4A4A4A4A4A4A4A4A4A4A4A4A4A4A4",
                "FD21DE8002DE027FFC03BA0003FC45FFFDFDFDFDFDFDFDDEDEDEDEDEDEDEDEDEDE75DEDEDEDEDEDEDEDEDEDEDEDEDEDE"
            ];
            for (int mode = 0; mode < answers.Length; mode++)
            {
                var answer = Convert.FromHexString(answers[mode]);
                foreach (int length in new[] { 0, 5, 16, 21, 23, 32, answer.Length })
                {
                    byte[] buffer = new byte[length];
                    profile.Transform(buffer, key, mode);
                    Require(buffer.AsSpan().SequenceEqual(answer.AsSpan(0, length)), "Drip independent vector mismatch.");
                    profile.Transform(buffer, key, mode);
                    Require(buffer.All(b => b == 0), "Drip operation not reversible.");
                }
            }
            Reject(() => profile.Transform(new byte[16], key, 2));

            // Each arithmetic lane yields 0x00050005. Equal positions move the second boundary patch from byte 5 to 6.
            uint[][] arithmetic =
            [
                [5, 0x17DA0], [3, 0x17E30], [0, 0x17E60], [2, 0x17E10], [0, 0x17CD0],
                [0, 0x17D10], [0, 0x17D30], [0, 0x17D50], [0, 0x17CF0], [0, 0x17DF0],
                [0, 0x17DD0], [0, 0x17E00], [16, 0x17C50], [0xAAAAAAAA, 0x17D70], [0xFFFB0006, 0x17E50],
                [0, 0x51D90]
            ];
            var other = JsonNode.Parse(CreateJson())!;
            foreach (var lane in other["lanes"]!.AsArray()) lane!["records"] = JsonSerializer.SerializeToNode(arithmetic);
            var bytes = new byte[24];
            Parse(JsonSerializer.SerializeToUtf8Bytes(other)).Transform(bytes, 0, 1);
            Require(Convert.ToHexString(bytes) == "FAFFFAFFFAFFFFFFFAFFFAFFFAFFFAFF0505050505050505",
                "Drip arithmetic, lookup, shuffle or coincident boundary mismatch.");
        });

        test("TASK-083 Drip profile rejects malformed fields, unknown opcodes and invalid frame bounds", () =>
        {
            byte[] input = CreateJson();
            Reject(() => Parse(new byte[Xp3CoCompatProfile.MaxJsonBytes + 1]));
            Reject(() => Parse(Encoding.UTF8.GetBytes("{\"version\":1," + Encoding.UTF8.GetString(input)[1..])));
            Reject(() => Parse([0xFF, 0xFE, 0x5B, 0x5D]));
            Bad(p => p["source"] = "isolated-worker-derived");
            Bad(p => p["holder_words"]!.AsArray().RemoveAt(0));
            Bad(p => p["holder_words"]![0] = 4294967296L);
            Bad(p => p["context_u32"] = new JsonArray());
            Bad(p => p["context_u32"]![0] = -1);
            Bad(p => p["hxv4_key"] = Bytes(0, 31));
            Bad(p => p["hxv4_nonce0"] = new string('Z', 48));
            Bad(p => p.Remove("hxv4_nonce1"));
            Bad(p => p["lanes"]!.AsArray().RemoveAt(0));
            Bad(p => p["lanes"]![127]!["index"] = 0);
            Bad(p => Records(p)[0] = new JsonArray(0, 0x17DB1));
            Bad(p => Records(p)[0] = new JsonArray(0, uint.MaxValue));
            Bad(p => Records(p)[0] = new JsonArray(4, 0x17E10));
            Bad(p => Records(p)[0] = new JsonArray(4, 0x17E30));
            Bad(p => Records(p)[0] = new JsonArray(0));
            Bad(p => Records(p).RemoveAt(9));
            Bad(p => Records(p).Add(new JsonArray(0, 0x51D90)));
            Bad(p =>
            {
                var code = Records(p);
                for (int i = 0; i < 32; i++)
                {
                    code.Insert(0, new JsonArray(0, 0x17C60));
                    code.Add(new JsonArray(0, 0x51D90));
                }
            });
            Bad(p =>
            {
                var code = Records(p);
                for (int i = 0; i < 512; i++) code.Insert(0, new JsonArray(0, 0x17DB0));
            });

            static JsonArray Records(JsonObject json) => json["lanes"]![127]!["records"]!.AsArray();
            void Bad(Action<JsonObject> change)
            {
                var profile = JsonNode.Parse(input)!.AsObject();
                change(profile);
                Reject(() => Parse(JsonSerializer.SerializeToUtf8Bytes(profile)));
            }
        });
    }

    private static Xp3Hxv4CompatProfile Parse(byte[] input) =>
        Xp3CoCompatProfile.Parse(input, Edition, Component, Xp3CoCompatProfile.External);

    private static void Reject(Action operation)
    {
        try { operation(); }
        catch (InvalidDataException) { return; }
        throw new InvalidDataException("Invalid Drip profile or mode accepted.");
    }
}
