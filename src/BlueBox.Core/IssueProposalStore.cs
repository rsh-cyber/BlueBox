using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace BlueBox.Core;

public sealed class IssueProposalStore
{
    private const int ReportLimit = 32 * 1024 * 1024;
    private const int DraftLimit = 64 * 1024;
    private const int RecordLimit = 256 * 1024;
    private readonly string root;
    private readonly string directory;
    private static readonly JsonSerializerOptions Strict = new(DataJson.LineOptions)
    {
        PropertyNameCaseInsensitive = false,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        AllowDuplicateProperties = false,
        RespectNullableAnnotations = true,
        RespectRequiredConstructorParameters = true,
        MaxDepth = 48
    };
    private static readonly Regex Sensitive = new(
        @"(?:https?|file|ftp):|www\.|(?:\A|[\s(])(?:\.{0,2}[/\\]|~[/\\])\S+|[\\/](?:etc|var|mnt|opt|tmp|Users|home)[\\/]|(?:token|password|api[_-]?key|secret|authorization)\s*[:=]|[\w.+-]+@[\w.-]+\.\w+|!\[|\]\s*\(|<[^>]*>|@\w+|(?:\d{1,3}\.){3}\d{1,3}\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));

    private sealed record Stored(IssueProposal Proposal, string? Approval);
    public IssueProposalStore(string portableRoot)
    {
        root = AgentPaths.Output(portableRoot, directory: true);
        directory = Path.Combine(root, "Data", "issue-proposals");
    }

    private string Checked(string relative) => SafeFiles.CheckProjectPath(root, SafeFiles.Child(directory, relative));
    private IDisposable Lock() => ProjectMutationGate.Enter(directory, CancellationToken.None);
    private static string RequireId(string id, int length)
    {
        if (id == null || id.Length != length || !id.All(char.IsAsciiHexDigitLower))
            throw new ArgumentException("提案或证据 ID 无效。");
        return id;
    }
    private string EvidencePath(string id) => Checked("evidence/" + RequireId(id, 64) + ".json");
    private string ProposalPath(string id) => Checked("proposals/" + RequireId(id, 32) + ".json");

    private static T Read<T>(string path, int limit)
    {
        using var file = File.OpenRead(path);
        if (file.Length > limit) throw new InvalidDataException($"JSON 文件超过 {limit / 1024} KiB。");
        byte[] bytes = new byte[checked((int)file.Length)];
        file.ReadExactly(bytes);
        ReadOnlySpan<byte> data = bytes;
        if (data.StartsWith(Encoding.UTF8.Preamble)) data = data[Encoding.UTF8.Preamble.Length..];
        return Parse<T>(data);
    }

    private static T Parse<T>(ReadOnlySpan<byte> data)
    {
        try
        {
            return JsonSerializer.Deserialize<T>(data, Strict) ?? throw new InvalidDataException("JSON 内容不能为空。");
        }
        catch (JsonException error) { throw new InvalidDataException("JSON 结构无效，请检查字段、类型和重复属性。", error); }
    }

    private string ImportPath(string path)
    {
        string full = AgentPaths.Input(path, directory: false);
        AgentPaths.KeepDisjoint(directory, full);
        return full;
    }

    public JsonElement ReadReport(string path) => Read<JsonElement>(ImportPath(path), ReportLimit);

    public IssueEvidence PrepareFile(string path, string? targetPackage = null) =>
        Prepare(ReadReport(path), targetPackage: targetPackage);

    public IssueEvidence Prepare(JsonElement report, bool observed = false, string? targetPackage = null)
    {
        var raw = Encoding.UTF8.GetBytes(report.GetRawText());
        if (raw.Length > ReportLimit) throw new InvalidDataException("诊断报告超过 32 MiB。");
        var evidence = IssueProposalEvidence.Project(Parse<JsonElement>(raw), observed, targetPackage);
        using var guard = Lock();
        string path = EvidencePath(evidence.EvidenceId);
        SafeFiles.WriteNew(path, JsonSerializer.SerializeToUtf8Bytes(evidence, Strict));
        return evidence;
    }

    public IssueProposal SubmitFile(string path) => Submit(Read<IssueDraft>(ImportPath(path), DraftLimit));

    private static IssueDraft ParseDraft(JsonElement draft)
    {
        byte[] data = Encoding.UTF8.GetBytes(draft.GetRawText());
        if (data.Length > DraftLimit) throw new InvalidDataException("提案草稿超过 64 KiB。");
        return Parse<IssueDraft>(data);
    }

    public IssueProposal Submit(JsonElement draft) => Submit(ParseDraft(draft));

    public IssueProposal RevisePending(string id, int revision, JsonElement body, string? path = null)
    {
        var draft = path == null ? ParseDraft(body) : Read<IssueDraft>(ImportPath(path), DraftLimit);
        if (draft.Revision != null && draft.Revision != revision)
            throw new InvalidDataException("草稿修订号与指定版本不符。");
        using var guard = Lock();
        var existing = Current(id, revision);
        if (existing.Status != "pending-review") throw new InvalidDataException("只能修订待审草稿。");
        var updated = Validate(draft, existing.Evidence);
        if (updated.Category != existing.Draft.Category || !updated.EvidenceRefs.SequenceEqual(existing.Draft.EvidenceRefs))
            throw new InvalidDataException("类别和证据引用标识一份独立反馈。请核对目标草稿，或为其他问题另建草稿。");
        return JsonSerializer.Serialize(existing.Draft, Strict) == JsonSerializer.Serialize(updated, Strict)
            ? existing : Revise(existing, updated);
    }

    public IssueProposal Submit(IssueDraft draft)
    {
        using var guard = Lock();
        var evidence = Read<IssueEvidence>(AgentPaths.Input(EvidencePath(draft.EvidenceId), false), RecordLimit);
        var normalized = Validate(draft, evidence);
        var key = new { draft.EvidenceId, draft.Category, refs = normalized.EvidenceRefs };
        string id = IssueProposalEvidence.Hash(JsonSerializer.Serialize(key, Strict))[..32];
        if (!File.Exists(ProposalPath(id)))
        {
            if (draft.Revision.HasValue) throw new InvalidDataException("未找到对应旧修订，请检查证据和引用。");
            return Save(new IssueProposal(id, 1, "pending-review", evidence, normalized, DateTimeOffset.UtcNow));
        }
        var existing = Load(id);
        if (JsonSerializer.Serialize(existing.Draft, Strict) == JsonSerializer.Serialize(normalized, Strict)) return existing;
        if (existing.Status != "pending-review" || draft.Revision != existing.Revision)
            throw new InvalidDataException("已有提案 " + id + "，请查看当前状态，在待审草稿中提供最新 revision 后再修订。");
        return Revise(existing, normalized);
    }

    internal static (string Label, int Limit) DraftField(string name) => name.ToLowerInvariant() switch
    {
        "title" => ("标题", 120),
        "reproduction" => ("最短复现步骤", 2000),
        "actual" => ("实际表现", 1200),
        "expected" => ("预期结果", 1200),
        "impact" => ("影响范围", 800),
        "proposedchange" => ("希望解决的问题", 1200),
        "acceptance" => ("如何验证已解决", 1600),
        "inference" => ("推断", 800),
        "missingevidence" => ("待补证据", 800),
        "evidencerefs" => ("对应证据编号", 2000),
        _ => throw new ArgumentOutOfRangeException(nameof(name))
    };

    private static void CheckText(string field, string value, int length, bool optional = false, bool historical = false)
    {
        if (value == null || !optional && string.IsNullOrWhiteSpace(value) || value.Length > length ||
            value.Any(c => char.IsControl(c) && c is not ('\n' or '\t' or '\r')))
            throw new InvalidDataException($"请检查 {field} 字段，最长 {length} 字符。");
        if (TelemetrySanitizer.IsPrivateIssueText(value, historical) || Sensitive.IsMatch(value))
            throw new InvalidDataException($"{field} 含疑似路径、配对码、凭据、账户、地址或外部引用。请替换为通用描述后再提交。");
    }

    private static IssueDraft Validate(IssueDraft draft, IssueEvidence evidence, bool historical = false)
    {
        void CheckDraftText(string name, string value, bool optional = false)
        {
            var field = DraftField(name);
            CheckText(field.Label, value, field.Limit, optional, historical);
        }
        if (evidence.SchemaVersion != 1 || draft.EvidenceId != evidence.EvidenceId ||
            !IssueProposalEvidence.Supported(evidence.Command) ||
            evidence.AppVersion != null && !TelemetrySanitizer.IsIssueVersion(evidence.AppVersion) ||
            evidence.Missing.Any(key => key is not ("appVersion" or "assets" or "reasonCode" or "additionalFacts")) ||
            evidence.Origin is not ("observed" or "imported") || evidence.Facts.Length is < 1 or > 64)
            throw new InvalidDataException("证据不完整或不匹配。");
        RequireId(evidence.EvidenceId, 64);
        CheckText("command", evidence.Command, 32);
        if (evidence.AppVersion != null) CheckText("appVersion", evidence.AppVersion, 32);
        foreach (var missing in evidence.Missing) CheckText("missing", missing, 64);
        var known = new HashSet<string>(StringComparer.Ordinal);
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var fact in evidence.Facts)
        {
            if (fact == null || fact.Id != "E" + (known.Count + 1) || !known.Add(fact.Id) ||
                !names.Add(fact.Name) || !IssueProposalEvidence.IsFact(fact, evidence, historical))
                throw new InvalidDataException("证据编号无效。");
            CheckText("name", fact.Name, 72);
            CheckText("value", fact.Value, 64, historical: historical);
        }
        if (draft.EvidenceRefs is not { Length: > 0 and <= 64 } || draft.EvidenceRefs.Any(id => !known.Contains(id)))
            throw new InvalidDataException("请在 evidenceRefs 中引用准备结果里的有效证据编号。");
        if (draft.Category is not ("bug" or "compatibility" or "feature"))
            throw new InvalidDataException("category 请选择 bug、compatibility 或 feature。");
        CheckDraftText("title", draft.Title);
        CheckDraftText("reproduction", draft.Reproduction);
        CheckDraftText("actual", draft.Actual);
        CheckDraftText("expected", draft.Expected);
        CheckDraftText("impact", draft.Impact);
        CheckDraftText("proposedChange", draft.ProposedChange);
        CheckDraftText("acceptance", draft.Acceptance);
        CheckDraftText("inference", draft.Inference, optional: true);
        CheckDraftText("missingEvidence", draft.MissingEvidence, optional: true);
        return draft with { EvidenceRefs = draft.EvidenceRefs.Distinct().Order(StringComparer.Ordinal).ToArray(), Revision = null };
    }

    private static byte[] ApprovalContent(IssueProposal proposal) => JsonSerializer.SerializeToUtf8Bytes(proposal, Strict);
    private static bool RequiresApproval(string status) => status is "approved" or "queued" or "delivered";

    private IssueProposal Load(string id, bool historical = false)
    {
        var stored = Read<Stored>(AgentPaths.Input(ProposalPath(id), false), RecordLimit);
        var proposal = stored.Proposal;
        if (proposal.ProposalId != id || proposal.Revision < 1 ||
            proposal.Status is not ("pending-review" or "deferred" or "withdrawn" or "rejected" or "approved" or "queued" or "delivered") ||
            RequiresApproval(proposal.Status) && !TelemetryRecipeReceipt.Matches(stored.Approval, ApprovalContent(proposal)))
            throw new InvalidDataException("问题反馈记录或批准凭据无效，请重新审核。");
        Validate(proposal.Draft, proposal.Evidence, historical);
        return proposal;
    }

    private IssueProposal Save(IssueProposal value)
    {
        var approval = RequiresApproval(value.Status) ? TelemetryRecipeReceipt.Create(ApprovalContent(value)) : null;
        var bytes = JsonSerializer.SerializeToUtf8Bytes(new Stored(value, approval), Strict);
        if (bytes.Length > RecordLimit) throw new InvalidDataException("提案记录过大。");
        SafeFiles.WriteReplacement(ProposalPath(value.ProposalId), output => output.Write(bytes));
        return value;
    }

    public IReadOnlyList<IssueProposal> List()
    {
        using var guard = Lock();
        string folder = Checked("proposals");
        if (!Directory.Exists(folder)) return [];
        return Directory.EnumerateFiles(folder, "*.json").Select(path => ListEntry(Path.GetFileNameWithoutExtension(path)))
            .OrderByDescending(record => record.UpdatedUtc).ToArray();
    }

    private IssueProposal ListEntry(string id)
    {
        try { return Load(id); }
        catch (InvalidDataException)
        {
            // Keep old, correctly sealed records removable without disclosing their
            // contents to the desktop list, CLI or MCP. Never save this projection.
            var old = Load(id, historical: true);
            return old with
            {
                Evidence = old.Evidence with { Facts = [] },
                Draft = new() { EvidenceId = old.Evidence.EvidenceId, Category = old.Draft.Category,
                    Title = "旧反馈需要重新脱敏，请撤回或删除后重新准备。" }
            };
        }
    }

    internal IssueProposal ForRemoval(string id) => Load(id, historical: true);

    public IssueProposal Get(string id)
    {
        using var guard = Lock();
        return Load(id);
    }

    private IssueProposal Current(string id, int revision, bool historical = false)
    {
        var proposal = Load(id, historical);
        if (proposal.Revision != revision) throw new InvalidDataException("提案版本已变化，请刷新并重新审阅。");
        return proposal;
    }

    public IssueProposal Edit(string id, int revision, IssueDraft draft)
    {
        using var guard = Lock();
        var original = Current(id, revision);
        if (original.Status is "queued" or "delivered")
            throw new InvalidDataException("已入队或已收件的版本不能直接修改。");
        return Revise(original, Validate(draft, original.Evidence));
    }

    private IssueProposal Revise(IssueProposal original, IssueDraft updated) =>
        Save(original with { Draft = updated, Revision = checked(original.Revision + 1), Status = "pending-review",
            UpdatedUtc = DateTimeOffset.UtcNow, ExportedUtc = null });

    public IssueProposal Review(string id, int revision, string status)
    {
        if (status is not ("approved" or "deferred" or "rejected" or "withdrawn" or "pending-review"))
            throw new ArgumentException("不支持的审核状态。");
        using var guard = Lock();
        var current = Current(id, revision, historical: status is "deferred" or "rejected" or "withdrawn" or "pending-review");
        if (current.Status is "queued" or "delivered" || current.Status != "pending-review" && status != "pending-review")
            throw new InvalidDataException("请先撤回待发版本或重新打开待审草稿。");
        return Save(current with { Status = status, UpdatedUtc = DateTimeOffset.UtcNow });
    }

    // The caller holds the shared proposal/outbox gate. Recover an interrupted removal before using this ID.
    internal string OutboxPath(string id)
    {
        string proposal = ProposalPath(id);
        string outbox = Checked("outbox/" + id + ".json");
        string staged = Checked("outbox/" + id + ".deleting");
        if (File.Exists(staged))
        {
            if (!File.Exists(outbox) && File.Exists(proposal) && ForRemoval(id).Status is "queued" or "delivered")
                File.Move(staged, outbox);
            else
                File.Delete(staged);
        }
        return outbox;
    }

    internal void DeleteRecord(string id, int revision, string expectedStatus, DateTimeOffset expectedUpdatedUtc)
    {
        using var guard = Lock();
        var current = Current(id, revision, historical: true);
        if (current.Status is not ("queued" or "delivered" or "deferred" or "withdrawn" or "rejected") ||
            current.Status != expectedStatus || current.UpdatedUtc != expectedUpdatedUtc)
            throw new InvalidOperationException("记录已变化，请刷新发件箱并重新确认删除。");

        string proposal = ProposalPath(id);
        string outbox = OutboxPath(id);
        if (!File.Exists(outbox))
        {
            File.Delete(proposal);
            return;
        }

        // Keep the signed envelope recoverable until removing the proposal commits the deletion.
        string staged = Checked("outbox/" + id + ".deleting");
        if ((File.GetAttributes(outbox) & FileAttributes.ReadOnly) != 0)
            throw new UnauthorizedAccessException("发件箱记录为只读，请检查文件权限。");
        File.Move(outbox, staged);
        try { File.Delete(proposal); }
        catch
        {
            File.Move(staged, outbox);
            throw;
        }
        File.Delete(staged);
    }

    internal IssueProposal ApproveAndQueue(string id, int revision) => Transition(id, revision, "pending-review", "queued");
    public IssueProposal MarkQueued(string id, int revision) => Transition(id, revision, "approved", "queued");
    public IssueProposal Unqueue(string id, int revision) => Transition(id, revision, "queued", "approved");
    public IssueProposal MarkDelivered(string id, int revision, long issueNumber)
    {
        if (issueNumber <= 0) throw new ArgumentException("缺少有效收件编号。");
        return Transition(id, revision, "queued", "delivered", issueNumber);
    }

    private IssueProposal Transition(string id, int revision, string from, string to, long? issue = null)
    {
        using var guard = Lock();
        var current = Current(id, revision, historical: from == "queued" && to == "approved");
        if (current.Status == to && current.IssueNumber == issue) return current;
        if (current.Status != from) throw new InvalidDataException("提案状态已变化，请刷新。");
        return Save(current with { Status = to, UpdatedUtc = DateTimeOffset.UtcNow, IssueNumber = issue });
    }

    public static JsonElement Share(IssueProposal proposal)
    {
        if (!RequiresApproval(proposal.Status)) throw new InvalidDataException("请先批准本次修订。");
        var draft = Validate(proposal.Draft, proposal.Evidence);
        return JsonSerializer.SerializeToElement(new { schemaVersion = 1, proposal.ProposalId, proposal.Revision,
            proposal.Evidence, draft }, Strict);
    }

    public IssueProposal Export(string id, int revision, string path)
    {
        using var guard = Lock();
        var current = Current(id, revision);
        var shared = Share(current);
        string full = AgentPaths.Output(path, false);
        AgentPaths.KeepDisjoint(Path.Combine(root, "Data"), full);
        byte[] bytes = Path.GetExtension(full).ToLowerInvariant() switch
        {
            ".json" => JsonSerializer.SerializeToUtf8Bytes(shared, DataJson.Options),
            ".md" => Encoding.UTF8.GetBytes(Markdown(current)),
            _ => throw new ArgumentException("导出文件扩展名应为 .md 或 .json。")
        };
        SafeFiles.WriteNew(full, bytes);
        return Save(current with { ExportedUtc = DateTimeOffset.UtcNow });
    }

    private static string Markdown(IssueProposal p)
    {
        var draft = p.Draft;
        var evidence = p.Evidence;
        var result = new StringBuilder("# 蓝匣问题反馈 · ")
            .AppendLine(draft.Category switch { "bug" => "软件缺陷", "compatibility" => "兼容性", _ => "功能需求" })
            .AppendLine().AppendLine($"故障版本 {evidence.AppVersion ?? "未知"} · 操作 {evidence.Command} · " +
                (evidence.Origin == "observed" ? "本次观测" : "导入报告"));
        void Field(string name, string text)
        {
            if (string.IsNullOrWhiteSpace(text)) return;
            result.AppendLine().AppendLine("**" + name + "**").AppendLine().AppendLine("```text")
                .AppendLine(text.Replace('`', '｀')).AppendLine("```");
        }
        Field("问题", draft.Title);
        Field("实际结果与验证", draft.Actual);
        Field("影响范围", draft.Impact);
        result.AppendLine().AppendLine("## 最小复现与对照");
        Field("环境、步骤与参数", draft.Reproduction);
        Field("预期行为与对照", draft.Expected);
        result.AppendLine().AppendLine("## 修复验收");
        Field("建议改动", draft.ProposedChange);
        Field("通过条件", draft.Acceptance);
        Field("推断（未证实）", draft.Inference);
        Field("待补证据", draft.MissingEvidence);
        result.AppendLine().AppendLine("## 证据索引").AppendLine()
            .AppendLine($"- 提案编号 {p.ProposalId} · 修订 {p.Revision}")
            .AppendLine($"- 证据编号 {evidence.EvidenceId}")
            .AppendLine("- 提交方引用 " + string.Join("、", draft.EvidenceRefs));
        if (evidence.Missing.Length > 0)
            result.AppendLine("- 报告未提供 " + string.Join("、", evidence.Missing.Select(key => key switch
            {
                "assets" => "有效的资源记录数", "appVersion" => "故障版本", "reasonCode" => "原因码", _ => "其余明细（已截断）"
            })));
        result.AppendLine().AppendLine("```text");
        foreach (var fact in evidence.Facts) result.AppendLine($"{fact.Id}  {fact.Name} = {fact.Value}");
        return result.AppendLine("```").ToString();
    }
}
