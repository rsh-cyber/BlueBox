using System.IO;
using System.Text;
using BlueBox.Core;

internal static class Task039bPbdCodecTests
{
    private const uint PackinOneSeed = 0x14353CC6;
    private const string PackinOneFrames = "1600f00581460200000002080800000041004200430044000a00040800600008989254000000";

    internal static void Run(string root, Action<string, Action> test)
    {
        test("TASK-039B NS0 校验已知字节并保留 UTF-16、整数、实数、空值", () =>
        {
            byte[] known = Convert.FromHexString(
                "544a532f6e733000544a53000000000081a20500000000a2046e00000000000000000491efffffffffffffff0562000000000000f43f02d903000000dc5142d8b7dfaad97400");
            Require(EncodeNs0(new object?[] { null, 0L, -17L, 1.25, "凜𠮷" }).SequenceEqual(known), "NS0 测试样本和固定向量不一致。");
            Require(KirikiriPbdReader.Read(known) is List<object?> decoded && decoded is [null, 0L, -17L, 1.25, "凜𠮷"],
                "NS0 Variant 类型或数值不一致。");
            var data = new Dictionary<string, object?>
            {
                ["Name"] = "凜々花", ["name"] = "素体", ["left"] = -27L, ["bounds"] = new object?[] { 800L, 600L },
            };
            Require(KirikiriPbdReader.Read(EncodeNs0(data, PackinOneSeed)) is Dictionary<string, object?> values &&
                Equals(values["Name"], "凜々花") && Equals(values["name"], "素体") && Equals(values["left"], -27L) &&
                values["bounds"] is List<object?> bounds && bounds is [800L, 600L], "NS0 字典键、嵌套数组或负坐标不正确。");
        });

        test("TASK-039B NS0 拒绝错误校验字节、错误尾校验和截断", () =>
        {
            byte[] data = EncodeNs0("光");
            AssertInvalid(data[..^1]);
            AssertInvalid([.. data, 0]);
            byte[] wrongTagCheck = (byte[])data.Clone();
            wrongTagCheck[17] ^= 1;
            AssertInvalid(wrongTagCheck);
            data[^1] ^= 1;
            AssertInvalid(data);
        });

        test("TASK-039B PBD 拒绝重复字典键", () =>
        {
            byte[] data = EncodeNs0(new Dictionary<string, object?> { ["a"] = 0L, ["b"] = 1L });
            int secondKey = data.AsSpan().IndexOf(new byte[] { 1, 0, 0, 0, (byte)'b', 0 });
            Require(secondKey >= 0, "重复键测试样本缺少第二个字典键。");
            data[secondKey + 4] = (byte)'a';
            AssertInvalid(data);
        });

        test("TASK-039B PBD 限制嵌套、容器计数及 UTF-16 长度", () =>
        {
            object? nested = Array.Empty<object?>();
            for (int depth = 1; depth < 64; depth++) nested = new object?[] { nested };
            Require(KirikiriPbdReader.Read(EncodeNs0(nested)) is List<object?>, "64 层容器应处于支持范围内。");
            AssertInvalid(EncodeNs0(new object?[] { nested }));

            byte[] hugeArray = EncodeNs0(Array.Empty<object?>());
            byte[] hugeDict = EncodeNs0(new Dictionary<string, object?>());
            byte[] stringData = EncodeNs0("A");
            byte[] unpairedSurrogate = (byte[])stringData.Clone();
            unpairedSurrogate[22] = 0;
            unpairedSurrogate[23] = 0xD8;
            AssertInvalid(unpairedSurrogate);
            foreach (byte[] blob in new[] { hugeArray, hugeDict, stringData })
            {
                blob.AsSpan(18, 4).Fill(0xFF);
                AssertInvalid(blob);
            }

            using var cancellation = new CancellationTokenSource();
            cancellation.Cancel();
            try { KirikiriPbdReader.Read(EncodeNs0(null), cancellation.Token); }
            catch (OperationCanceledException) { return; }
            throw new InvalidOperationException("读取 PBD 未响应取消。");
        });

        test("TASK-039B PackinOne 解密、跨块 LZ4 回溯与 raw LZ4 兼容", () =>
        {
            byte[] cipher = Convert.FromHexString("389d8adf2a837ce65d0d4d234c0895d55cc6d6ed950011bf88a1143d6929de831eda7b7baddf");
            byte[] frames = Convert.FromHexString(PackinOneFrames);
            byte[] raw = Convert.FromHexString("f01381460200000002080800000041004200430044004100420043004400000898925400");
            byte[] withIv = Convert.FromHexString("4de0bdf35c6ae7799cc1d61de0e58317d514fb2305805761ea0be7e46ffd225ae20a86d3eb2a");
            byte[] iv = Enumerable.Range(0, 80).Select(i => (byte)i).ToArray();
            foreach (var file in new[] { PackinOneFile(1, cipher), PackinOneFile(6, withIv, iv), PackinOneFile(0, frames),
                PackinOneFile(0, frames[..^2]), PackinOneFile(0, raw) })
            {
                Require(KirikiriPbdReader.Read(file) is List<object?> values && values is ["ABCDABCD", null], "PackinOne 分块及 Variant 解析失败。");
            }
        });

        test("TASK-039B PackinOne 拒绝损坏分帧、回溯位置、类型校验和尾校验", () =>
        {
            byte[] frames = Convert.FromHexString(PackinOneFrames);
            AssertInvalid(PackinOneFile(7, frames));
            byte[] truncatedIv = PackinOneFile(1, frames);
            truncatedIv[15] = 1;
            AssertInvalid(truncatedIv);
            AssertInvalid(PackinOneFile(0, frames[..34]));
            AssertInvalid(PackinOneFile(0, [.. frames, 1]));
            foreach (int at in new[] { 5, 32 })
            {
                byte[] corrupted = (byte[])frames.Clone();
                corrupted[at] ^= 1;
                AssertInvalid(PackinOneFile(0, corrupted));
            }
            foreach (byte offset in new byte[] { 0, 255 })
            {
                byte[] corrupted = (byte[])frames.Clone();
                corrupted[27] = offset;
                AssertInvalid(PackinOneFile(0, corrupted));
            }
        });

        test("TASK-039B PackinOne 在 16 MiB 展开边界停止", () =>
        {
            const int maxChars = (16 * 1024 * 1024 - 10) / 2;
            Require(KirikiriPbdReader.Read(PackinOneFile(0, RepeatingStringBlock(maxChars))) is string value &&
                value.Length == maxChars && value[0] == '\u4141' && value[^1] == '\u4141', "无法读取达到展开上限的有效字符串。");
            AssertInvalid(PackinOneFile(0, RepeatingStringBlock(maxChars + 1)));
        });

        test("TASK-039B PackinOne 密钥、XXH32、ChaCha 与 xorshift 已知向量", () =>
        {
            Span<byte> key = stackalloc byte[32];
            KirikiriPbdPackinOne.DeriveKey(PackinOneSeed, [], key);
            Require(Convert.ToHexStringLower(key) == "2fca145d50b8cb030395f0868c49ed85aa0280c6d0b844c09673351e64408aed",
                "空 IV 的 BLAKE2s-256 密钥错误。");
            Require(Lz4Frame.Hash32([], PackinOneSeed) == 0x984823D3, "空 IV 的 XXH32 错误。");
            byte[] stream = new byte[16];
            KirikiriPbdPackinOne.ApplyCipher(stream, PackinOneSeed, [], 1, default);
            Require(Convert.ToHexStringLower(stream) == "2e9d7adaabc57ee65d0d4f2b440895d5", "ChaCha8 初始密钥流错误。");

            byte[] iv = Enumerable.Range(0, 80).Select(i => (byte)i).ToArray();
            KirikiriPbdPackinOne.DeriveKey(PackinOneSeed, iv, key);
            Require(Convert.ToHexStringLower(key) == "404b78d3b0a22e3da2e56f60d44806bd5b82397c33468370a76d2743cab2a9d4" &&
                Lz4Frame.Hash32(iv, PackinOneSeed) == 0x1AC513BD, "跨块 IV 的密钥或哈希错误。");
            (ushort Mode, int Size, string Tail, string Next)[] vectors =
            [
                (1, 1024, "46c5553b87681918a0812211f4424a5d", "be3b673008b1d1be57e3f9c5f3ca4a3f"),
                (2, 512, "a20a6f58ef0f03912d0a20c20993bd89", "a8a8fb341e5c8aab8581199a3be617c9"),
                (3, 256, "1364ff99a61119a9e12966fb229121c9", "386b2012347037428a15586184ccedb2"),
                (4, 64, "62b57091669aba7a77df149de506655b", "be3b673008b1d1be57e3f9c5f3ca4a3f"),
                (5, 64, "bbe4493fe74ad0c9acc314de9af0f1a8", "a8a8fb341e5c8aab8581199a3be617c9"),
                (6, 64, "93a16cda3bfda0070c6632c58bd112d7", "386b2012347037428a15586184ccedb2"),
            ];
            foreach (var (mode, size, tail, next) in vectors)
            {
                stream = new byte[size + 16];
                KirikiriPbdPackinOne.ApplyCipher(stream, PackinOneSeed, iv, mode, default);
                Require(Convert.ToHexStringLower(stream.AsSpan(size - 16, 16)) == tail &&
                    Convert.ToHexStringLower(stream.AsSpan(size, 16)) == next, $"加密模式 {mode} 的扩展或分块计数错误。");
            }
        });
    }

    internal static byte[] EncodeNs0(object? value) => EncodeNs0(value, 0x00534A54u);

    private static byte[] EncodeNs0(object? value, uint seed)
    {
        using var output = new MemoryStream();
        using var writer = new BinaryWriter(output);
        writer.Write("TJS/ns0\0"u8);
        writer.Write(seed);
        writer.Write(0u);
        byte[] state = [(byte)seed, (byte)(seed >> 8), (byte)(seed >> 16), (byte)(seed >> 24)];
        WriteValue(value);
        for (int round = 0; round < 3; round++) Advance();
        writer.Write(new[] { state[2], state[1], state[0], state[3] });
        return output.ToArray();

        void Advance()
        {
            byte a = (byte)(state[0] ^ (state[0] * 2));
            byte mixed = (byte)(((a >> 2) ^ state[2]) >> 3);
            (state[0], state[1], state[2]) = (state[1], state[2], (byte)(mixed ^ state[2] ^ a));
        }

        void WriteTag(byte tag)
        {
            if (tag != 0) Advance();
            writer.Write(tag);
            writer.Write(state[2]);
        }

        void WriteString(string text)
        {
            writer.Write((uint)text.Length);
            writer.Write(Encoding.Unicode.GetBytes(text));
        }

        void WriteValue(object? current)
        {
            switch (current)
            {
                case null: WriteTag(0); break;
                case string text: WriteTag(2); WriteString(text); break;
                case bool flag: WriteValue(flag ? 1L : 0L); break;
                case int number: WriteValue((long)number); break;
                case long number: WriteTag(4); writer.Write(number); break;
                case double number: WriteTag(5); writer.Write(number); break;
                case IReadOnlyDictionary<string, object?> dict:
                    WriteTag(0xC1);
                    writer.Write((uint)dict.Count);
                    foreach (var item in dict) { WriteString(item.Key); WriteValue(item.Value); }
                    break;
                case IReadOnlyList<object?> list:
                    WriteTag(0x81);
                    writer.Write((uint)list.Count);
                    foreach (object? item in list) WriteValue(item);
                    break;
                default: throw new ArgumentException($"Unsupported fixture type: {current.GetType()}");
            }
        }
    }

    private static byte[] PackinOneFile(ushort mode, byte[] body, ReadOnlySpan<byte> iv = default)
    {
        using var output = new MemoryStream();
        using var writer = new BinaryWriter(output);
        writer.Write("TJS/4s0\0"u8);
        writer.Write(PackinOneSeed);
        writer.Write(mode);
        writer.Write((ushort)iv.Length);
        writer.Write(iv);
        writer.Write(body);
        return output.ToArray();
    }

    private static byte[] RepeatingStringBlock(int charCount)
    {
        using var output = new MemoryStream();
        using var writer = new BinaryWriter(output);
        writer.Write((byte)0x7F);
        writer.Write((byte)2);
        writer.Write((byte)0x46);
        writer.Write((uint)charCount);
        writer.Write((byte)0x41);
        writer.Write((ushort)1);
        int extendedMatchLength = (charCount * 2 - 2) - (4 + 15);
        while (extendedMatchLength >= 255)
        {
            writer.Write((byte)255);
            extendedMatchLength -= 255;
        }
        writer.Write((byte)extendedMatchLength);
        writer.Write(new byte[] { 0x50, 0x41, 0x92, 0x54, 0x08, 0x00 });
        return output.ToArray();
    }

    private static void AssertInvalid(byte[] bytes)
    {
        try { KirikiriPbdReader.Read(bytes); }
        catch (InvalidDataException) { return; }
        throw new InvalidOperationException("损坏或超限的 PBD 被接受。");
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
