using System.Buffers.Binary;
using System.IO;
using System.Security.Cryptography;
using BlueBox.Core;

internal static partial class Task067Xp3ModernTests
{
    private const ulong HxVectorRawKey = 0xDEADC0DE0013AB81;
    private const uint HxVectorHash = 0x90FB231B;
    private const int HxVectorLength = 65_540;

    private static void RunHxPayload(Action<string, Action> test)
    {
        // The Hx vectors use GARbro's reference VM and filter. The Lite vectors use
        // the same VM with a separate reading of v148's header, spans, and RNG.
        test("TASK-067 HxCrypt old generator uses the filter key and A5 zero-key fallback", () =>
            VerifyHxVector(MakeHxVectorProfile(Xp3ModernKind.HxCrypt, 0), 1,
                "4549446025616D15BDA4E24B56065C7CA6894E570C575A0537637AB0AFA978E9"));
        test("TASK-067 HxCrypt new generator switches masks at the metadata split", () =>
            VerifyHxVector(MakeHxVectorProfile(Xp3ModernKind.HxCrypt, 1), 1,
                "5BF9BA297495CD487404B23547559D831846C3FBD6CD749B8D3D19E31DB28052"));
        test("TASK-067 HxCrypt ID bit 32 bypasses the profile filter key", () =>
            VerifyHxVector(MakeHxVectorProfile(Xp3ModernKind.HxCrypt, 1), 0x1_0000_0002,
                "C1415BA9936E3E734E926C661C8912CAFA2DBC8C6193CACFFC8B5E1DE5A7E183"));
        test("TASK-067 HxCryptLite Cx generator applies the configured header and sparse bytes", () =>
            VerifyHxVector(MakeHxVectorProfile(Xp3ModernKind.HxCryptLite, 0), null,
                "43D4743D96E57B4788661AD763BD701C7837A53F5262296ABE6B1BD6344F54E9"));
        test("TASK-067 HxCryptLite MT19937 uses the first 1024 control words", () =>
            VerifyHxVector(MakeHxVectorProfile(Xp3ModernKind.HxCryptLite, 1), null,
                "B5C13832177CA67AD30882CC8F90636A7A475020496E6D0D4CE0C959FD498A52"));
        test("TASK-067 HxCryptLite single-byte flag disables both sparse bytes", () =>
            VerifyHxVector(MakeHxVectorProfile(Xp3ModernKind.HxCryptLite, 1, true), null,
                "E1BF99B12809547E93CA0527B3118689E4CA02102AE65B7C04C969A8A6796C8E"));
        test("TASK-067 protected HxCrypt payload requires index metadata", () =>
        {
            var bytes = new byte[64];
            var entry = new Xp3EntryContext("fixture.ks", "倁", HxVectorHash, bytes.Length, 4096, null, null, true);
            try
            {
                Xp3HxPayload.Decrypt(MakeHxVectorProfile(Xp3ModernKind.HxCrypt, 1), entry, bytes, default);
            }
            catch (InvalidDataException)
            {
                return;
            }
            throw new InvalidDataException("A protected HxCrypt payload was accepted without its Hxv4 ID and key.");
        });
    }

    private static void VerifyHxVector(Xp3ModernParameters profile, ulong? id, string expected)
    {
        var bytes = new byte[HxVectorLength];
        var entry = new Xp3EntryContext("fixture.ks", "倁", HxVectorHash, bytes.Length, 4096,
            id, id.HasValue ? HxVectorRawKey : null, true);
        Xp3HxPayload.Decrypt(profile, entry, bytes, default);
        Require(Convert.ToHexString(SHA256.HashData(bytes)) == expected, "Hx payload does not match the reference vector.");
    }

    private static Xp3ModernParameters MakeHxVectorProfile(Xp3ModernKind kind, int randomType, bool fileCryptFlag = false)
    {
        bool lite = kind == Xp3ModernKind.HxCryptLite;
        var table = new byte[lite ? 12_288 : 4096];
        for (int i = 0; i < 1024; i++)
            BinaryPrimitives.WriteUInt32LittleEndian(table.AsSpan(i * 4), unchecked(0x31415926u + (uint)i * 0x9E3779B9u));
        table.AsSpan(4096).Fill(0xCC);
        return new()
        {
            Kind = kind,
            Titles = ["TASK-067 Hx vector"],
            Mask = 31,
            Offset = 17,
            FilterKey = 0x58A388B2A55A190F,
            RandomType = randomType,
            Table = table,
            Leaves = [2, 0, 1],
            Pairs = [4, 1, 0, 3, 5, 2],
            Singles = [7, 6, 1, 5, 3, 4, 0, 2],
            HeaderKey = lite ? [0xE9, 0x42, 0x31, 0xAE, 0xC1, 0x20, 0x77, 0x16] : null,
            HeaderSplitPosition = 23,
            FileCryptFlag = fileCryptFlag,
        };
    }
}
