using System.IO;
using System.Text;
using BlueBox.Core;

internal static class YpfTests
{
    // Name and stored-data digests were computed separately from the reader.
    internal sealed record Row(string Name, byte Code, uint NameHash, int Length, bool Packed, string Payload, uint PayloadHash);
    internal static readonly Row Script=new(@"stage\start.ybn",0xe4,0x44d609ee,23,true,
        "eJxzVCjOTczJUShOLsosKFFIy6woKS1K1QMAYzIIhQ==",0x6d1cb133);
    private static readonly Row Audio=new(@"voice\a.ogg",0xf0,0x0e4bd888,18,false,
        "T2dnUy1maXh0dXJlLWJ5dGVz",0xefbc1cd0);
    private static readonly Row CrcScript = Script with { Code = 0xf0, NameHash = 0x5e7456ca, PayloadHash = 0xcf3f0b99 };
    private static readonly Row CrcAudio = Audio with { Code = 0xf6, NameHash = 0x0fc44ebe, PayloadHash = 0x3fe906f9 };

    internal static string WriteArchive(string directory, uint version, params Row[] rows) =>
        WriteVariant(directory, version, 8, false, 0xff, [], rows);

    private static string WriteVariant(string directory, uint version, int offsetBytes, bool directorySizeOnly, byte nameKey,
        byte[] extra, params Row[] rows)
    {
        Directory.CreateDirectory(directory);
        string path=Path.Combine(directory,"resource.data");
        using var output=File.Create(path);
        using var w=new BinaryWriter(output);
        int indexEnd=32+rows.Sum(r=>19+offsetBytes+extra.Length+r.Name.Length);
        w.Write("YPF\0"u8);w.Write(version);w.Write(rows.Length);w.Write(directorySizeOnly ? indexEnd-32 : indexEnd);w.Write(new byte[16]);
        long offset=indexEnd;
        foreach(var row in rows){
            byte[] packed=Convert.FromBase64String(row.Payload);
            w.Write(row.NameHash);w.Write(row.Code);
            foreach(byte b in Encoding.ASCII.GetBytes(row.Name))w.Write((byte)(b^nameKey));
            w.Write((byte)0);w.Write((byte)(row.Packed?1:0));w.Write(row.Length);w.Write(packed.Length);
            if (offsetBytes == 4) w.Write(checked((uint)offset));
            else w.Write(offset);
            w.Write(extra);
            w.Write(row.PayloadHash);
            offset+=packed.Length;
        }
        foreach(var row in rows)w.Write(Convert.FromBase64String(row.Payload));
        return path;
    }

    internal static void Run(string root, Action<string,Action> test)
    {
        test("YPF 从内容发现改名封包，验证名称边界、zlib 和散装媒体",()=>{
            string folder=Path.Combine(root,"YU-RIS改名样本");
            WriteArchive(folder,0x1ea,Script,Audio);
            var candidate=new GameScanner().Scan(folder).Candidates.Single(c=>c.EngineId=="yuris");
            if(!candidate.CanExtract)throw new Exception("未接入 YPF 提取入口。");
            var project=new ExtractionService().Extract(candidate,Path.Combine(root,"YU-RIS结果"));
            string expected="A small script fixture.";
            var script=project.Assets.Single(a=>a.Name.Replace('\\','/')=="stage/start.ybn");
            if(project.Assets.Count!=2||File.ReadAllText(script.RawPath)!=expected||project.Assets.Count(a=>a.Kind=="audio")!=1)
                throw new Exception("YPF 解压/命名与样本不符。");
        });
        test("YPF 损坏载荷单独报告，同包其余条目可导出",()=>{
            string folder=Path.Combine(root,"YU-RIS损坏单项");
            WriteArchive(folder,0x1e1,Script with{PayloadHash=123},Audio);
            var c=new GameScanner().Scan(folder).Candidates.Single(c=>c.EngineId=="yuris");
            var project=new ExtractionService().Extract(c,Path.Combine(root,"YU-RIS部分恢复"));
            if(project.Assets.Count!=1||project.Assets[0].Kind!="audio"||!project.Document.Notes.Any(n=>n.Contains("校验")))
                throw new Exception("YPF 载荷校验或部分恢复错误。");
        });
        test("YPF 不支持的版本与试图穿出目录的索引不会开启提取",()=>{
            string unknown=Path.Combine(root,"YU-RIS未知版本"),invalid=Path.Combine(root,"YU-RIS非法路径");
            WriteArchive(unknown,0x7777,Script);
            WriteArchive(invalid,0x1ea,new Row(@"..\outside.ybn",0xe0,0x3d70310b,8,false,"bm90IHNhZmU=",0x687a78c9));
            foreach(string folder in new[]{unknown,invalid}){
                var c=new GameScanner().Scan(folder).Candidates.Single(c=>c.EngineId=="yuris");
                if(c.CanExtract||c.Warnings.Count==0)throw new Exception("无效索引被误报可用。");
            }
        });
        test("YPF v500 从正常入口提取 32 位目录并校验 CRC32 和存储 Adler-32", () =>
        {
            string game = Path.Combine(root, "ypf-v500");
            WriteVariant(game, 500, 4, false, 0xff, [], CrcScript, CrcAudio);
            var candidate = new GameScanner().Scan(game).Candidates.Single(c => c.EngineId == "yuris");
            if (!candidate.CanExtract) throw new Exception("v500 的 18 字节条目尾未启用提取。");
            var project = new ExtractionService().Extract(candidate, Path.Combine(root, "ypf-v500-export"));
            if (project.Assets.Count != 2 || File.ReadAllText(project.Assets.Single(a => a.Name.EndsWith("start.ybn")).RawPath) != "A small script fixture." ||
                !File.ReadAllBytes(project.Assets.Single(a => a.Name.EndsWith("a.ogg")).RawPath).AsSpan().SequenceEqual("OggS-fixture-bytes"u8))
                throw new Exception("v500 存储与解压结果不一致。");
        });
        test("YPF 经典目录接受相对表长、旧版 Adler-32 与 GARbro 扩展尾", () =>
        {
            var one = CrcScript with { NameHash = 0x316b0616 };
            var two = CrcAudio with { NameHash = 0x1a46043f };
            foreach (var (version, extra) in new (uint, byte[])[] { (200, []), (0xde, [0x23, 0x16, 0x87, 0, 0, 0, 0, 0]) })
            {
                string file = WriteVariant(Path.Combine(root, $"ypf-old-adler-{version}"), version, 4, true, 0xff, extra, one, two);
                CheckEntries(file);
            }
        });
        test("YPF CRC32 旧版按全目录证明名称 XOR 和长度置换", () =>
        {
            string classic = WriteVariant(Path.Combine(root, "ypf-292-other-xor"), 292, 4, true, 0xa7, [], CrcScript, CrcAudio);
            CheckEntries(classic);
            string transition = WriteVariant(Path.Combine(root, "ypf-474-abs32"), 474, 4, false, 0, [], CrcScript, CrcAudio);
            CheckEntries(transition);
        });
        test("YPF 新版本仍可使用经校验的 64 位目录及 Murmur2", () =>
        {
            foreach (uint version in new uint[] { 0x1e1, 0x1ea, 0x1f4, 0x20a })
                CheckEntries(WriteArchive(Path.Combine(root, $"ypf-murmur64-{version}"), version, Script, Audio));
        });
        test("YPF 整包一致校验并拒绝截断、重名、码表冲突和数据越界", () =>
        {
            string Bad(string part, params Row[] rows) => WriteVariant(Path.Combine(root, "ypf-invalid-" + part), 500, 4, false, 0xff, [], rows);
            string truncated = Bad("index", CrcScript, CrcAudio);
            using (var file = File.OpenWrite(truncated))
            using (var writer = new BinaryWriter(file))
            {
                file.Position = 12;
                writer.Write(32 + 23 * 2 + 15 + 11 - 1);
            }
            string badOffset = WriteArchive(Path.Combine(root, "ypf-invalid-u64"), 0x1ea, Script, Audio);
            using (var file = File.OpenWrite(badOffset))
            using (var writer = new BinaryWriter(file))
            {
                file.Position = 32 + 5 + 15 + 14;
                writer.Write(1u);
            }
            string[] invalid = [truncated, badOffset,
                Bad("hash", CrcScript with { NameHash = 0xdeadbeef }, CrcAudio),
                Bad("mixed", CrcScript, CrcAudio with { NameHash = Audio.NameHash }),
                Bad("duplicate", CrcScript, CrcScript),
                Bad("same-code", CrcScript, CrcAudio with { Code = CrcScript.Code }),
                Bad("same-length", CrcScript, CrcScript with { Name = @"stage\other.ybn", NameHash = 0x108b65ff, Code = 0xe1 })];
            foreach (string path in invalid)
            {
                var (count, warning) = YpfArchive.Probe(path, default);
                if (count != 0 || string.IsNullOrWhiteSpace(warning) || YpfArchive.Read(path, [], default).Any())
                    throw new Exception($"目录异常仍可读取 {Path.GetFileName(Path.GetDirectoryName(path))}。");
            }
        });
        test("YPF Adler-32 以存储字节为准，单个坏载荷保留其他成员", () =>
        {
            string path = WriteVariant(Path.Combine(root, "ypf-adler-bad-data"), 500, 4, false, 0xff, [],
                CrcScript with { PayloadHash = 0x63320885 }, CrcAudio);
            var warnings = new List<string>();
            var slices = YpfArchive.Read(path, warnings, default).ToArray();
            if (YpfArchive.Probe(path, default).Count != 2 || slices is not [{ Name: "voice/a.ogg" }] ||
                warnings.Count != 1 || !warnings[0].Contains("校验")) throw new Exception("存储校验错误或未按项保留完整载荷。");
        });
        test("YPF 拒绝同一相对路径既是文件又是父目录", () =>
        {
            var file = CrcAudio with { Name = "folder", Code = 0xf9, NameHash = 0xeca209cd };
            var child = CrcAudio with { Name = @"folder\item.bin", Code = 0xf0, NameHash = 0x6e897909 };
            foreach (bool parentFirst in new[] { true, false })
            {
                string path = WriteVariant(Path.Combine(root, $"ypf-file-parent-{parentFirst}"), 500, 4, false, 0xff, [],
                    parentFirst ? [file, child] : [child, file]);
                var result = YpfArchive.Probe(path, default);
                if (result.Count != 0 || YpfArchive.Read(path, [], default).Any())
                    throw new Exception("文件和父目录冲突导致实际输出不可写。");
            }
        });
        test("YPF 拒绝带多个扩展名的 Windows 保留设备名", () =>
        {
            string path = WriteVariant(Path.Combine(root, "ypf-reserved-device"), 500, 4, false, 0xff, [],
                CrcAudio with { Name = "NUL.tar.gz", Code = 0xf5, NameHash = 0xe7e4b9aa });
            if (YpfArchive.Probe(path, default).Count != 0 || YpfArchive.Read(path, [], default).Any())
                throw new Exception("Windows 保留设备名被误报为可写的资源相对路径。");
        });
        test("YPF 旧版未压缩条目的 Adler-32 跨读取分块保持连续", () =>
        {
            var bytes = Enumerable.Range(0, 131081).Select(index => (byte)(index % 251)).ToArray();
            string path = WriteVariant(Path.Combine(root, "ypf-adler-stream"), 292, 4, true, 0xff, [],
                CrcAudio with { Length = bytes.Length, Payload = Convert.ToBase64String(bytes), PayloadHash = 0x3c95fcdd });
            var warnings = new List<string>();
            if (YpfArchive.Read(path, warnings, default).ToArray() is not [{ Decoded: null } slice] ||
                slice.Length != bytes.Length || warnings.Count != 0) throw new Exception("Adler-32 分块结果与独立样本不一致。");
        });
        test("YPF 扩展即使相同也须验证 MPEG-1/2 PS 包头", () =>
        {
            string folder = Path.Combine(root, "ypf-mpeg");
            Directory.CreateDirectory(folder);
            byte[] mpeg1 = Convert.FromHexString("000001BA2100010001800001000001BB00068000010021FF000001E00000FFFF");
            byte[] mpeg2 = Convert.FromHexString("000001BA440004000401000003F8000001BB00068000010021FF000001E00000FFFF");
            foreach (byte[] bytes in new[] { mpeg1, mpeg2 })
            {
                string path = Path.Combine(folder, $"clip-{bytes[4]:X}.ypf");
                File.WriteAllBytes(path, bytes);
                var slices = YpfArchive.Read(path, [], default).ToArray();
                if (YpfArchive.Probe(path, default).Count != 1 || slices is not [{ Offset: 0, Decoded: null } clip] ||
                    clip.Length != bytes.Length || !clip.Name.EndsWith(".mpg")) throw new Exception("MPEG-PS 未按原流导出。");
                bytes[6] = 0;
                File.WriteAllBytes(path, bytes);
                if (YpfArchive.Probe(path, default).Count != 0) throw new Exception("缺少分隔标志位的内容被误报为 MPEG-PS。");
            }
        });
        test("YPF MPEG-PS 的扫描签名和提取使用相同的探针边界", () =>
        {
            byte[] truncated = Convert.FromHexString("000001BA2100010001800001000001BB0006");
            if (YpfArchive.IsMpegPack(truncated)) throw new Exception("只有部分包头的来源被误报为可读取媒体。");
        });
    }

    private static void CheckEntries(string path)
    {
        var (count, warning) = YpfArchive.Probe(path, default);
        var warnings = new List<string>();
        var rows = YpfArchive.Read(path, warnings, default).ToArray();
        if (count != 2 || warning.Length > 0 || warnings.Count != 0 || rows is not [{ Name: "stage/start.ybn", Decoded: { } script }, { Name: "voice/a.ogg" }] ||
            !script.AsSpan().SequenceEqual("A small script fixture."u8)) throw new Exception($"经独立校验的目录未读取 {warning}。");
    }
}
