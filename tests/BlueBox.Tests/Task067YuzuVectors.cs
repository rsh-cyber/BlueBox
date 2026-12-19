using System.Buffers.Binary;
using System.IO;
using System.Security.Cryptography;
using BlueBox.Core;

internal static class Task067YuzuVectors
{
    // Calculated with the upstream MIT Cx and Yuz implementations using synthetic parameters.
    private const string PackedNames = "eJxNyzEOAUEAQNHX0YhWS6GQmI3WRdioRNZGhE3MTMIewQUkTilxAApb+PX7ZW7z1K8ehqKdytnWxUGjsFw1+4XgKKLMbZ78HQPRTZRUTgrz+3MTJFep06NOz9D3frzWhfEnaNRqfAHGsRe0";
    private const string NanaNames = "pR/TLMcV92RMxyma1iRVkaC6niLLKqLO/QFi2QaDH0nVS3rYF26nv+1lnw0NiTEfXe2bs2jggb0YlhBOg1j/iMAuPlzMaYFlF9m/GjztbTWUAIQ1HItl8rNeOW0zNQ6uxet0HKjOZgBRlLBp";
    private const string RiddleNames = "5uqTuGOSyX3XgZcS3xFE0me1r2JyNL96Z6ram5NG8MuUDrsVFwdkpYNX30ybXnU06Gtzmv/QaP5BoK9nhSFesh4fV27wrB6LYkjEidxTLTjEOWJX9zD7jQCpTch7QPrzXvR1vj/YJ4hLHu5E";

    internal static void Run(Action<string, Action> test)
    {
        (Xp3ModernKind Kind, string Sha256)[] vectors = [
            (Xp3ModernKind.SenrenCxCrypt, "09216D577CFFBC0F3FBE9FF942E95F4594DA8B830595D0893DDA1EFB6AF39EDF"),
            (Xp3ModernKind.CabbageCxCrypt, "7C0FF32E9D0DE812E5102C4CDBDEBA696EC7EA3512F71ED192B21CFB539FBE82"),
            (Xp3ModernKind.NanaCxCrypt, "7C0FF32E9D0DE812E5102C4CDBDEBA696EC7EA3512F71ED192B21CFB539FBE82"),
            (Xp3ModernKind.RiddleCxCrypt, "4B3D7A9858528B57C550A6B8833C92DE451A041F707484862F4386319FEB2420"),
            (Xp3ModernKind.YuzuCrypt, "35852A527263D007BBBB5994C9D5DF96F556E52A0D58557E71945B720FFD3E47"),
        ];
        foreach (var (kind, expected) in vectors)
            test($"TASK-067 {kind} matches its independent payload vector", () =>
            {
                byte[] data = Enumerable.Range(0, 67377).Select(i => (byte)(i * 117 + 23)).ToArray();
                var entry = new Xp3EntryContext("vector.bin", "vector.bin", 0x789abc6d, data.Length, 0, Protected: true);
                Xp3Yuzu.Decrypt(Profile(kind), entry, data, default);
                if (Convert.ToHexString(SHA256.HashData(data)) != expected)
                    throw new InvalidDataException("XP3 payload differs from reference vector");
            });

        (Xp3ModernKind Kind, string Block)[] nameVectors = [
            (Xp3ModernKind.SenrenCxCrypt, PackedNames),
            (Xp3ModernKind.CabbageCxCrypt, PackedNames),
            (Xp3ModernKind.NanaCxCrypt, NanaNames),
            (Xp3ModernKind.RiddleCxCrypt, RiddleNames),
        ];
        (uint Hash, string Name)[] expectedNames = [(7u, "scenario/场景1.ks"), (7u, "system/設定.txt"), (42u, "音声/Ａ.ogg")];
        foreach (var (kind, packed) in nameVectors)
            test($"TASK-067 {kind} decodes independent name block with a repeated hash", () =>
            {
                byte[] bytes = Convert.FromBase64String(packed);
                if (!Xp3Yuzu.ReadNames(Profile(kind), bytes, 132, 300, default).SequenceEqual(expectedNames))
                    throw new InvalidDataException("XP3 name records differ from reference vector");
                if (!bytes.SequenceEqual(Convert.FromBase64String(packed)))
                    throw new InvalidDataException("XP3 name decoder modified the source block");
            });

        (Xp3ModernKind Kind, string Sha256)[] prefixVectors = [
            (Xp3ModernKind.NanaCxCrypt, "E04BC21CBDD03AE942A5B1887B6BB1BBD5D97BC393AC6E866CDD93D6649C36B9"),
            (Xp3ModernKind.RiddleCxCrypt, "11C377D365B47BBBF3FE80A3A11392B10A5AFB244F82B43D27C404FD464DE456"),
        ];
        foreach (var (kind, expected) in prefixVectors)
            test($"TASK-067 {kind} name cipher ends at the 256-byte boundary", () =>
            {
                byte[] bytes = Enumerable.Range(0, 337).Select(i => (byte)(i * 37 + 11)).ToArray();
                Xp3Yuzu.TransformNameListPrefix(Profile(kind), bytes);
                if (Convert.ToHexString(SHA256.HashData(bytes)) != expected)
                    throw new InvalidDataException("XP3 name cipher differs from the prefix vector");
            });

        test("TASK-067 name blocks report actual length and reject conflicting lengths or corrupt trailers", () =>
        {
            var profile = Profile(Xp3ModernKind.SenrenCxCrypt);
            byte[] bytes = Convert.FromBase64String(PackedNames);
            var discovered = Xp3Yuzu.ReadNames(Profile(Xp3ModernKind.RiddleCxCrypt), Convert.FromBase64String(RiddleNames),
                0, 132, default, out int actualExpanded);
            if (actualExpanded != 132 || !discovered.SequenceEqual(expectedNames))
                throw new InvalidDataException("XP3 name block without declared size failed");
            Reject(() => Xp3Yuzu.ReadNames(profile, bytes, 131, 300, default));
            Reject(() => Xp3Yuzu.ReadNames(profile, bytes, 0, 131, default));
            bytes[^1] ^= 1;
            Reject(() => Xp3Yuzu.ReadNames(profile, bytes, 132, 300, default));
        });

        test("TASK-067 invalid name zlib header is rejected before allocating declared output", () =>
        {
            var profile = Profile(Xp3ModernKind.SenrenCxCrypt);
            byte[] bytes = Convert.FromBase64String(PackedNames);
            bytes[0] ^= 1;
            long before = GC.GetAllocatedBytesForCurrentThread();
            Reject(() => Xp3Yuzu.ReadNames(profile, bytes, 32 * 1024 * 1024, 32 * 1024 * 1024, default));
            if (GC.GetAllocatedBytesForCurrentThread() - before > 1024 * 1024)
                throw new InvalidDataException("Invalid XP3 name stream allocated the declared output length");
        });
    }

    private static Xp3ModernParameters Profile(Xp3ModernKind kind)
    {
        var table = new byte[4096];
        for (int i = 0; i < table.Length / 4; i++)
            BinaryPrimitives.WriteUInt32LittleEndian(table.AsSpan(i * 4), unchecked((uint)i * 0x9e3779b9u + 0x12345678u));
        return new()
        {
            Kind = kind, Mask = 0x3f, Offset = 17, Table = table, Titles = ["Synthetic XP3 vector"],
            Leaves = [2, 0, 1], Pairs = [4, 5, 0, 2, 1, 3], Singles = [4, 7, 1, 0, 3, 5, 6, 2],
            RandomSeed = 0x89abcdef, Key1 = 0xaaaaaaaa, Key2 = 0x55555555,
            NameListKey = [0x33221100, 0x77665544, 0xbbaa9988, 0xffeeddcc, 0x27182818, 0x31415926],
        };
    }

    private static void Reject(Action action)
    {
        try { action(); }
        catch (InvalidDataException) { return; }
        throw new InvalidDataException("Invalid XP3 name block was accepted");
    }
}
