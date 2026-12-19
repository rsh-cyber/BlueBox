using System.Buffers.Binary;

namespace BlueBox.Core;

internal static partial class Xp3CxGarbroProfiles
{
    private static Xp3ClassicParameters? ReadClassicParameterized(NrbfReader reader, ClassNode profile,
        Xp3ClassicParameters parameters) => parameters.Kind switch
    {
        Xp3ClassicKind.XorCrypt or Xp3ClassicKind.XorHashCrypt or Xp3ClassicKind.StripeCrypt =>
            parameters with { Key = (byte)Number(profile, "m_key", 2) },
        Xp3ClassicKind.AkabeiCrypt or Xp3ClassicKind.MadoCrypt =>
            parameters with { Seed = (uint)Number(profile, "m_seed", 15, "AkabeiCrypt+") },
        Xp3ClassicKind.SmxCrypt => parameters with
        {
            Mask = checked((int)Number(profile, "Mask", 8)),
            KeySeq = RequiredArray(reader, profile, "KeySeq", 2)
        },
        Xp3ClassicKind.SmileCrypt => parameters with
        {
            KeyXor = (uint)Number(profile, "m_key_xor", 15),
            FirstXor = (byte)Number(profile, "m_first_xor", 2),
            ZeroXor = (byte)Number(profile, "m_zero_xor", 2)
        },
        Xp3ClassicKind.NinkiSeiyuuCrypt => parameters with
        {
            NinkiKey1 = Number(profile, "m_key1", 16),
            NinkiKey2 = Number(profile, "m_key2", 16),
            NinkiKey3 = Number(profile, "m_key3", 16),
            Table2 = RequiredArray(reader, profile, "m_tbl2", 2),
            Table3 = RequiredArray(reader, profile, "m_tbl3", 2)
        },
        Xp3ClassicKind.PuCaCrypt => parameters with
        {
            HashTable = ClassicWords(reader, profile, "HashTable", 12288),
            KeyTable = RequiredArray(reader, profile, "KeyTable", 2)
        },
        Xp3ClassicKind.CroixCrypt => parameters with
        {
            SignatureDataChecksum = Number(profile, "signatureDataChecksum", 16)
        },
        Xp3ClassicKind.GensouCrypt => parameters with
        {
            Key1 = RequiredArray(reader, profile, "Key1", 2),
            Key2 = ClassicWords(reader, profile, "Key2", 8192)
        },
        _ => null
    };

    // Gensou's 8192 UInt32 words exceed the byte-array limit of the modern profile reader.
    private static uint[] ClassicWords(NrbfReader reader, ClassNode profile, string field, int maxWords)
    {
        if (!profile.TryGet(field, out var value) ||
            reader.Resolve(value) is not ArrayNode { IsVector: true, Element: { Kind: 0, Primitive: 15 } } array ||
            array.Data.Length > maxWords * sizeof(uint) || array.Data.Length % sizeof(uint) != 0)
            throw new InvalidDataException("GARbroDB XP3 UInt32 参数表无效。");
        var words = new uint[array.Data.Length / sizeof(uint)];
        for (int i = 0; i < words.Length; i++)
            words[i] = BinaryPrimitives.ReadUInt32LittleEndian(array.Data.Span[(i * sizeof(uint))..]);
        return words;
    }
}
