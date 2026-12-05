using System.IO;
using System.Text;
using System.Text.Json;
using BlueBox.Core;

internal static class Task049Xp3BudgetTests
{
    private const int MiB = 1024 * 1024;
    private const long PayloadOffset = 64 * 1024;

    internal static void Run(string root, Action<string, Action> test)
    {
        test("TASK-049 XP3 大条目扫描跳过载荷，提取时拒绝尾部 Adler32 损坏", () =>
        {
            string source = Directory.CreateDirectory(Path.Combine(root, "xp3-budget-large")).FullName;
            string archive = Path.Combine(source, "data.xp3");
            const long length = 65 * MiB;
            WriteArchive(archive, corruptTail: true, ("large.bin", length));

            GameCandidate candidate;
            using (var guard = File.OpenRead(archive))
            {
                guard.Lock(PayloadOffset, length);
                try
                {
                    // The directory is before the locked range. A second handle proves that payload reads fail.
                    using var reader = File.OpenRead(archive);
                    reader.Position = PayloadOffset;
                    try
                    {
                        reader.ReadByte();
                        throw new Exception("测试未能锁住 XP3 载荷字节。");
                    }
                    catch (IOException) { }

                    var probe = Xp3Archive.Inspect(archive, 0);
                    if (probe is not { DirectoryEntries: 1, ContentEntries: 1, RejectedEntries: 0, Sampled: 0, Verified: 0 } ||
                        !probe.Warning.Contains("抽验预算", StringComparison.Ordinal))
                        throw new Exception(probe.Warning);

                    candidate = new GameScanner().Scan(source).Candidates.Single(c => c.EngineId == "kirikiri");
                    if (!candidate.CanStart || candidate.CanExtract || candidate.PackageCoverage.Single() is not
                        { DirectoryReadable: true, DirectoryEntries: 1, ContentEntries: 1, Sampled: 0, VerifiedContent: 0 })
                        throw new Exception("延期校验的 XP3 目录未作为可启动的提取候选保留。");
                }
                finally
                {
                    guard.Unlock(PayloadOffset, length);
                }
            }

            string output = Path.Combine(root, "xp3-budget-large-output");
            var project = new ExtractionService().Extract(candidate, output);
            var report = DataJson.Load<JsonElement>(Path.Combine(output, "诊断", "提取模块报告.json"));
            var rejection = report.GetProperty("rejectedEntries").EnumerateArray().Single();
            if (project.Assets.Count != 0 || project.Document.PackageCoverage.Single() is not
                { Attempted: true, Exported: 0, Unexported: 1 } ||
                rejection.GetProperty("name").GetString() != "large.bin" ||
                rejection.GetProperty("stage").GetString() != "payload" ||
                rejection.GetProperty("reason").GetString()?.Contains("Adler32", StringComparison.Ordinal) != true)
                throw new Exception("正式提取未完整校验延期载荷或未记录校验失败。");
        });

        test("TASK-049 XP3 多个中等条目共用载荷抽验预算", () =>
        {
            string folder = Directory.CreateDirectory(Path.Combine(root, "xp3-budget-aggregate")).FullName;
            string archive = Path.Combine(folder, "data.xp3");
            const long length = 12 * MiB;
            WriteArchive(archive, corruptTail: false,
                Enumerable.Range(0, 8).Select(i => ($"asset-{i}.bin", length)).ToArray());

            var probe = Xp3Archive.Inspect(archive, 0);
            if (probe is not { DirectoryEntries: 8, ContentEntries: 8, RejectedEntries: 0, Sampled: >= 1 and <= 5 } ||
                probe.Verified != probe.Sampled || !probe.Warning.Contains("抽验预算", StringComparison.Ordinal))
                throw new Exception(probe.Warning);
        });

        test("TASK-049 XP3 单次 Adler32 读取恰好用完预算仍可确认有效条目", () =>
        {
            string folder = Directory.CreateDirectory(Path.Combine(root, "xp3-budget-fits")).FullName;
            string archive = Path.Combine(folder, "data.xp3");
            WriteArchive(archive, corruptTail: false, ("fits.bin", 64 * MiB));

            var probe = Xp3Archive.Inspect(archive, 0);
            if (probe is not { DirectoryEntries: 1, ContentEntries: 1, Sampled: 1, Verified: 1, VerifiedContent: 1 } ||
                !new GameScanner().Scan(folder).Candidates.Single().CanExtract)
                throw new Exception(probe.Warning);
        });

        test("TASK-049 XP3 原始校验不符且次读超出预算时延期校验", () =>
        {
            string folder = Directory.CreateDirectory(Path.Combine(root, "xp3-budget-retry")).FullName;
            string archive = Path.Combine(folder, "data.xp3");
            WriteArchive(archive, corruptTail: true, ("retry.bin", 40 * MiB));

            var probe = Xp3Archive.Inspect(archive, 0);
            if (probe is not { DirectoryEntries: 1, ContentEntries: 1, Sampled: 1, Verified: 0, RejectedEntries: 0 } ||
                !probe.Warning.Contains("抽验预算", StringComparison.Ordinal) ||
                probe.Warning.Contains("抽验失败", StringComparison.Ordinal))
                throw new Exception(probe.Warning);
        });

        test("TASK-049 默认提取优先选择延期 XP3，保留已验证和显式入口优先级", () =>
        {
            string source = Path.Combine(root, "xp3-budget-mixed");
            string bad = Directory.CreateDirectory(Path.Combine(source, "first-broken")).FullName;
            string deferred = Directory.CreateDirectory(Path.Combine(source, "second-deferred")).FullName;
            string unknown = Directory.CreateDirectory(Path.Combine(source, "third-unknown")).FullName;
            File.WriteAllBytes(Path.Combine(unknown, "data.unknown"), new byte[70_000]);
            WriteArchive(Path.Combine(bad, "broken.xp3"), corruptTail: true, ("bad.bin", 1024));
            const long length = 65 * MiB;
            WriteArchive(Path.Combine(deferred, "data.xp3"), corruptTail: false, ("startup.tjs", 16), ("large.bin", length));

            var commands = new AgentCommands(root);
            var scan = JsonSerializer.SerializeToElement(commands.Scan(source).Data, DataJson.Options);
            var entries = scan.GetProperty("entrances").EnumerateArray().ToArray();
            int unknownIndex = entries.Single(entry => entry.GetProperty("engineId").GetString() == "unknown")
                .GetProperty("index").GetInt32();
            var deferredEntry = entries.Single(entry => entry.GetProperty("root").GetString() == deferred);
            if (deferredEntry.GetProperty("canExtract").GetBoolean() || !deferredEntry.GetProperty("canStart").GetBoolean())
                throw new Exception("延期 XP3 应保留可启动状态和未验证状态。");

            string output = Path.Combine(root, "xp3-budget-mixed-output");
            var result = Extract(commands, source, output);
            if (result.GetProperty("engine").GetString() != "kirikiri" ||
                result.GetProperty("entrance").GetInt32() != deferredEntry.GetProperty("index").GetInt32())
                throw new Exception("默认提取未选中延期 XP3 目录：" + result);
            var project = ProjectRepository.Open(output);
            var large = project.Assets.Single(asset => asset.Name == "large.bin");
            if (new FileInfo(large.RawPath).Length != length || project.Document.PackageCoverage.Single() is not
                { Attempted: true, DirectoryReadable: true, VerifiedContent: 0, ExportedContent: 1 })
                throw new Exception("默认提取未验证并导出完整的 XP3 大载荷。");

            var explicitResult = Extract(commands, source, Path.Combine(root, "xp3-budget-explicit-output"), unknownIndex);
            if (explicitResult.GetProperty("engine").GetString() != "unknown")
                throw new Exception("显式入口未覆盖默认选择。");

            string verified = Directory.CreateDirectory(Path.Combine(source, "fourth-verified")).FullName;
            WriteArchive(Path.Combine(verified, "verified.xp3"), corruptTail: false, ("verified.bin", 1024));
            string verifiedOutput = Path.Combine(root, "xp3-budget-verified-output");
            Extract(commands, source, verifiedOutput);
            if (ProjectRepository.Open(verifiedOutput).Assets.Single().Name != "verified.bin")
                throw new Exception("已通过载荷抽验的入口应优先于延期 XP3。");
        });
    }

    private static JsonElement Extract(AgentCommands commands, string source, string output, int? entrance = null)
    {
        var result = commands.ExtractAsync(source, output, compose: false, entrance: entrance, enableSemantic: false)
            .GetAwaiter().GetResult();
        return JsonSerializer.SerializeToElement(result.Data, DataJson.Options);
    }

    private static void WriteArchive(string path, bool corruptTail, params (string Name, long Length)[] entries)
    {
        using var index = new MemoryStream();
        using var directory = new BinaryWriter(index);
        // Entries share zero-filled storage. Adler32(zeroes) has A=1 and B=length mod 65521.
        foreach (var (name, length) in entries)
        {
            uint adler = ((uint)(length % 65521) << 16) | 1;
            WriteChunk(directory, "File", row =>
            {
                WriteChunk(row, "info", fields =>
                {
                    fields.Write(0u);
                    fields.Write(length);
                    fields.Write(length);
                    fields.Write((ushort)name.Length);
                    fields.Write(Encoding.Unicode.GetBytes(name));
                });
                WriteChunk(row, "segm", fields =>
                {
                    fields.Write(0u);
                    fields.Write(PayloadOffset);
                    fields.Write(length);
                    fields.Write(length);
                });
                WriteChunk(row, "adlr", fields => fields.Write(adler));
            });
        }

        using var file = File.Create(path);
        using var output = new BinaryWriter(file);
        output.Write("XP3\r\n \n\u001a"u8);
        output.Write((byte)0x8b);
        output.Write((byte)0x67);
        output.Write((byte)1);
        output.Write(19L);
        output.Write((byte)0);
        output.Write(index.Length);
        output.Write(index.ToArray());
        file.SetLength(PayloadOffset + entries.Max(entry => entry.Length));
        if (corruptTail)
        {
            file.Position = file.Length - 1;
            file.WriteByte(1);
        }
    }

    private static void WriteChunk(BinaryWriter output, string tag, Action<BinaryWriter> write)
    {
        using var body = new MemoryStream();
        using var fields = new BinaryWriter(body);
        write(fields);
        output.Write(Encoding.ASCII.GetBytes(tag));
        output.Write(body.Length);
        output.Write(body.ToArray());
    }
}
