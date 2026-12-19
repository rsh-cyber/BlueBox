using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace BlueBox.Core;

// Offsets always address the expanded original. Container offsets stay in AssetRecord.SourceBinding.
public sealed record ScriptSpan([property: System.Text.Json.Serialization.JsonRequired] int Offset, int Length, string Sha256, bool Swap16 = false);
public sealed record ScriptMapEntry(int SourceLine, string Kind, string Text, ScriptSpan[] Spans);
public sealed record ScriptMap(string SourceScript, string SourceSha256, string WitnessScript, string WitnessSha256,
    string ParserSha256, string OffsetBasis, string Encoding, ScriptMapEntry[] Entries);
public sealed record ScriptMappingReview(string State, int Sources, int Records, int Messages, int Choices,
    int ByteDecoded, int ExternalOnly, int OtherRecords, string? Problem = null)
{
    public bool IndependentlyReproduced => false;
    public string Scope => "按展开原件的区段和见证行核对。外部字形转换仅自报。解码语义、全量覆盖、人物与语音须另核。";
}

internal static partial class ExternalIngest
{
    internal static ScriptMappingReview ReadStageMaps(string stage, CancellationToken token)
    {
        string path = AgentPaths.Input(SafeFiles.Child(stage, ManifestName), directory: false);
        var manifest = ReadJson<Manifest>(path, 16 * 1024 * 1024);
        if (manifest.SchemaVersion != 1 || manifest.ScriptMaps is not { Length: > 0 })
            throw new InvalidDataException("暂存清单需要 schemaVersion 1 和非空 scriptMaps。");
        var scan = ReadStaging(stage, path, null, manifest, string.Empty, token);
        return scan.BinaryMappings!;
    }

    private static void ValidateMapSources(ExternalAssetInput[] candidates, List<ExternalDialogueInput> dialogue,
        ScriptMap[] maps, ScriptWitness[]? ordinary, ref DialogueReview review)
    {
        if (maps.Length is < 1 or > 4096)
            throw new InvalidDataException("scriptMaps 需要 1 到 4096 组映射。没有编译映射时请省略该字段。");
        var files = candidates.ToDictionary(item => item.Path, Names);
        var declared = dialogue.Select(item => item.SourceScript?.Replace('\\','/')).OfType<string>().ToHashSet(Names);
        var rules = (ordinary ?? []).Select(item => item.SourceScript.Replace('\\','/')).ToHashSet(Names);
        foreach (var map in maps)
        {
            if (map?.SourceScript is null || map.WitnessScript is null ||
                !files.TryGetValue(map.SourceScript.Replace('\\','/'), out var source) ||
                !files.TryGetValue(map.WitnessScript.Replace('\\','/'), out var witness) ||
                source.TextRole is "reference-list" or "frame-description" ||
                witness.TextRole is "reference-list" or "frame-description" || declared.Contains(witness.Path) ||
                rules.Contains(witness.Path))
                throw new InvalidDataException("scriptMaps 必须引用保留的原件和独立见证。请把编译见证与 dialogue、scriptWitnesses 的普通来源分开。");
        }
        declared.ExceptWith(rules);
        if (declared.Count > 0)
            review = review with { Issues = [.. review.Issues, new("missing-ordinary-witness", "scriptWitnesses",
                "混合入库须保留普通台词的源剧本规则，不能用编译映射代替。", declared.Count, SourceScript: declared.First())] };
    }
}

internal static partial class ScriptMapAudit
{
    internal static object Probe(string stage, CancellationToken token)
    {
        stage = AgentPaths.Input(stage, directory: true);
        var review = ExternalIngest.ReadStageMaps(stage, token);
        return new { mode = "script-map", review, review.Scope };
    }
    private static readonly StringComparer Names = StringComparer.OrdinalIgnoreCase;
    internal static ScriptMappingReview CheckStage(ScriptMap[] maps, string root, CancellationToken token) =>
        Check(maps, root, null, null, token);

    internal static bool HasWitnessOverlap(ScriptMap[]? maps, ScriptWitness[]? rules)
    {
        if (maps == null || rules == null) return false;
        var ordinary = rules.Select(item => item.SourceScript.Replace('\\','/')).ToHashSet(Names);
        return maps.Any(map => map?.WitnessScript != null && ordinary.Contains(map.WitnessScript.Replace('\\','/')));
    }
    private static InvalidDataException Invalid(string message) => new("scriptMaps " + message);

    private static string Relative(string name)
    {
        if (string.IsNullOrWhiteSpace(name) || name.Length > 2048 || Path.IsPathRooted(name) ||
            name.Any(char.IsControl) || name.Contains(':') ||
            name.Replace('\\','/').Split('/').Any(s => s is "" or "." or ".."))
            throw Invalid("原件和见证必须使用项目内相对路径。");
        return name.Replace('\\','/');
    }

    // Stage filenames cannot vouch for the file type. Never promote the extraction report itself.
    private static bool IsReport(ReadOnlySpan<byte> bytes)
    {
        if (bytes.StartsWith(Encoding.UTF8.Preamble)) bytes = bytes[Encoding.UTF8.Preamble.Length..];
        if (bytes.TrimStart(" \n\r\t"u8) is not [(byte)'{', ..]) return false;
        try
        {
            var reader = new Utf8JsonReader(bytes);
            while (reader.Read())
                if (reader.CurrentDepth == 1 && reader.TokenType == JsonTokenType.PropertyName &&
                    (reader.ValueTextEquals("schemaVersion"u8) || reader.ValueTextEquals("scriptMaps"u8) ||
                     reader.ValueTextEquals("files"u8) || reader.ValueTextEquals("assets"u8)))
                    return true;
        }
        catch (JsonException) { /* Arbitrary opcodes may also start with a brace. */ }
        return false;
    }

    private static string LineKind(ScriptMapEntry entry, ScriptMap map) => entry.Kind switch
    {
        "system" or "menu" => "system-text",
        "message" or "choice" when map.Encoding == "external" => "technical-text",
        "message" => "script-text",
        "choice" => "choice",
        "page" or "variable" or "unsupported" => "",
        _ => throw Invalid("记录类型无效。")
    };

    private static ScriptMappingReview Check(ScriptMap[] maps, string root, ProjectSession? project,
        IList<DialogueLine>? append, CancellationToken token, int existing = 0)
    {
        if (maps.Length is < 1 or > 4096) throw Invalid("需提供 1 到 4096 组映射。");
        var assets = project?.Assets.ToLookup(a => a.Id, Names);
        var prior = project?.Lines.ToLookup(row => row.SourceScript, Names);
        var last = new Dictionary<string, int>(Names);
        var seenWitnesses = new HashSet<string>(Names);
        var usedIds = project?.Lines.Select(line => line.Id).ToHashSet(Names);
        int count = 0, messages = 0, choices = 0, decoded = 0, external = 0;
        long remaining = 256L * 1024 * 1024;

        byte[] Load(string id, string digest, bool witness)
        {
            string path;
            if (assets == null)
                path = AgentPaths.SourceMember(root, id, allowAbsolute: false);
            else
            {
                var found = assets[id].Take(2).ToArray();
                if (found.Length != 1 || !Names.Equals(found[0].Sha256, digest))
                    throw Invalid("原件或见证未唯一登记或指纹有误。");
                var asset = found[0];
                if (asset.ExternalReview is { IsMetadata: true } or { HasConflict: true } ||
                    (witness ? asset.ExternalMediaFormat != "script-text" || asset.Error.Length > 0 :
                        asset.Kind != "other" && asset.ExternalMediaFormat != "script-binary"))
                    throw Invalid("需要编译原件和可读文本见证，不接受媒体、元数据或证据冲突。");
                path = AgentPaths.SourceMember(root, asset.RawPath, allowAbsolute: true);
            }
            ProjectOrganizer.CheckPath(root, path);
            using var input = File.OpenRead(AgentPaths.Input(path, directory: false));
            if (input.Length < 1 || input.Length > (witness ? 16 : 64) * 1024 * 1024 || input.Length > remaining ||
                ExternalMediaProbe.IsExecutable(input, id))
                throw Invalid("原件或见证不可用或超出读取预算。");
            remaining -= input.Length;
            input.Position = 0;
            var bytes = new byte[(int)input.Length];
            input.ReadExactly(bytes);
            if (IsReport(bytes)) throw Invalid("报告和清单不能用作编译脚本证据。");
            if (!Names.Equals(Convert.ToHexString(SHA256.HashData(bytes)), digest))
                throw Invalid("原件或见证哈希不匹配。");
            if (assets == null)
            {
                input.Position = 0;
                var media = ExternalMediaProbe.TryInspect(input,id,digest,token);
                if (witness)
                {
                    var candidate = new AssetRecord { Id = id, Name = id, RawPath = path, StoredSize = bytes.Length,
                        Sha256 = digest, ExternalMediaFormat = "script-text" };
                    if (media?.Format != "script-text" || ExternalAssetEvidence.Measure(candidate,null,null,null,null,token)?.IsMetadata == true)
                        throw Invalid("见证必须是受支持的可读脚本，不接受引用清单和帧描述。");
                }
                else if (media is not null && media.Kind != "other" && media.Format != "script-binary")
                    throw Invalid("需要编译原件。");
            }
            return bytes;
        }

        for (int i = 0; i < maps.Length; i++)
        {
            var map = maps[i];
            token.ThrowIfCancellationRequested();
            if (map == null || map.OffsetBasis != "expanded" || map.ParserSha256 is not { Length: 64 } ||
                !map.ParserSha256.All(char.IsAsciiHexDigit) || map.Entries is not { Length: > 0 } ||
                map.Entries.Length > 200000 - count) throw Invalid("需要 expanded 偏移基准、解析器 SHA-256 和非空的限量记录。");
            string source = Relative(map.SourceScript), witness = Relative(map.WitnessScript);
            if (Names.Equals(source,witness) || Names.Equals(map.SourceSha256, map.WitnessSha256) || !seenWitnesses.Add(witness))
                throw Invalid("见证文件每组独立，不得与原件相同。");
            var original = Load(source, map.SourceSha256, false);
            var textBytes = Load(witness, map.WitnessSha256, true);
            var content = ExternalMediaProbe.DecodeText(textBytes) ?? throw Invalid("见证必须是可读的纯文本。");
            var decoder = map.Encoding switch
            {
                "utf-8" => new UTF8Encoding(false,true),
                "utf-16le" => new UnicodeEncoding(false,true,true),
                "cp932" => Encoding.GetEncoding(932,EncoderFallback.ExceptionFallback,DecoderFallback.ExceptionFallback),
                "external" => (Encoding?)null,
                _ => throw Invalid("encoding 需要 utf-8、utf-16le、cp932 或 external。")
            };
            int next = last.GetValueOrDefault(source);
            int rowNumber = 0;
            using var reader = new StringReader(content);
            var linked = prior?[witness].ToArray() ?? [];
            int index = 0;
            foreach (var entry in map.Entries)
            {
                token.ThrowIfCancellationRequested();
                if (entry is null || entry.SourceLine != ++rowNumber || entry.Spans is not { Length: > 0 and <= 4096 } ||
                    string.IsNullOrWhiteSpace(entry.Text) || entry.Text.Length > 32768 || entry.Text.Any(char.IsControl) ||
                    reader.ReadLine() != entry.Text) throw Invalid("见证行必须从 1 连续排列，逐行与记录完全相同。");
                count++;
                using var payload = new MemoryStream();
                foreach (var range in entry.Spans)
                {
                    if (range == null || range.Offset < next || range.Length < 1 ||
                        range.Offset > original.Length - range.Length || payload.Length + range.Length > 1024 * 1024)
                        throw Invalid("展开区段越界、重叠、逆序或单条超过 1 MiB。");
                    ReadOnlySpan<byte> part = original.AsSpan(range.Offset,range.Length);
                    if (!Names.Equals(Convert.ToHexString(SHA256.HashData(part)),range.Sha256))
                        throw Invalid("区段 SHA-256 不符。");
                    if (range.Swap16)
                    {
                        if (decoder == null || (part.Length & 1) != 0)
                            throw Invalid("swap16 仅适用于指定编码且包含完整双字节单元的区段。");
                        for (int b = 0; b < part.Length; b += 2)
                        {
                            payload.WriteByte(part[b + 1]);
                            payload.WriteByte(part[b]);
                        }
                    }
                    else payload.Write(part);
                    next = range.Offset + range.Length;
                }
                string kind = LineKind(entry,map);
                if (kind.Length == 0) continue;
                if (decoder == null) external++;
                else
                {
                    if (decoder.GetString(payload.GetBuffer(),0,(int)payload.Length) != entry.Text)
                        throw Invalid("声明编码下的原件区段无法复现见证原文。");
                    decoded++;
                }
                if (entry.Kind == "message") messages++;
                if (entry.Kind == "choice") choices++;
                if (project == null) continue;
                int start = entry.Spans[0].Offset;
                if (append == null || i < existing)
                {
                    if (index >= linked.Length || linked[index].SourceLine != rowNumber || linked[index].Original != entry.Text ||
                        linked[index].Kind != kind || linked[index].ScriptOffset != start || linked[index].RawText != entry.Text ||
                        !Names.Equals(linked[index].SourceScope,source) || !Names.Equals(linked[index].ExternalSource?.AssetId,witness) ||
                        !Names.Equals(linked[index].ExternalSource?.Sha256,map.WitnessSha256))
                        throw Invalid("项目文字与映射中的见证行、顺序或指纹不一致。");
                    index++;
                }
                else
                {
                    string id = "script-map/" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(source))) + "/" + start;
                    if (!usedIds!.Add(id)) throw Invalid("来源位置重复。");
                    append.Add(new DialogueLine
                    {
                        Id = id, SourceScript = witness, SourceLine = rowNumber, SourceScope = source, ScriptOffset = start,
                        Original = entry.Text, RawText = entry.Text, Kind = kind,
                        ExternalSource = new(witness,map.WitnessSha256,decoder == null ? "外部自报片段，语义未核" : "源区段与见证文本一致，语义待核")
                    });
                }
            }
            if (index != linked.Length || reader.ReadLine() != null) throw Invalid("存在未登记的见证行或额外文案。");
            last[source] = next;
        }
        return new("mapped", last.Count, count, messages, choices, decoded, external, count - decoded - external);
    }

    internal static int Append(ProjectSession project, ScriptMap[]? additions, CancellationToken token, IReadOnlyList<AssetRecord>? newAssets = null)
    {
        if (additions == null) return 0;
        if (additions.Length == 0 || additions.Any(m => m is null))
            throw Invalid("提供映射时数组及元素不得为空。");
        var co = project.Document.CoExtraction ??= new() { Origin = "patch" };
        var existing = co.ScriptMaps ?? [];
        var added = (newAssets ?? []).ToDictionary(a => a.Name, a => a.Id, Names);
        string Resolve(string id)
        {
            string key = Relative(id);
            return added.GetValueOrDefault(key, key);
        }
        var incoming = additions.Select(m => m with
        {
            SourceScript = Resolve(m.SourceScript), WitnessScript = Resolve(m.WitnessScript)
        }).ToArray();
        var touched = incoming.Select(m => m.WitnessScript).ToHashSet(Names);
        if (project.Lines.Any(line => touched.Contains(line.SourceScript)))
            throw Invalid("见证已有台词，请勿重复提交或同时提交同一见证的 dialogue。");
        ScriptMap[] combined = [.. existing, .. incoming];
        var lines = new List<DialogueLine>();
        Check(combined, project.Root, project, lines, token, existing.Length);
        co.ScriptMaps = combined;
        project.Lines.AddRange(lines);
        return lines.Count;
    }

    internal static ScriptMappingReview Review(ProjectSession project, ScriptMap[] maps, CancellationToken token)
    {
        try { return Check(maps, project.Root, project, null, token); }
        catch (Exception ex) when (ExternalIntake.IsInputFailure(ex))
        {
            return new("conflict", 0, 0, 0, 0, 0, 0, 0, ex.Message);
        }
    }

    internal static ScriptWitness[] Merge(ScriptWitness[]? previous, ScriptWitness[] additions)
    {
        var changed = additions.Select(item => item.SourceScript.Replace('\\', '/')).ToHashSet(Names);
        ScriptWitness[] combined = [.. (previous ?? []).Where(row => !changed.Contains(row.SourceScript.Replace('\\', '/'))), .. additions];
        ScriptWitnessAudit.Validate(combined);
        return combined;
    }
}

