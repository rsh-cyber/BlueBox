using System.Buffers.Binary;
using System.Numerics;

namespace BlueBox.Core;

internal static partial class LegacyArchives
{
    private static readonly uint[][] MalieCamelliaBoxes = BuildMalieCamelliaBoxes();

    private static uint[][] BuildMalieCamelliaBoxes()
    {
        byte[] table = Convert.FromHexString(
            "70822CECB327C0E5E4855735EA0CAE4123EF6B934519A521ED0E4F4E1D6592BD" +
            "86B8AF8F7CEB1FCE3E30DC5F5EC50B1AA6E139CAD5475D3DD9015AD651566C4D" +
            "8B0D9A66FBCCB02D74122B20F0B18499DF4CCBC2347E76056DB7A931D11704D7" +
            "14583A61DE1B111C320F9C165318F222FE44CFB2C3B57A912408E8A860FC6950" +
            "AAD0A07DA1896297545B1E95E0FF64D210C40048A3F775DB8A03E6DA093FDD94" +
            "875C8302CD4A90337367F6F39D7FBFE2529BD826C837C63B81966F4B13BE632E" +
            "E979A78C9F6EBC8E29F5F9B62FFDB4597898066AE74671BAD425AB4288A28DFA" +
            "7207B955F8EEAC0A36492A683C38F1A44028D37BBBC943C115E3ADF477C7809E");
        uint[][] boxes = [new uint[256], new uint[256], new uint[256], new uint[256]];
        for (int i = 0; i < table.Length; i++)
        {
            int substitution = table[i];
            boxes[0][i] = (uint)substitution * 0x01010100;
            boxes[1][i] = (byte)(substitution << 1 | substitution >> 7) * 0x00010101u;
            boxes[2][i] = (byte)(substitution >> 1 | substitution << 7) * 0x01000101u;
            boxes[3][i] = table[(byte)(i << 1 | i >> 7)] * 0x01010001u;
        }
        return boxes;
    }

    private static void MalieCamelliaBlock(Span<byte> block, long offset, uint[] keys)
    {
        // Malie rotates each ciphertext word by its position before ordinary Camellia-128.
        int bits = (int)(offset >> 4 & 15) + 16;
        uint s0 = BinaryPrimitives.ReverseEndianness(BitOperations.RotateLeft(U32(block), bits)) ^ keys[0];
        uint s1 = BinaryPrimitives.ReverseEndianness(BitOperations.RotateRight(U32(block[4..]), bits)) ^ keys[1];
        uint s2 = BinaryPrimitives.ReverseEndianness(BitOperations.RotateLeft(U32(block[8..]), bits)) ^ keys[2];
        uint s3 = BinaryPrimitives.ReverseEndianness(BitOperations.RotateRight(U32(block[12..]), bits)) ^ keys[3];

        int key = 4;
        for (int group = 0; group < 3; group++)
        {
            for (int pair = 0; pair < 3; pair++, key += 4)
            {
                MalieCamelliaRound(s0 ^ keys[key + 2], s1 ^ keys[key + 3], ref s2, ref s3);
                MalieCamelliaRound(s2 ^ keys[key], s3 ^ keys[key + 1], ref s0, ref s1);
            }

            if (group == 2)
                break;

            s1 ^= BitOperations.RotateLeft(s0 & keys[key + 2], 1);
            s0 ^= s1 | keys[key + 3];
            s2 ^= s3 | keys[key + 1];
            s3 ^= BitOperations.RotateLeft(s2 & keys[key], 1);
            key += 4;
        }

        BinaryPrimitives.WriteUInt32BigEndian(block, s2 ^ keys[key]);
        BinaryPrimitives.WriteUInt32BigEndian(block[4..], s3 ^ keys[key + 1]);
        BinaryPrimitives.WriteUInt32BigEndian(block[8..], s0 ^ keys[key + 2]);
        BinaryPrimitives.WriteUInt32BigEndian(block[12..], s1 ^ keys[key + 3]);
    }

    private static void MalieCamelliaRound(uint high, uint low, ref uint left, ref uint right)
    {
        var boxes = MalieCamelliaBoxes;
        uint upper = boxes[0][(byte)(high >> 24)] ^ boxes[1][(byte)(high >> 16)] ^
            boxes[2][(byte)(high >> 8)] ^ boxes[3][(byte)high];
        uint lower = boxes[1][(byte)(low >> 24)] ^ boxes[2][(byte)(low >> 16)] ^
            boxes[3][(byte)(low >> 8)] ^ boxes[0][(byte)low];
        left ^= upper ^ lower;
        right ^= upper ^ lower ^ BitOperations.RotateRight(upper, 8);
    }
}
