using System.Globalization;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace BlueBox.Core;

public sealed record IssueDeliveryInfo(string ProposalId, int Revision, string EventId, string Endpoint, string Json,
    string Status, string Message, long? IssueNumber = null, DateTimeOffset? NextRetryUtc = null)
{
    // A new submission may reuse the same deterministic ID and revision after local deletion.
    [JsonIgnore] internal DateTimeOffset? PreviewRevisionUtc { get; init; }
}

public static partial class TelemetrySanitizer
{
    // Separate from general telemetry. These events require a reviewed draft and explicit targeted delivery.
    internal static string IssueEnvelope(IssueProposal proposal, string eventId, string createdUtc)
    {
        if (!EventIdPattern.IsMatch(eventId) || !TimestampPattern.IsMatch(createdUtc) ||
            !DateTimeOffset.TryParse(createdUtc, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out _))
            throw new InvalidDataException("提案投递标识无效。");
        var payload = IssueProposalStore.Share(proposal);
        var envelope = BuildEnvelope("issue-proposal", payload, null, new
        {
            proposal.Evidence.Command, proposal.Draft.Category,
            title = proposal.Draft.Title.Trim().Normalize().ToLowerInvariant()
        }, "manual") with { EventId = eventId, CreatedUtc = createdUtc };
        var element = JsonSerializer.SerializeToElement(envelope, WireJson);
        int nodes = 0;
        InspectJson(element, 0, ref nodes);
        string json = element.GetRawText();
        if (Encoding.UTF8.GetByteCount(json) > MaxEventBytes)
        {
            var longest = payload.GetProperty("draft").EnumerateObject()
                .MaxBy(field => Encoding.UTF8.GetByteCount(field.Value.GetRawText()));
            throw new InvalidDataException($"发送内容超过 32 KiB，请缩短 {longest.Name} 或减少关联证据后重新审核。");
        }
        return json;
    }
}

/// <summary>Only the user's explicit SendAsync action can contact the private collection relay.</summary>
public sealed class IssueProposalDelivery : IDisposable
{
    private sealed record Entry(IssueDeliveryInfo Info, string Receipt, int Attempts = 0,
        string? Lease = null, DateTimeOffset? LeaseUntil = null);

    private sealed record ReviewPreview(IssueDeliveryInfo Info, string Status, DateTimeOffset UpdatedUtc);
    private ReviewPreview? reviewPreview;
    private readonly IssueProposalStore store;
    private readonly string portable;
    private readonly string root;
    private readonly string directory;
    private readonly HttpClient client;
    private readonly TimeProvider clock;
    private static readonly JsonSerializerOptions Strict = new(DataJson.LineOptions)
    {
        AllowDuplicateProperties = false, PropertyNameCaseInsensitive = false,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
    };

    public IssueProposalDelivery(string portableRoot, HttpMessageHandler? handler = null, TimeProvider? clock = null)
    {
        portable = Path.GetFullPath(portableRoot);
        root = Path.Combine(portable, "Data", "issue-proposals");
        directory = Path.Combine(root, "outbox");
        store = new IssueProposalStore(portable);
        this.clock = clock ?? TimeProvider.System;
        client = new HttpClient(handler ?? new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false })
        {
            Timeout = Timeout.InfiniteTimeSpan
        };
    }

    public void Dispose() => client.Dispose();

    private static string Target(string? value)
    {
        var uri = TelemetryEndpoint.Resolve(value);
        if (uri.Query.Length != 0 || uri.AbsolutePath != "/v1/events")
            throw new ArgumentException("提案收件地址应为不含查询参数的 HTTPS /v1/events 地址。");
        return uri.AbsoluteUri;
    }

    public IssueDeliveryInfo Preview(string proposalId, string? endpoint)
    {
        var proposal = store.Get(proposalId);
        if (proposal.Status != "approved") throw new InvalidOperationException("请先审核并批准当前修订。");
        return BuildPreview(proposal, endpoint);
    }

    public IssueDeliveryInfo PreviewApproval(string proposalId, int revision, string? endpoint)
    {
        var proposal = store.Get(proposalId);
        if (proposal.Revision != revision || proposal.Status is not ("pending-review" or "approved"))
            throw new InvalidOperationException("提案状态或修订已变化，请刷新并重新核对。");
        // Serialize the prospective approved revision without persisting any approval or sending anything.
        var preview = BuildPreview(proposal with { Status = "approved" }, endpoint);
        reviewPreview = new(preview, proposal.Status, proposal.UpdatedUtc);
        return preview;
    }

    private IssueDeliveryInfo BuildPreview(IssueProposal proposal, string? endpoint)
    {
        string eventId = Guid.NewGuid().ToString("N");
        string json = TelemetrySanitizer.IssueEnvelope(proposal, eventId, clock.GetUtcNow().UtcDateTime.ToString("O", CultureInfo.InvariantCulture));
        return new(proposal.ProposalId, proposal.Revision, eventId, Target(endpoint), json, "preview", "请核对发送目标及全部内容。")
            { PreviewRevisionUtc = proposal.UpdatedUtc };
    }

    private static byte[] ReviewedBytes(Entry item) =>
        JsonSerializer.SerializeToUtf8Bytes(new { purpose = "issue-proposal", state = item with { Receipt = "" } }, Strict);

    private static void CheckPreview(IssueProposal proposal, IssueDeliveryInfo preview)
    {
        if (proposal.ProposalId != preview.ProposalId || proposal.Revision != preview.Revision ||
            Target(preview.Endpoint) != preview.Endpoint || preview.Json.Length > TelemetrySanitizer.MaxEventBytes)
            throw new InvalidDataException("提案或发送地址已经改变，请重新核对。");
        using var doc = JsonDocument.Parse(preview.Json, new JsonDocumentOptions { AllowDuplicateProperties = false });
        if (!doc.RootElement.TryGetProperty("createdUtc", out var created) || created.GetString() is not { } timestamp ||
            preview.Json != TelemetrySanitizer.IssueEnvelope(proposal, preview.EventId, timestamp))
            throw new InvalidDataException("发送内容与已审核的提案不同，请重新核对。");
    }

    public IssueDeliveryInfo Enqueue(IssueDeliveryInfo preview)
    {
        using var gate = ProjectMutationGate.Enter(root, default);
        var proposal = store.Get(preview.ProposalId);
        if (preview.Status != "preview" || proposal.Status != "approved" || proposal.UpdatedUtc != preview.PreviewRevisionUtc)
            throw new InvalidOperationException("请先核对当前已批准的提案。");
        return Queue(proposal, preview);
    }

    public IssueDeliveryInfo ApproveAndEnqueue(IssueDeliveryInfo preview, string? endpoint)
    {
        using var gate = ProjectMutationGate.Enter(root, default);
        if (reviewPreview is not { } reviewed || reviewed.Info != preview || preview.Endpoint != Target(endpoint))
            throw new InvalidOperationException("预览内容或收件地址已变化，请重新核对。");
        var proposal = store.Get(preview.ProposalId);
        if (proposal.Status != reviewed.Status || proposal.UpdatedUtc != reviewed.UpdatedUtc)
            throw new InvalidOperationException("提案状态已变化，请刷新并重新核对。");
        var result = Queue(proposal, preview);
        reviewPreview = null;
        return result;
    }

    private IssueDeliveryInfo Queue(IssueProposal proposal, IssueDeliveryInfo preview)
    {
        CheckPreview(proposal with { Status = "approved" }, preview);
        var queued = preview with { Status = "queued", Message = "已入发件箱，等待手动发送。", IssueNumber = null,
            NextRetryUtc = null, PreviewRevisionUtc = null };
        var item = new Entry(queued, "");
        // The signed proposal is the commit point. Read ignores an outbox file left by an interruption before it.
        Save(item);
        try
        {
            if (proposal.Status == "pending-review") store.ApproveAndQueue(queued.ProposalId, queued.Revision);
            else store.MarkQueued(queued.ProposalId, queued.Revision);
        }
        catch
        {
            try { File.Delete(store.OutboxPath(queued.ProposalId)); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            throw;
        }
        return queued;
    }

    private void Save(Entry item)
    {
        string path = store.OutboxPath(item.Info.ProposalId);
        Directory.CreateDirectory(directory);
        DataJson.Save(path, item with { Receipt = TelemetryRecipeReceipt.Create(ReviewedBytes(item)) });
    }

    private Entry? Read(string id, bool removal = false)
    {
        string path = store.OutboxPath(id);
        if (!File.Exists(path)) return null;
        var proposal = removal ? store.ForRemoval(id) : store.Get(id);
        if (proposal.Status is not ("queued" or "delivered")) return null;
        using var stream = File.OpenRead(path);
        if (stream.Length > 256 * 1024) throw new InvalidDataException("提案发件箱记录超长。");
        var item = JsonSerializer.Deserialize<Entry>(stream, Strict);
        if (item?.Info is not { } info || info.ProposalId != id || info.Revision != proposal.Revision ||
            !TelemetryRecipeReceipt.Matches(item.Receipt, ReviewedBytes(item)))
            throw new InvalidDataException("提案发件箱记录校验失败。请撤回后重新确认。");
        if (info.Status == "received" && info.IssueNumber is > 0 && proposal.Status == "queued")
            store.MarkDelivered(id, info.Revision, info.IssueNumber.Value);
        if (item.Lease != null && item.LeaseUntil <= clock.GetUtcNow())
            item = item with { Lease = null, LeaseUntil = null, Info = info with
                { Status = "unconfirmed", Message = "上次投递中断，收件待核实。重试将使用相同事件编号。" } };
        return item;
    }

    public IssueDeliveryInfo? Get(string proposalId)
    {
        using var gate = ProjectMutationGate.Enter(root, default);
        return Read(proposalId)?.Info;
    }

    public IssueDeliveryInfo[] List()
    {
        using var gate = ProjectMutationGate.Enter(root, default);
        if (!Directory.Exists(SafeFiles.CheckProjectPath(portable, directory))) return [];
        var result = new List<IssueDeliveryInfo>();
        // Snapshot first: recovering a staged removal can rename a file while enumerating.
        var ids = Directory.EnumerateFiles(directory)
            .Where(file => Path.GetExtension(file) is ".json" or ".deleting")
            .Select(file => Path.GetFileNameWithoutExtension(file)).Distinct(StringComparer.Ordinal).ToArray();
        foreach (string id in ids)
            if (Guid.TryParseExact(id, "N", out _) && Read(id)?.Info is { } info) result.Add(info);
        return result.ToArray();
    }

    public void DeleteRecord(string proposalId, int revision, string expectedStatus, DateTimeOffset expectedUpdatedUtc)
    {
        using var gate = ProjectMutationGate.Enter(root, default);
        // Read also reconciles a receipt saved just before a previous process stopped.
        if (ReadForRemoval(proposalId)?.Lease != null)
            throw new InvalidOperationException("提案正在发送，请等待发送结束后再删除。");
        store.DeleteRecord(proposalId, revision, expectedStatus, expectedUpdatedUtc);
        if (reviewPreview?.Info.ProposalId == proposalId) reviewPreview = null;
    }

    private Entry? ReadForRemoval(string id)
    {
        try { return Read(id, removal: true); }
        catch (Exception error) when (error is InvalidDataException or JsonException)
        {
            // An untrusted or damaged file must never be uploaded. Let its owner discard it.
            return null;
        }
    }

    public void Withdraw(string proposalId)
    {
        using var gate = ProjectMutationGate.Enter(root, default);
        var proposal = store.ForRemoval(proposalId);
        var pending = ReadForRemoval(proposalId);
        if (proposal.Status != "queued" || pending?.Lease != null || pending?.Info.Status == "received")
            throw new InvalidOperationException("只能撤回尚未投递且未在发送的提案。");
        store.Unqueue(proposalId, proposal.Revision);
        File.Delete(store.OutboxPath(proposalId));
    }

    public async Task<IssueDeliveryInfo> SendAsync(IssueDeliveryInfo preview, string? endpoint, CancellationToken token = default)
    {
        if (preview.Endpoint != Target(endpoint)) throw new InvalidOperationException("收件地址已改变，请撤回提案并重新确认。");
        Entry pending;
        using (ProjectMutationGate.Enter(root, token))
        {
            var stored = Read(preview.ProposalId);
            if (stored == null || stored.Info != preview || stored.Lease != null ||
                preview.Status is "received" or "rejected" || store.Get(preview.ProposalId).Status != "queued")
                throw new InvalidOperationException("提案状态已变化，请刷新发件箱。");
            CheckPreview(store.Get(preview.ProposalId), preview);
            if (preview.NextRetryUtc > clock.GetUtcNow()) return preview;
            pending = stored with
            {
                Lease = Guid.NewGuid().ToString("N"), LeaseUntil = clock.GetUtcNow().AddMinutes(2),
                Info = preview with { Status = "sending", Message = "正在投递…" }
            };
            Save(pending);
        }

        IssueDeliveryInfo result;
        try { result = await DeliverAsync(pending, token).ConfigureAwait(false); }
        catch (OperationCanceledException)
        {
            result = preview with { Status = "unconfirmed", Message = "投递已中断，收件待核实。可使用原事件编号重试。" };
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or TimeoutException)
        {
            result = Retry(pending, "网络暂不可用，可稍后重试。");
        }
        using (ProjectMutationGate.Enter(root, default))
        {
            if (Read(preview.ProposalId)?.Lease != pending.Lease)
                throw new InvalidOperationException("投递期间记录已改变，请刷新后核对。");
            Save(new Entry(result, pending.Receipt, pending.Attempts + 1));
            if (result.IssueNumber is > 0) store.MarkDelivered(result.ProposalId, result.Revision, result.IssueNumber.Value);
        }
        return result;
    }

    private IssueDeliveryInfo Retry(Entry pending, string message, HttpResponseHeaders? headers = null) =>
        pending.Info with { Status = "retry", Message = message,
            NextRetryUtc = TelemetryRelayClient.RetryTime(clock.GetUtcNow(), pending.Attempts, headers) };

    private static async Task<JsonElement?> ReadReply(HttpResponseMessage response, CancellationToken token)
    {
        var body = await TelemetryRelayClient.ReadBoundedBodyAsync(response.Content, true, token).ConfigureAwait(false);
        if (body.IsEmpty) return null;
        try
        {
            using var doc = JsonDocument.Parse(body, new JsonDocumentOptions { AllowDuplicateProperties = false, MaxDepth = 8 });
            return doc.RootElement.ValueKind == JsonValueKind.Object ? doc.RootElement.Clone() : null;
        }
        catch (JsonException) { return null; }
    }

    private async Task<IssueDeliveryInfo> DeliverAsync(Entry pending, CancellationToken token)
    {
        var info = pending.Info with { NextRetryUtc = null };
        var endpoint = new Uri(info.Endpoint);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        var ct = timeout.Token;
        using var health = await client.GetAsync(new Uri(endpoint, "/health"), HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        if ((int)health.StatusCode == 429) return Retry(pending, "收件端正在限流，请稍后重试。", health.Headers);
        if ((int)health.StatusCode >= 500) return Retry(pending, "收件端暂不可用，请稍后重试。");
        if (!health.IsSuccessStatusCode || await ReadReply(health, ct).ConfigureAwait(false) is not { } capabilities ||
            !capabilities.TryGetProperty("ok", out var healthy) || healthy.ValueKind != JsonValueKind.True ||
            !capabilities.TryGetProperty("githubConfigured", out var configured) || configured.ValueKind != JsonValueKind.True ||
            capabilities.TryGetProperty("kvConfigured", out var kv) && kv.ValueKind != JsonValueKind.True ||
            !capabilities.TryGetProperty("supportedKinds", out var kinds) || kinds.ValueKind != JsonValueKind.Array ||
            !kinds.EnumerateArray().Any(k => k.ValueKind == JsonValueKind.String && k.GetString() == "issue-proposal"))
            return info with { Status = "unsupported", Message = "收件端尚未启用问题反馈，已保留本地内容。可离线导出。" };

        // Inspect the exact approved bytes. Never discard facts or regenerate an already queued envelope.
        using var approved = JsonDocument.Parse(info.Json);
        var evidence = approved.RootElement.GetProperty("payload").GetProperty("evidence");
        var facts = evidence.GetProperty("facts");
        if (evidence.GetProperty("command").GetString() == "decode" &&
            (!capabilities.TryGetProperty("decodeIssues", out var decodeIssues) || decodeIssues.ValueKind != JsonValueKind.True))
            return info with { Status = "unsupported", Message = "收件端尚未支持单文件解码反馈。原稿已保留，可离线导出。" };
        if (facts.EnumerateArray().Any(f => IssueProposalEvidence.PreflightFacts.ContainsKey(f.GetProperty("name").GetString()!)) &&
            (!capabilities.TryGetProperty("submissionPreflightFacts", out var supported) || supported.ValueKind != JsonValueKind.True))
            return info with { Status = "unsupported", Message = "收件端尚未支持配方预检反馈。原稿已保留，可离线导出或在服务升级后重试。" };
        if (!capabilities.TryGetProperty("issueEvidenceVersion", out var evidenceVersion) ||
            evidenceVersion.ValueKind != JsonValueKind.Number || !evidenceVersion.TryGetInt32(out var version) || version < 2)
        {
            if (facts.EnumerateArray().Any(f => IssueProposalEvidence.RequiresExtendedFacts(f.GetProperty("name").GetString()!)))
                return info with { Status = "unsupported", Message = "收件端暂不支持扩展诊断。原稿已保留，可离线导出或在服务升级后重试。" };
        }

        using var request = new HttpRequestMessage(HttpMethod.Post, endpoint) { Content = new StringContent(info.Json, Encoding.UTF8, "application/json") };
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        int code = (int)response.StatusCode;
        if (code == 429) return Retry(pending, "发送受限，请稍后重试。", response.Headers);
        if (code >= 500 || code == 408) return Retry(pending, "中转服务暂时失败，请稍后重试。");
        if (code is >= 400 and < 500)
            return info with { Status = "rejected", Message = $"收件端拒绝了该提案（HTTP {code}），请撤回后修订。" };
        if (code is 200 or 202 && await ReadReply(response, ct).ConfigureAwait(false) is { } reply &&
            reply.TryGetProperty("ok", out var ok) && ok.ValueKind == JsonValueKind.True &&
            reply.TryGetProperty("status", out var status) && status.ValueKind == JsonValueKind.String &&
            status.GetString() is "created" or "aggregated" or "deduplicated" &&
            reply.TryGetProperty("issueNumber", out var number) && number.ValueKind == JsonValueKind.Number &&
            number.TryGetInt64(out long issue) && issue > 0)
            return info with { Status = "received", IssueNumber = issue, Message = $"已收件，Issue #{issue}。" };
        return info with { Status = "unconfirmed", Message = "收件待核实，未收到有效的 Issue 编号。可使用原事件编号重试。" };
    }
}
