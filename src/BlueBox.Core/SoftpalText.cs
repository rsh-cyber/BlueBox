using System.Text;
using System.Text.Json;
namespace BlueBox.Core;

public sealed class SoftpalText
{
    private const int MaxTextBytes = 128 * 1024 * 1024;
    private const int MaxFileTableBytes = 64 * 1024 * 1024 + 16;
    private const int MaxScriptBytes = 64 * 1024 * 1024;
    private const int MaxMixBytes = 4 * 1024 * 1024;
    private sealed record Value(bool Known, int Number);
    public sealed record Result(int Strings, int Instructions, int Unresolved);
    private static int Arity(int op) => op switch {
        >= 1 and <= 8 => 2, 10 => 2, >= 12 and <= 19 => 2, 23 => 2, >= 26 and <= 28 => 2,
        9 or 11 or 20 => 1, >= 29 and <= 33 => 1, _ => 0
    };
    private static Value Resolve(int raw, Dictionary<int, Value> vars) =>
        ((uint)raw >> 28) == 0 ? new(true, (raw << 4) >> 4) :
        vars.TryGetValue(raw, out var v) ? v : new(false, raw);

    public Result Extract(ProjectSession project, IProgress<WorkProgress>? progress = null, CancellationToken token = default)
    {
        using var protectedWrites = SafeFiles.ProtectProjectWrites(project.Root);
        string Find(string name) => project.Assets.Where(a => a.Name.Equals(name, StringComparison.OrdinalIgnoreCase))
            .OrderBy(a => a.Package.Equals("data.pac", StringComparison.OrdinalIgnoreCase) ? 0 : 1)
            .FirstOrDefault()?.RawPath ?? throw new InvalidDataException("缺少脚本配套文件：" + name);
        byte[] ReadCompanion(string name, int limit) => ReadBounded(Find(name), limit, token) ??
            throw new InvalidDataException(name + " 文件超过读取上限。");
        var text = ReadCompanion("TEXT.DAT", MaxTextBytes);
        if (text.Length < 16 || !text.AsSpan(0, 12).SequenceEqual("_TEXT_LIST__"u8))
            throw new InvalidDataException("TEXT.DAT 不属于当前支持的布局。");
        var count = BitConverter.ToInt32(text, 12);
        if (count < 0 || count > 2_000_000) throw new InvalidDataException("字符串数量无效。");
        var rows = new Dictionary<int, TextRecord>(); var ids = new HashSet<int>(); var p = 16;
        var folder = SafeFiles.CheckWritePath(Path.Combine(project.Root, "文本"));
        string Target(string name) => SafeFiles.CheckWritePath(Path.Combine(folder, name));
        Directory.CreateDirectory(folder);
        using (var json = new StreamWriter(Target("全部字符串.jsonl"), false, new UTF8Encoding(false)))
        using (var plain = new StreamWriter(Target("全部字符串.txt"), false, new UTF8Encoding(true)))
        {
            for (var i = 0; i < count; i++)
            {
                token.ThrowIfCancellationRequested();
                if (p > text.Length - 4) throw new InvalidDataException("字符串记录被截断。");
                var start = p; var id = BitConverter.ToInt32(text, p); p += 4;
                var end = Array.IndexOf(text, (byte)0, p);
                if (end < 0 || !ids.Add(id)) throw new InvalidDataException("字符串未终止或编号重复。");
                var row = new TextRecord { Id = id, Offset = start, Text = DataJson.Japanese.GetString(text, p, end - p) };
                rows.Add(start, row); p = end + 1;
                json.WriteLine(JsonSerializer.Serialize(row, DataJson.LineOptions));
                plain.WriteLine("[" + row.Id.ToString("D5") + " @" + start + "] " + row.Text.Replace("\r", "\\r").Replace("\n", "\\n"));
            }
        }
        if (p != text.Length) throw new InvalidDataException("字符串表存在未解释的尾部。");
        var fileData = ReadCompanion("FILE.DAT", MaxFileTableBytes);
        if (fileData.Length < 16 || !fileData.AsSpan(0, 12).SequenceEqual("_FILE_LIST__"u8))
            throw new InvalidDataException("FILE.DAT 头部无效。");
        var fileCount = BitConverter.ToInt32(fileData, 12);
        if (fileCount < 0 || 16L + fileCount * 32L != fileData.Length) throw new InvalidDataException("资源名称表长度无效。");
        var names = new string[fileCount];
        for (var i = 0; i < fileCount; i++)
        {
            var start = 16 + i * 32; var end = Array.IndexOf(fileData, (byte)0, start, 32); if (end < 0) end = start + 32;
            names[i] = DataJson.Japanese.GetString(fileData, start, end - start);
        }
        DataJson.Save(Path.Combine(folder, "资源名称表.json"), names);
        var assets = project.Assets.GroupBy(a => Path.GetFileNameWithoutExtension(a.Name), StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.ToList(), StringComparer.OrdinalIgnoreCase);
        List<string> AudioPaths(string name)
        {
            if (!assets.TryGetValue(name, out var found)) return [];
            var result = found.Where(a => a.Kind == "audio").Select(a => a.RawPath).ToList();
            foreach (var mix in found.Where(a => a.Name.EndsWith(".mix", StringComparison.OrdinalIgnoreCase)))
            {
                if (ReadBounded(mix.RawPath, MaxMixBytes, token) is not { } bytes || bytes.Length % 32 != 0) continue;
                for (var n = 0; n < bytes.Length; n += 32)
                {
                    var end = Array.IndexOf(bytes, (byte)0, n, 32); if (end < 0) end = n + 32;
                    var member = DataJson.Japanese.GetString(bytes, n, end - n);
                    if (assets.TryGetValue(member, out var members)) result.AddRange(members.Where(a => a.Kind == "audio").Select(a => a.RawPath));
                }
            }
            return result.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        }
        var code = ReadCompanion("SCRIPT.SRC", MaxScriptBytes);
        if (code.Length < 12 || !code.AsSpan(0, 4).SequenceEqual("Sv20"u8)) throw new InvalidDataException("脚本不是已实现的 Sv20。");
        var stack = new List<Value>(); var vars = new Dictionary<int, Value>(); p = 12;
        var instructionCount = 0; var unresolved = 0; project.Lines.Clear();
        string diagnostics = SafeFiles.CheckWritePath(Path.Combine(project.Root, "诊断"));
        Directory.CreateDirectory(diagnostics);
        using var output = new StreamWriter(Target("台词与原语音.jsonl"), false, new UTF8Encoding(false));
        using var reading = new StreamWriter(Target("剧情台词.txt"), false, new UTF8Encoding(true));
        using var pending = new StreamWriter(SafeFiles.CheckWritePath(Path.Combine(diagnostics, "未解析文本调用.jsonl")),
            false, new UTF8Encoding(false));
        while (p < code.Length)
        {
            if (instructionCount % 5000 == 0)
            {
                token.ThrowIfCancellationRequested();
                progress?.Report(new() { Stage = "关联原语音", Message = "读取脚本与资源编号", Current = p, Total = code.Length });
            }
            var address = p;
            if (p > code.Length - 4) throw new InvalidDataException("脚本指令被截断。");
            var word = BitConverter.ToUInt32(code, p); p += 4;
            if ((word >> 16) != 1) throw new InvalidDataException("未识别的指令结构：" + address);
            var op = (int)(word & 0xFFFF); if (op > 0xDC) throw new InvalidDataException("脚本操作码超出当前配置。");
            var size = Arity(op); if (p > code.Length - size * 4) throw new InvalidDataException("脚本参数被截断。");
            var args = new int[size]; for (var i = 0; i < size; i++) { args[i] = BitConverter.ToInt32(code, p); p += 4; }
            instructionCount++;
            if (op == 1) { vars[args[0]] = Resolve(args[1], vars); continue; }
            if (op == 31) { stack.Add(Resolve(args[0], vars)); continue; }
            var message = op == 23 && (args[0] == 0x20002 || args[0] is >= 0x2000F and <= 0x20014);
            var choice = op == 58 || (op == 23 && args[0] == 0x60002);
            if (message || choice)
            {
                Value? bodyValue = null, nameValue = null, voiceValue = null;
                if (message && stack.Count >= 4) { bodyValue = stack[^3]; nameValue = stack[^2]; voiceValue = stack[^1]; }
                if (choice && stack.Count > 0) bodyValue = stack[^1];
                TextRecord? body = null, speaker = null;
                if (bodyValue is { Known: true }) rows.TryGetValue(bodyValue.Number, out body);
                if (nameValue is { Known: true }) rows.TryGetValue(nameValue.Number, out speaker);
                if (body == null)
                {
                    unresolved++;
                    pending.WriteLine(JsonSerializer.Serialize(new { scriptOffset = address, opcode = op, args, stack = stack.ToArray() }, DataJson.LineOptions));
                }
                else
                {
                    var row = new DialogueLine { Id = "SV20:" + address.ToString("X8"), ScriptOffset = address,
                        TextId = body.Id, Original = body.Text, Speaker = speaker?.Text ?? "",
                        Kind = choice ? "choice" : speaker == null ? "narration" : "dialogue",
                        VoiceStatus = choice ? "not-applicable" : "unresolved-parameter" };
                    if (voiceValue is { Known: true })
                    {
                        if (voiceValue.Number <= 0) row.VoiceStatus = "no-voice-sentinel";
                        else if (voiceValue.Number < names.Length)
                        {
                            row.VoiceName = names[voiceValue.Number];
                            if (row.VoiceName.StartsWith("VO", StringComparison.OrdinalIgnoreCase))
                            {
                                row.VoicePaths = AudioPaths(row.VoiceName);
                                row.VoiceStatus = row.VoicePaths.Count > 0 ? "static-resource-reference" : "referenced-resource-missing";
                            }
                        }
                    }
                    project.Lines.Add(row);
                    output.WriteLine(JsonSerializer.Serialize(row, DataJson.LineOptions));
                    reading.WriteLine("[" + row.Id + "] " + (row.Speaker.Length == 0 ? "" : row.Speaker + "：") + row.Original);
                    if (row.VoiceName.Length > 0) reading.WriteLine("  [voice] " + row.VoiceName);
                }
            }
            stack.Clear(); vars.Clear();
        }
        DataJson.Save(Path.Combine(folder, "解析统计.json"), new { strings = count, instructions = instructionCount,
            messages = project.Lines.Count, voiceReferences = project.Lines.Count(l => l.VoicePaths.Count > 0), unresolved,
            scope = "局部静态参数；未执行剧情控制流" });
        return new(count, instructionCount, unresolved);
    }

    private static byte[]? ReadBounded(string path, int maximum, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        using var file = File.OpenRead(path);
        long length = file.Length;
        if (length > maximum) return null;
        var bytes = new byte[(int)length];
        file.ReadExactly(bytes);
        token.ThrowIfCancellationRequested();
        return bytes;
    }
}
