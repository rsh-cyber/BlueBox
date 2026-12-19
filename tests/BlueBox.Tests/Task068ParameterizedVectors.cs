using System.IO;
using System.Security.Cryptography;
using BlueBox.Core;

internal static class Task068ParameterizedVectors
{
    internal static void Run(Action<string, Action> test)
    {
        // Independent byte-stream digests from the MIT source and the GARbro2 IL formulas.
        // The input crosses the Gensou 16-bit wrap and all shorter key periods.
        const uint hash = 0xf0678912;
        (Xp3ClassicKind Kind, string Digest)[] vectors = [
            (Xp3ClassicKind.XorCrypt, "1F98C4FEF5796A5CBEFE617631FB9A53F86FABDB12D20921E7E7153FA0CE8A93"),
            (Xp3ClassicKind.XorHashCrypt, "69FC7147D91753FC5E6C04AD4C69C7982B9791C0DB1966C50F92157730A7DFE9"),
            (Xp3ClassicKind.StripeCrypt, "445C5425F9F38F1426344705EC61E705DD55DBFBF79C0EB5E299005C79FD2351"),
            (Xp3ClassicKind.MadoCrypt, "162060D3B97EC4AF1423F6FB99596A1ED89DC33F3338E65897385EBA196EC586"),
            (Xp3ClassicKind.AkabeiCrypt, "69B6412D3BF99D743D3239BA99C5F2F482D78B2822977BA371E851C49E82CAB0"),
            (Xp3ClassicKind.SmxCrypt, "A9B9CE07137DB94B1555C748C5271DADE7D7EBC904718A200C8756184E960A92"),
            (Xp3ClassicKind.SmileCrypt, "6E64A24926CFDDF0D074E7A47EAA11E95B2D5CF7460100BD36ADA55D560857D4"),
            (Xp3ClassicKind.PuCaCrypt, "1B90EEF2E90C902172550743206B45F278E1DBDE3BDB4261BB5A2089A5A9545A"),
            (Xp3ClassicKind.GensouCrypt, "297FD70C0182949D9E2061BFAE0909C532C14B78D66D1E72B1EDFB8DEC1AA71D"),
            (Xp3ClassicKind.NinkiSeiyuuCrypt, "21031D41CE470662E30BFD49988995AFFCA9F7EC462970E943C64E9186AE5284"),
            (Xp3ClassicKind.CroixCrypt, "269ED53F4273DC255A74B8CD1C94C55D9BC2A75AE108E554497FDE9B7F0E3C16")
        ];
        foreach (var (kind, digest) in vectors)
            test($"TASK-068 {kind} independent parameter vector", () =>
            {
                var parameters = new Xp3ClassicParameters
                {
                    Kind = kind, Titles = ["vector"], Key = 0x91, Seed = 0x918a419c,
                    Mask = 5, KeySeq = [3, 1, 9, 17, 8, 13, 6],
                    KeyXor = hash, FirstXor = 0x56, ZeroXor = 0x89,
                    HashTable = [1, 2], KeyTable = [3, 4],
                    Key1 = Enumerable.Range(0, 16).Select(i => (byte)(i * 9)).ToArray(),
                    Key2 = Enumerable.Range(1, 8192).Select(i => (uint)i * 0x89123457U).ToArray(),
                    NinkiKey1 = 1, NinkiKey2 = 2, NinkiKey3 = 3,
                    Table2 = Enumerable.Range(0, 64).Select(i => (byte)(i * 11)).ToArray(),
                    Table3 = Enumerable.Range(0, 64).Select(i => (byte)(i * 9)).ToArray(),
                    SignatureDataChecksum = 0x6c04b9ab66ef2ef0
                };
                var data = Enumerable.Range(0, 65781).Select(i => (byte)(i * 17 + 28)).ToArray();
                var entry = new Xp3EntryContext("a.bin", "a.bin", hash, data.Length, 345);
                Xp3ClassicCrypt.DecryptParameterized(parameters, entry, data, default);
                if (Convert.ToHexString(SHA256.HashData(data)) != digest)
                    throw new InvalidDataException($"{kind} reference digest mismatch.");
                if (kind == Xp3ClassicKind.PuCaCrypt)
                {
                    byte[] sample = [1, 2, 3];
                    Xp3ClassicCrypt.DecryptParameterized(parameters, entry with { Hash = 2 }, sample, default);
                    if (!sample.AsSpan().SequenceEqual(new byte[] { 5, 6, 7 }))
                        throw new InvalidDataException("PuCa exception table was ignored.");
                }
            });
    }

    internal static void Encrypt(Xp3ClassicParameters parameters, uint hash, byte[] bytes)
    {
        if (parameters.Kind == Xp3ClassicKind.StripeCrypt)
        {
            for (int i = 0; i < bytes.Length; i++)
                bytes[i] = (byte)((bytes[i] - 1) ^ parameters.Key!.Value);
            return;
        }
        bool croix = parameters.Kind == Xp3ClassicKind.CroixCrypt;
        if (!croix && parameters.Kind != Xp3ClassicKind.NinkiSeiyuuCrypt)
            throw new ArgumentOutOfRangeException(nameof(parameters));

        uint tweak = croix ? (uint)((parameters.SignatureDataChecksum!.Value ^ 0xa457cd32f965c5d6UL) >> 17) : 0;
        uint state = hash & 0x7fffffff;
        var xor = new byte[31];
        for (int i = 0; i < xor.Length; i++)
        {
            xor[i] = (byte)state;
            state = ((state >> 8) | ((uint)xor[i] << 23)) ^ tweak;
        }
        var subtract = new byte[61];
        ulong key = unchecked(0xa5665a5f061ec576UL + 0xe51804dae70d133eUL) & 0x1fffffffffffffffUL;
        for (int i = 0; i < subtract.Length; i++)
        {
            subtract[i] = croix ? (byte)(key ^ tweak) : (byte)(parameters.Table2![i] ^ parameters.Table3![i]);
            key = ((key >> 8) | ((key & 255) << 53)) ^ tweak;
        }
        for (int i = 0; i < bytes.Length; i++)
        {
            byte value = (byte)((bytes[i] - subtract[i % 61]) ^ xor[i % 31]);
            if (croix)
            {
                int shift = 8 * (i % 4);
                value = (byte)((value - (0xfdcab972U >> shift) + (0xe3779acbU >> shift)) ^
                    ((hash ^ 0x27d3bca1U) >> shift));
                value = (byte)((value - (0xfecab9f2U >> shift) + (0xe3ad9acbU >> shift)) ^
                    ((hash ^ tweak ^ 0x15c3f972U) >> shift));
            }
            bytes[i] = value;
        }
    }
}
