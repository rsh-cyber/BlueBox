using System.IO;
using BlueBox.Core;

internal static class RubyMarshalReaderTests
{
    internal static void Run(string root, Action<string, Action> test)
    {
        test("Ruby Marshal 4.8 读取整数键、RGSS 字段和双引用表", () =>
        {
            // {1 => MapInfo.new("記録", -150), 257 => MapInfo.new(the_same_string, 0)}
            var result = ReadHex(
                "04087B0769066F3A115250473A3A4D6170496E666F073A0A406E616D6549220BE8A898E98CB2063A064554" +
                "3A0C40706172656E7469FF6A690201016F3B00073B0640073B086900");
            var maps = Fields(result);
            var first = Fields(maps["1"]);
            var second = Fields(maps["257"]);
            Require(maps["1"].ClassName == "RPG::MapInfo" && maps["257"].ClassName == maps["1"].ClassName,
                "类名或类符号链接丢失");
            Require(first["name"].Value is "記録" && second["name"].Value is "記録",
                "字符串编码标记或对象链接未解析");
            Require(first["name"].Offset == 29 && second["name"].Offset == 65, "字符串或链接的物理字节位置错误");
            Require(first["parent"].Value is -150L && second["parent"].Value is 0L, "带符号整数错误");
        });

        test("Ruby Marshal 4.8 处理旧版日文字符串和显式编码引用", () =>
        {
            var items = Items(ReadHex(
                "04085B0A2207835C492207835C063A0D656E636F64696E67221057696E646F77732D33314A" +
                "492208585021063A0645464007492207835C063B004008"));
            Require(items.Select(item => item.Value).SequenceEqual(new[] { "ソ", "ソ", "XP!", "ソ", "ソ" }),
                "无编码字符串、编码名称、ASCII 标记或对象链接处理错误");
        });

        test("Ruby Marshal 4.8 保留符号类型并防止误作字符串", () =>
        {
            var items = Items(ReadHex("04085B07493A08E78CAB063A0645543B00"));
            Require(items.Count == 2 && items.All(item => item.ClassName == "Symbol" && item.Value is null),
                "符号值被投影成静态文本参数");
        });

        test("Ruby Marshal 4.8 读取原始标量和小端整数", () =>
        {
            var items = Items(ReadHex("04085B0E305446690069FF0069FEFF7F6904FFFFFF7F6C2B080000000001006609312E3235"));
            object?[] expected = [null, true, false, 0L, -256L, -32769L, 2147483647L, 4294967296L, 1.25d];
            Require(items.Select(item => item.Value).SequenceEqual(expected), "标量、扩展整数或小端字节顺序错误");
        });

        test("Ruby Marshal 4.8 读取 RGSS1 旧式浮点尾数", () =>
        {
            // Ruby 1.8 could append the low bits of the normalized IEEE mantissa after a zero marker.
            var result = ReadHex("0408660B312E323500FF");
            Require(result.Value is double number && number == 1.250000000014495,
                "旧式浮点尾数未恢复");
        });

        test("Ruby Marshal 4.8 保留哈希默认值引入的引用槽", () =>
        {
            var items = Items(ReadHex("04085B077D066906542206784007"));
            Require(Fields(items[0])["1"].Value is true && items[1].Value is "x",
                "哈希默认值改变了后续对象引用编号");
        });

        test("Ruby Marshal 4.8 检查 Table、Tone、Color 的 RGSS 载荷", () =>
        {
            const string table = "753A0A5461626C651F0300000001000000010000000300000003000000040005000600";
            string channels = new('0', 64);
            var items = Items(ReadHex("04085B09" + table + "753A09546F6E6525" + channels +
                "753A0A436F6C6F7225" + channels + "4006"));
            Require(items.Select(item => item.ClassName).SequenceEqual(new[] { "Table", "Tone", "Color", "Table" }) &&
                items.All(item => item.Value is null), "RGSS 不透明对象形状或引用错误");
            RejectHex("0408" + table.Replace("030000000400", "040000000400", StringComparison.Ordinal), "Table 单元数冲突");
            RejectHex("0408753A09546F6E650600", "Tone 载荷长度错误");
            RejectHex("0408753A0A436F6C6F7225000000000000F87F" + new string('0', 48), "Color 分量非有限");
        });

        test("Ruby Marshal 4.8 拒绝未知、歧义或损坏的结构", () =>
        {
            (string Bytes, string Reason)[] inputs =
            [
                ("040730", "错误的版本"),
                ("04083030", "尾随对象"),
                ("0408220841", "截断字符串"),
                ("04085BFA", "负数数组长度"),
                ("040869047F", "截断整数"),
                ("04084000", "无效的对象链接"),
                ("04085B064000", "自引用对象"),
                ("04083B00", "无效的符号链接"),
                ("0408492207835C063A064554", "标记为 UTF-8 的非法字节"),
                ("0408492207835C063A064546", "标记为 ASCII 的非法字节"),
                ("040849220641063A0D656E636F64696E672208666F6F", "不支持的字符串编码"),
                ("040849220641063A0D656E636F64696E673A0A5554462D38", "符号不能冒充编码名称字符串"),
                ("040849220641073A0645543B0046", "重复的字符串编码"),
                ("04086F3A0B4F626A65637400", "非 RPG 数据对象"),
                ("04086F3A0A5250473A3A00", "不完整的 RPG 类名"),
                ("04086F3A0B5250473A3A58063A066130", "缺少 @ 的实例变量"),
                ("04086F3A0B5250473A3A58073A074061303B0630", "重复的实例变量"),
                ("04087B07690630690630", "重复的 Map ID"),
                ("04087B0622063130", "字符串不能冒充数值键"),
                ("0408753A094576696C00", "未知的 _dump 载荷"),
                ("0408553A094576696C30", "未知的 marshal_dump 对象")
            ];
            foreach (var (bytes, reason) in inputs)
                RejectHex(bytes, reason);
        });

        test("Ruby Marshal 4.8 限制输入字节、序列节点和解析深度", () =>
        {
            var bytes = new byte[32 * 1024 * 1024 + 1];
            bytes[0] = 4;
            bytes[1] = 8;
            Array.Fill(bytes, (byte)'0', 2, bytes.Length - 2);
            Reject(bytes, "输入超出字节预算");

            var array = new byte[7 + 1_000_001];
            Convert.FromHexString("04085B0341420F").CopyTo(array, 0);
            Array.Fill(array, (byte)'0', 7, array.Length - 7);
            Reject(array, "输入超出节点预算");

            var nested = new List<byte> { 4, 8 };
            for (int index = 0; index < 65; index++)
                nested.AddRange([(byte)'[', 6]);
            nested.Add((byte)'0');
            Reject(nested.ToArray(), "输入超出嵌套预算");
        });

        test("Ruby Marshal 4.8 按已读取的节点分配嵌套容器", () =>
        {
            // Every count fits the remaining stream by itself. No container completes its first entry.
            const int nesting = 24;
            const int entryCount = 16_384;
            (string Shape, string Prefix)[] shapes =
            [
                ("数组", "5B020040"),
                ("哈希", "7B0200406906"),
                ("RPG 对象", "6F3A0B5250473A3A580200403A074061"),
            ];
            ReadHex("04085B00");
            var oversized = new List<string>();
            foreach (var (shape, encodedPrefix) in shapes)
            {
                byte[] prefix = Convert.FromHexString(encodedPrefix);
                int invalidOffset = 2 + nesting * prefix.Length;
                byte[] bytes = new byte[invalidOffset + 1 + 3 * entryCount];
                bytes[0] = 4;
                bytes[1] = 8;
                for (int offset = 2; offset < invalidOffset; offset += prefix.Length)
                    prefix.CopyTo(bytes, offset);
                bytes[invalidOffset] = (byte)'?';

                long startingBytes = GC.GetAllocatedBytesForCurrentThread();
                Reject(bytes, shape);
                long allocated = GC.GetAllocatedBytesForCurrentThread() - startingBytes;
                if (allocated >= 256 * 1024)
                    oversized.Add($"{shape} {allocated:N0} 字节");
            }
            Require(oversized.Count == 0, $"嵌套容器分配过多（{string.Join("，", oversized)}）。");
        });

        test("Ruby Marshal 4.8 限制共享引用展开的大小和深度", () =>
        {
            Reject(Aliases(22, 2), "对象引用重复导致展开超出节点预算");
            Reject(Aliases(70, 1), "引用链导致展开超出嵌套预算");
        });

        test("Ruby Marshal 4.8 限制共享字符串展开的文本长度", () =>
        {
            // One 1 MiB string and 32 aliases. The stream is small but the projected text is not.
            const int textSize = 1024 * 1024;
            byte[] header = Convert.FromHexString("04085B262203000010");
            var bytes = new byte[header.Length + textSize + 64];
            header.CopyTo(bytes, 0);
            Array.Fill(bytes, (byte)'a', header.Length, textSize);
            for (int index = header.Length + textSize; index < bytes.Length; index += 2)
            {
                bytes[index] = (byte)'@';
                bytes[index + 1] = 6;
            }
            Reject(bytes, "引用字符串展开超出文本预算");
        });

        test("Ruby Marshal 4.8 响应取消", () =>
        {
            try
            {
                RubyMarshalReader.Read(Convert.FromHexString("040830"), new CancellationToken(canceled: true));
            }
            catch (OperationCanceledException)
            {
                return;
            }
            throw new InvalidDataException("已取消的读取仍然返回结果");
        });
    }

    private static byte[] Aliases(int count, byte repetitions)
    {
        var bytes = new List<byte> { 4, 8, (byte)'[', (byte)(count + 5), (byte)'"', 6, (byte)'x' };
        for (int index = 1; index < count; index++)
        {
            bytes.AddRange([(byte)'[', (byte)(repetitions + 5)]);
            for (int alias = 0; alias < repetitions; alias++)
                bytes.AddRange([(byte)'@', (byte)(index + 5)]);
        }
        return bytes.ToArray();
    }

    private static IReadOnlyList<RpgDataNode> Items(RpgDataNode node) =>
        node.Value as IReadOnlyList<RpgDataNode> ?? throw new InvalidDataException("Ruby 数据应为数组");

    private static IReadOnlyDictionary<string, RpgDataNode> Fields(RpgDataNode node) =>
        node.Value as IReadOnlyDictionary<string, RpgDataNode> ?? throw new InvalidDataException("Ruby 数据应为字典");

    private static RpgDataNode ReadHex(string bytes) => RubyMarshalReader.Read(Convert.FromHexString(bytes), default);

    private static void RejectHex(string bytes, string context) => Reject(Convert.FromHexString(bytes), context);

    private static void Reject(byte[] bytes, string context)
    {
        try
        {
            RubyMarshalReader.Read(bytes, default);
        }
        catch (InvalidDataException)
        {
            return;
        }
        throw new InvalidDataException($"读取器接受了应拒绝的 Ruby 数据（{context}）。");
    }

    private static void Require(bool condition, string message)
    {
        if (!condition)
            throw new InvalidDataException(message);
    }
}
