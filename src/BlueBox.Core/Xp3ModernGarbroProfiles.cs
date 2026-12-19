using System.Buffers.Binary;

namespace BlueBox.Core;

internal static partial class Xp3CxGarbroProfiles
{
    private static Xp3ModernKind? ModernKind(string name) => name switch
    {
        KiriKiri + "HxCrypt" => Xp3ModernKind.HxCrypt,
        KiriKiri + "HxCryptLite" => Xp3ModernKind.HxCryptLite,
        KiriKiri + "SenrenCxCrypt" => Xp3ModernKind.SenrenCxCrypt,
        KiriKiri + "CabbageCxCrypt" => Xp3ModernKind.CabbageCxCrypt,
        KiriKiri + "NanaCxCrypt" => Xp3ModernKind.NanaCxCrypt,
        KiriKiri + "RiddleCxCrypt" => Xp3ModernKind.RiddleCxCrypt,
        KiriKiri + "YuzuCrypt" => Xp3ModernKind.YuzuCrypt,
        _ => null
    };

    private static Xp3ModernProfile? ReadModernProfile(NrbfReader reader, ClassNode profile, string title, Xp3ModernKind kind)
    {
        if (!reader.HasLibrary(profile, "ArcFormats") || !Xp3CxCatalog.ValidTitle(title)) return null;
        try
        {
            var parameters = new Xp3ModernParameters
            {
                Kind = kind,
                Titles = [title],
                ObfuscatedIndex = Boolean(profile, "ICrypt+<ObfuscatedIndex>k__BackingField"),
                StartupTjsNotEncrypted = Boolean(profile, "ICrypt+<StartupTjsNotEncrypted>k__BackingField")
            };
            if (kind == Xp3ModernKind.YuzuCrypt) return Xp3ModernProfile.Create(parameters);
            parameters = parameters with
            {
                Mask = checked((int)Number(profile, "m_mask", 15, "CxEncryption+")),
                Offset = checked((int)Number(profile, "m_offset", 15, "CxEncryption+")),
                Leaves = RequiredArray(reader, profile, "PrologOrder", 2, "CxEncryption+"),
                Pairs = RequiredArray(reader, profile, "OddBranchOrder", 2, "CxEncryption+"),
                Singles = RequiredArray(reader, profile, "EvenBranchOrder", 2, "CxEncryption+"),
                Table = RequiredArray(reader, profile, "ControlBlock", 15, "CxEncryption+")
            };

            if (kind == Xp3ModernKind.HxCrypt)
                return Xp3ModernProfile.Create(parameters with
                {
                    IndexKey1 = OptionalArray(reader, profile, "IndexKey1", 2),
                    IndexKey2 = OptionalArray(reader, profile, "IndexKey2", 2),
                    IndexKeys = ReadIndexKeys(reader, profile),
                    FilterKey = Number(profile, "FilterKey", 16),
                    RandomType = checked((int)Number(profile, "RandomType", 8)),
                    NamesFile = OptionalText(reader, profile, "NamesFile")
                });
            if (kind == Xp3ModernKind.HxCryptLite)
                return Xp3ModernProfile.Create(parameters with
                {
                    HeaderKey = OptionalArray(reader, profile, "mHeaderKey", 2),
                    HeaderSplitPosition = unchecked((long)Number(profile, "mHeaderSplitPosition", 9)),
                    FileCryptFlag = Boolean(profile, "mFileCryptFlag"),
                    RandomType = unchecked((int)Number(profile, "mRandomType", 8))
                });
            if (kind is Xp3ModernKind.CabbageCxCrypt or Xp3ModernKind.NanaCxCrypt or Xp3ModernKind.RiddleCxCrypt)
                parameters = parameters with { RandomSeed = (uint)Number(profile, "m_random_seed", 15, "CabbageCxCrypt+") };
            if (kind is Xp3ModernKind.NanaCxCrypt or Xp3ModernKind.RiddleCxCrypt)
            {
                var bytes = RequiredArray(reader, profile, "YuzKey", 15, "NanaCxCrypt+");
                if (bytes.Length != 24) return null;
                var words = new uint[6];
                for (int i = 0; i < words.Length; i++) words[i] = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(i * 4));
                parameters = parameters with { NameListKey = words };
            }
            if (kind == Xp3ModernKind.RiddleCxCrypt)
                parameters = parameters with
                {
                    Key1 = (uint)Number(profile, "m_key1", 15),
                    Key2 = (uint)Number(profile, "m_key2", 15)
                };
            return Xp3ModernProfile.Create(parameters);
        }
        catch (Exception error) when (error is InvalidDataException or OverflowException)
        {
            return null;
        }
    }

    private static Dictionary<string, Xp3IndexKey>? ReadIndexKeys(NrbfReader reader, ClassNode profile)
    {
        if (!profile.TryGet("IndexKeyDict", out var value) || value.IsNull) return null;
        var result = new Dictionary<string, Xp3IndexKey>(StringComparer.OrdinalIgnoreCase);
        foreach (var (name, row) in StringDictionary(reader, profile, "IndexKeyDict", KiriKiri + "HxIndexKey", 128))
        {
            if (reader.Resolve(row) is not ClassNode key || key.Layout.Name != KiriKiri + "HxIndexKey" ||
                !reader.HasLibrary(key, "ArcFormats") ||
                !result.TryAdd(name, new(RequiredArray(reader, key, "Key1", 2), RequiredArray(reader, key, "Key2", 2))))
                throw new InvalidDataException("GARbroDB Hx 索引密钥条目无效。");
        }
        return result;
    }

    private static bool Boolean(ClassNode owner, string field) =>
        owner.TryGet(field, out var value) && (value.Primitive == 1
            ? value.Data == 1 : throw new InvalidDataException("GARbroDB XP3 布尔字段无效。"));

    private static ulong Number(ClassNode owner, string field, byte type, string? baseType = null)
    {
        if ((!owner.TryGet(field, out var value) && (baseType == null || !owner.TryGet(baseType + field, out value))) ||
            value.Primitive != type)
            throw new InvalidDataException("GARbroDB XP3 数值字段缺失或类型无效。");
        return value.Data;
    }

    private static byte[] RequiredArray(NrbfReader reader, ClassNode owner, string field, byte type, string? baseType = null) =>
        OptionalArray(reader, owner, field, type, baseType) ?? throw new InvalidDataException("GARbroDB XP3 数组字段缺失。");

    private static byte[]? OptionalArray(NrbfReader reader, ClassNode owner, string field, byte type, string? baseType = null)
    {
        if ((!owner.TryGet(field, out var value) && (baseType == null || !owner.TryGet(baseType + field, out value))) ||
            value.IsNull)
            return null;
        if (reader.Resolve(value) is not ArrayNode { IsVector: true, Element.Kind: 0 } array ||
            array.Element.Primitive != type || array.Data.Length > 12288)
            throw new InvalidDataException("GARbroDB XP3 数组类型或长度无效。");
        return array.Data.ToArray();
    }

    private static string? OptionalText(NrbfReader reader, ClassNode owner, string field) =>
        !owner.TryGet(field, out var value) || value.IsNull ? null :
        reader.Resolve(value) is StringNode text ? text.Text : throw new InvalidDataException("GARbroDB XP3 文本字段无效。");
}
