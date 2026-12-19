using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using BlueBox.Core;

internal static class Task078DeliveryTests
{
    private const string Endpoint = "https://bluebox.example.invalid/v1/events";

    internal static void Run(string root, Action<string, Action> test)
    {
        string work = Directory.CreateDirectory(Path.Combine(root, "task078-delivery")).FullName;

        test("TASK-078 待审核提案预览可取消，单次确认离线入队且重开后可导出", () =>
        {
            var (portable, store, proposal) = Pending(work, "approve-queue");
            var relay = new Relay();
            using var client = new IssueProposalDelivery(portable, relay);
            string id = proposal.ProposalId;
            var preview = client.PreviewApproval(id, proposal.Revision, Endpoint);
            Reject(() => client.Enqueue(preview));
            Reject(() => client.ApproveAndEnqueue(preview with { Json = preview.Json.Replace("Zero export", "Fake") }, Endpoint));
            Reject(() => client.ApproveAndEnqueue(preview, "https://other.invalid/v1/events"));
            Check(store.Get(id).Status == "pending-review" && client.List().Length == 0 && relay.Calls == 0,
                "取消预览或预览被篡改后意外批准、入队或发出请求。");
            using var second = new IssueProposalDelivery(portable, new Relay());
            var competing = second.PreviewApproval(id, proposal.Revision, Endpoint);
            var queued = client.ApproveAndEnqueue(preview, Endpoint);
            Reject(() => second.ApproveAndEnqueue(competing, Endpoint));
            Check(queued.Json == preview.Json && queued.EventId == preview.EventId && queued.Status == "queued" &&
                store.Get(id).Status == "queued" && second.List().Single() == queued && relay.Calls == 0,
                "单次确认未直接入队、预览内容变化或重复生成了事件。");
            store.Export(id, proposal.Revision, Path.Combine(portable, "approved.json"));
            Check(second.Get(id) == queued, "离线导出破坏了待发事件。");
        });

        test("TASK-078 预览后修订或发件箱写入失败仍保留待审核状态", () =>
        {
            var (portable, store, proposal) = Pending(work, "approve-stale");
            var relay = new Relay();
            using var client = new IssueProposalDelivery(portable, relay);
            string id = proposal.ProposalId;
            var preview = client.PreviewApproval(id, proposal.Revision, Endpoint);
            var revised = store.Edit(id, proposal.Revision, proposal.Draft with { Title = "Revised" });
            Reject(() => client.ApproveAndEnqueue(preview, Endpoint));
            Reject(() => client.PreviewApproval(id, proposal.Revision, Endpoint));
            var current = client.PreviewApproval(id, revised.Revision, Endpoint);
            string blocker = Path.Combine(portable, "Data", "issue-proposals", "outbox");
            File.WriteAllText(blocker, "test");
            try
            {
                client.ApproveAndEnqueue(current, Endpoint);
                throw new InvalidOperationException("发件箱不可写时仍入队成功。");
            }
            catch (Exception e) when (e is IOException or ArgumentException or InvalidDataException) { }
            finally { File.Delete(blocker); }
            Check(store.Get(id).Status == "pending-review" && client.Get(id) == null && relay.Calls == 0,
                "失败后遗留了批准或待发记录。");
            var retry = client.PreviewApproval(id, revised.Revision, Endpoint);
            Check(client.ApproveAndEnqueue(retry, Endpoint).Status == "queued", "未能重新确认当前修订。");
        });

        test("TASK-078 审核与入队离线，重开后精确投递已审字节并持久化 Issue 编号", () =>
        {
            var (portable, store, proposal) = Approved(work, "confirmed");
            var relay = new Relay();
            using var client = new IssueProposalDelivery(portable, relay);
            var preview = client.Preview(proposal.ProposalId, Endpoint);
            Reject(() => client.Enqueue(preview with { Json = preview.Json.Replace("Zero export", "Fake") }));
            var queued = client.Enqueue(preview);
            Check(relay.Calls == 0 && queued.Status == "queued" && new TelemetryOutbox(portable).ListPending().Count == 0,
                "入队时联网或进入了旧版自动发送队列。");
            using var reopened = new IssueProposalDelivery(portable, new Relay());
            Check(reopened.List().Single() == queued, "重开后没有保留已审信封。");
            Reject(() => client.SendAsync(queued, "https://other.invalid/v1/events").GetAwaiter().GetResult());
            Check(relay.Calls == 0, "端点变更后仍然发出请求。");
            var receipt = client.SendAsync(queued, Endpoint).GetAwaiter().GetResult();
            Check(relay.Calls == 2 && relay.Json == preview.Json && receipt is { Status: "received", IssueNumber: 72 },
                "未核对服务能力、请求字节改变或回执丢失。");
            Check(reopened.Get(queued.ProposalId) == receipt &&
                store.Get(queued.ProposalId) is { Status: "delivered", IssueNumber: 72 }, "重开后丢失收件记录。");
            Reject(() => client.SendAsync(queued, Endpoint).GetAwaiter().GetResult());
            Check(relay.Calls == 2, "已投递事件被再次发送。");
        });

        test("TASK-078 扩展证据遇旧服务只预检，升级后按原稿投递并可离线复核", () =>
        {
            var (portable, store, proposal) = Approved(work, "extended");
            var relay = new Relay();
            using var client = new IssueProposalDelivery(portable, relay);
            var queued = client.Enqueue(client.Preview(proposal.ProposalId, Endpoint));
            Check(queued.Json.Contains("source1.hasWarning"), "单包警告状态未入队。");
            var held = client.SendAsync(queued, Endpoint).GetAwaiter().GetResult();
            Check(held.Status == "unsupported" && relay.Calls == 1 && relay.Json == null && held.Json == queued.Json,
                "旧服务不支持扩展事实时不得尝试发件或删除证据。");
            string path = Path.Combine(portable, "review.md");
            store.Export(proposal.ProposalId, proposal.Revision, path);
            var markdown = File.ReadAllText(path);
            Check(markdown.Contains("最小复现") && markdown.Contains("修复验收") && markdown.Contains("source1.hasWarning") &&
                markdown.Contains("故障版本 1.1.2") && markdown.Contains("证据索引"), "导出内容不能复核故障与验收。");
            relay.EvidenceVersion = 2;
            var result = client.SendAsync(held, Endpoint).GetAwaiter().GetResult();
            Check(result.IssueNumber == 72 && relay.Calls == 3 && relay.Json == queued.Json, "升级后未沿用已审核的原始提案。");
        });

        test("TASK-114 配方预检与解码反馈分别协商，旧服务仅预检，原稿可导出和重试", () =>
        {
            foreach (string name in new[] { "preflight", "decode" })
            {
                var (portable, store, proposal) = Approved(work, name);
                var relay = new Relay { EvidenceVersion = 2 };
                using var client = new IssueProposalDelivery(portable, relay);
                var queued = client.Enqueue(client.Preview(proposal.ProposalId, Endpoint));
                string fact = name == "decode" ? "decode.format" : "submissionPreflight.field";
                Check(queued.Json.Contains(fact), "缺少受控证据。");
                var held = client.SendAsync(queued, Endpoint).GetAwaiter().GetResult();
                Check(held.Status == "unsupported" && relay.Calls == 1 && relay.Json == null && held.Json == queued.Json,
                    "不支持的证据被发送或更改。");
                string path = Path.Combine(portable, "offline.json");
                store.Export(proposal.ProposalId, proposal.Revision, path);
                Check(File.ReadAllText(path).Contains(fact), "离线导出缺少受控事实。");
                relay.Preflight = name == "preflight";
                relay.Decode = name == "decode";
                using var reopened = new IssueProposalDelivery(portable, relay);
                var result = reopened.SendAsync(reopened.Get(proposal.ProposalId)!, Endpoint).GetAwaiter().GetResult();
                Check(result.IssueNumber == 72 && relay.Calls == 3 && relay.Json == queued.Json, "升级后未按原稿投递。");
            }
        });

        test("TASK-078 旧中转只请求健康端点，队列可撤回，修订后旧预览失效", () =>
        {
            var (portable, store, proposal) = Approved(work, "legacy");
            var relay = new Relay { SupportsIssues = false };
            using var client = new IssueProposalDelivery(portable, relay);
            var preview = client.Preview(proposal.ProposalId, Endpoint);
            var result = client.SendAsync(client.Enqueue(preview), Endpoint).GetAwaiter().GetResult();
            Check(result.Status == "unsupported" && relay.Calls == 1 && relay.Json == null, "把问题提案发给了旧版服务。");
            client.Withdraw(proposal.ProposalId);
            Check(client.Get(proposal.ProposalId) == null && store.Get(proposal.ProposalId).Status == "approved", "撤回未生效。");
            var edited = store.Edit(proposal.ProposalId, proposal.Revision, proposal.Draft with { Title = "Edited" });
            store.Review(edited.ProposalId, edited.Revision, "approved");
            Reject(() => client.Enqueue(preview));
        });

        test("TASK-078 收件需要有效编号、成功状态和明确结果，回执异常重试沿用事件 ID", () =>
        {
            var (portable, _, proposal) = Approved(work, "unconfirmed");
            var relay = new Relay();
            using var client = new IssueProposalDelivery(portable, relay);
            var info = client.Enqueue(client.Preview(proposal.ProposalId, Endpoint));
            string reviewed = info.Json;
            foreach (string invalid in new[] { "", "{}", """{"ok":true,"status":"created"}""",
                """{"ok":false,"issueNumber":9,"status":"created"}""",
                """{"ok":true,"issueNumber":9,"status":"received"}""",
                """{"ok":true,"issueNumber":0,"status":"created"}""", new string('x', 4097) })
            {
                relay.Response = invalid;
                info = client.SendAsync(info, Endpoint).GetAwaiter().GetResult();
                Check(info.Status == "unconfirmed" && info.IssueNumber == null && relay.Json == reviewed, "错误回执被视为已收件。");
            }
            relay.Response = """{"ok":true,"status":"deduplicated","issueNumber":99}""";
            info = client.SendAsync(info, Endpoint).GetAwaiter().GetResult();
            Check(info.IssueNumber == 99 && relay.Json == reviewed, "重试更换了原始事件。");
        });

        test("TASK-078 限流时间跨重开生效，重试服务器故障仍保留原始提案", () =>
        {
            var (portable, _, proposal) = Approved(work, "retry");
            var clock = new Clock();
            var relay = new Relay { Code = 429 };
            using var client = new IssueProposalDelivery(portable, relay, clock);
            var queued = client.Enqueue(client.Preview(proposal.ProposalId, Endpoint));
            var result = client.SendAsync(queued, Endpoint).GetAwaiter().GetResult();
            Check(result.Status == "retry" && result.NextRetryUtc == clock.Utc.AddMinutes(5), "未遵循 Retry-After。");
            var retry = new Relay { Code = 503 };
            using var reopened = new IssueProposalDelivery(portable, retry, clock);
            reopened.SendAsync(result, Endpoint).GetAwaiter().GetResult();
            Check(retry.Calls == 0, "冷却中重开后仍然发起网络请求。");
            clock.Utc = clock.Utc.AddMinutes(6);
            var later = reopened.SendAsync(result, Endpoint).GetAwaiter().GetResult();
            Check(later.Status == "retry" && retry.Json == queued.Json, "中转失败后未保留提案。");
        });

        test("TASK-078 人工提案取消后可重开，已审队列被改写时拒绝投递", () =>
        {
            var (portable, _, proposal) = Approved(work, "tamper");
            var relay = new Relay();
            using var client = new IssueProposalDelivery(portable, relay);
            var queued = client.Enqueue(client.Preview(proposal.ProposalId, Endpoint));
            using var cancel = new CancellationTokenSource();
            cancel.Cancel();
            try { client.SendAsync(queued, Endpoint, cancel.Token).GetAwaiter().GetResult(); }
            catch (OperationCanceledException) { }
            Check(client.Get(proposal.ProposalId) == queued && relay.Calls == 0, "取消后队列变化。");
            string path = Directory.GetFiles(Path.Combine(portable, "Data", "issue-proposals", "outbox"), "*.json").Single();
            File.WriteAllText(path, File.ReadAllText(path).Replace("Zero export", "Forged body"));
            Reject(() => client.SendAsync(queued, Endpoint).GetAwaiter().GetResult());
            Check(relay.Calls == 0, "篡改内容被发送。");
            client.Withdraw(proposal.ProposalId);
        });

        test("TASK-078 删除待发和已收件记录只影响选中项，重提后旧确认失效", () =>
        {
            var (portable, store, proposal) = Approved(work, "delete-record");
            var relay = new Relay();
            using var client = new IssueProposalDelivery(portable, relay);
            using var other = new IssueProposalDelivery(portable, new Relay());
            string id = proposal.ProposalId;
            var related = store.Submit(proposal.Draft with { EvidenceRefs = ["E2"] });
            var preview = client.Preview(id, Endpoint);
            Reject(() => client.DeleteRecord(id, proposal.Revision, proposal.Status, proposal.UpdatedUtc));
            var queued = client.Enqueue(preview);
            var current = store.Get(id);
            Reject(() => other.DeleteRecord(id, current.Revision + 1, current.Status, current.UpdatedUtc));
            Reject(() => other.DeleteRecord(id, current.Revision, "delivered", current.UpdatedUtc));
            Reject(() => other.DeleteRecord(id, current.Revision, current.Status, current.UpdatedUtc.AddTicks(1)));
            Check(other.Get(id) == queued, "过期删除请求改变了队列。");
            other.DeleteRecord(id, current.Revision, current.Status, current.UpdatedUtc);
            Check(store.List().Single().ProposalId == related.ProposalId && client.List().Length == 0 &&
                client.Get(id) == null && relay.Calls == 0, "删除影响其他提案或触发了联网。");

            var again = store.Submit(proposal.Draft);
            Check(again.ProposalId == id && again.Status == "pending-review", "共享证据失效或重新提交继承了批准。");
            Reject(() => other.DeleteRecord(id, again.Revision, again.Status, again.UpdatedUtc));
            store.Review(id, again.Revision, "approved");
            Reject(() => client.Enqueue(preview));
            var fresh = client.Enqueue(client.Preview(id, Endpoint));
            Reject(() => other.DeleteRecord(id, current.Revision, current.Status, current.UpdatedUtc));
            Reject(() => client.SendAsync(queued, Endpoint).GetAwaiter().GetResult());
            Check(other.Get(id) == fresh && relay.Calls == 0, "旧记录影响了重新创建的提案。");
            var receipt = client.SendAsync(fresh, Endpoint).GetAwaiter().GetResult();
            var delivered = store.Get(id);
            Check(delivered.Status == "delivered" && receipt.IssueNumber == 72, "模拟投递失败。");
            string exported = Path.Combine(portable, "keep.md");
            var exportedRecord = store.Export(id, delivered.Revision, exported);
            string original = File.ReadAllText(exported);
            other.DeleteRecord(id, delivered.Revision, delivered.Status, exportedRecord.UpdatedUtc);
            Check(new IssueProposalStore(portable).List().Single().ProposalId == related.ProposalId &&
                client.Get(id) == null && !File.Exists(Path.Combine(portable, "Data", "issue-proposals", "outbox", id + ".json")) &&
                File.ReadAllText(exported) == original && relay.Calls == 2, "删除后残留回执、修改了导出文件或发生额外联网。");
        });

        test("TASK-078 删除操作检查发送租约和文件锁，支持清理历史记录", () =>
        {
            var (portable, store, proposal) = Pending(work, "delete-inflight");
            var relay = new Relay();
            using var client = new IssueProposalDelivery(portable, relay);
            using var other = new IssueProposalDelivery(portable, new Relay());
            string id = proposal.ProposalId;
            foreach (string status in new[] { "deferred", "withdrawn", "rejected" })
            {
                var history = store.Review(id, proposal.Revision, status);
                other.DeleteRecord(id, history.Revision, status, history.UpdatedUtc);
                Check(store.List().Count == 0 && client.List().Length == 0, "处理记录未删除。");
                proposal = store.Submit(proposal.Draft);
            }
            var queued = client.ApproveAndEnqueue(client.PreviewApproval(id, proposal.Revision, Endpoint), Endpoint);
            var current = store.Get(id);
            if (OperatingSystem.IsWindows())
            {
                foreach (var folder in new[] { "proposals", "outbox" })
                {
                    using var locked = File.OpenRead(Path.Combine(portable, "Data", "issue-proposals", folder, id + ".json"));
                    try
                    {
                        other.DeleteRecord(id, current.Revision, current.Status, current.UpdatedUtc);
                        throw new InvalidOperationException("锁定的记录被意外删除。");
                    }
                    catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
                    Check(store.Get(id).Status == "queued" && client.Get(id) == queued, "删除中断后提案或信封丢失。");
                }
            }
            bool blocked = false;
            relay.OnHealth = () =>
            {
                Reject(() => other.DeleteRecord(id, current.Revision, current.Status, current.UpdatedUtc));
                blocked = true;
            };
            var receipt = client.SendAsync(queued, Endpoint).GetAwaiter().GetResult();
            Check(blocked && receipt.IssueNumber == 72 && other.Get(id) == receipt, "删除与正在发送的操作发生竞争。");
            Reject(() => other.DeleteRecord(id, current.Revision, current.Status, current.UpdatedUtc));
        });

        test("TASK-078 删除中断时按提案状态恢复，受损的待发副本仍可清理", () =>
        {
            var (portable, store, proposal) = Approved(work, "delete-recovery");
            var relay = new Relay();
            using var client = new IssueProposalDelivery(portable, relay);
            string id = proposal.ProposalId;
            var queued = client.Enqueue(client.Preview(id, Endpoint));
            string data = Path.Combine(portable, "Data", "issue-proposals");
            string envelope = Path.Combine(data, "outbox", id + ".json");
            string staged = Path.ChangeExtension(envelope, ".deleting");
            File.Move(envelope, staged);
            Check(client.List().Single() == queued && File.Exists(envelope) && !File.Exists(staged),
                "提交删除前中断，未恢复原始信封。");
            File.Move(envelope, staged);
            File.Delete(Path.Combine(data, "proposals", id + ".json"));
            Check(client.List().Length == 0 && !File.Exists(staged), "提交删除后中断，遗留的信封未清理。");
            var again = store.Submit(proposal.Draft);
            client.ApproveAndEnqueue(client.PreviewApproval(id, again.Revision, Endpoint), Endpoint);
            var current = store.Get(id);
            File.WriteAllText(envelope, "{");
            client.DeleteRecord(id, current.Revision, current.Status, current.UpdatedUtc);
            Check(store.List().Count == 0 && client.Get(id) == null && relay.Calls == 0, "受损队列未清理或误触发投递。");
        });

        if (Task057TelemetryRecipeAndTitleTests.FindNode() is { } node)
            test("TASK-078 客户端原始提案字节经本地 Worker 写入模拟私有 Issue 并去重", () => RunWorker(work, node));
    }

    private static (string, IssueProposalStore, IssueProposal) Approved(string work, string name)
    {
        var (root, store, proposal) = Pending(work, name);
        return (root, store, store.Review(proposal.ProposalId, proposal.Revision, "approved"));
    }

    private static (string, IssueProposalStore, IssueProposal) Pending(string work, string name)
    {
        string root = Directory.CreateDirectory(Path.Combine(work, name)).FullName;
        var store = new IssueProposalStore(root);
        var evidence = name switch
        {
            "preflight" => store.Prepare(JsonSerializer.SerializeToElement(new { command = "local-engine propose",
                data = new { submissionPreflight = new { stage = "payload", rule = "signature-content", field = "magicHex" } } })),
            "decode" => store.Prepare(JsonSerializer.SerializeToElement(new { command = "decode", data = new { format = "png" } })),
            _ => store.Prepare(JsonSerializer.SerializeToElement(new { schemaVersion = 1, command = "extract",
            appVersion = "1.1.2", exitCode = 2, ok = true, data = new { assets = 0, engine = "unknown",
                packages = name is "extended" or "worker" ? new { coverage = new[] {
                    new { format = "EVB", source = "local.exe", warning = "", directoryEntries = 6, exported = 0, unexported = 6 }
                } } : null } }))
        };
        var proposal = store.Submit(new IssueDraft
        {
            EvidenceId = evidence.EvidenceId, Category = "bug", Title = "Zero export", Reproduction = "Run extract",
            Actual = "零项", Expected = "Explain zero", Impact = "No result", ProposedChange = "Explain", Acceptance = "Warn on empty",
            EvidenceRefs = ["E1"]
        });
        return (root, store, proposal);
    }

    private sealed class Clock : TimeProvider
    {
        internal DateTimeOffset Utc = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => Utc;
    }

    private sealed class Relay : HttpMessageHandler
    {
        public int Calls;
        public Action? OnHealth;
        public bool SupportsIssues = true;
        public bool Preflight;
        public bool Decode;
        public int? EvidenceVersion;
        public string? Json;
        public int Code = 202;
        public string Response = """{"ok":true,"status":"created","issueNumber":72}""";

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            ++Calls;
            if (request.Method == HttpMethod.Get && request.RequestUri?.AbsolutePath == "/health")
            {
                OnHealth?.Invoke();
                var capabilities = new { ok = true, githubConfigured = true, issueEvidenceVersion = EvidenceVersion,
                    submissionPreflightFacts = Preflight, decodeIssues = Decode,
                    supportedKinds = SupportsIssues ? new[] { "issue-proposal" } : Array.Empty<string>() };
                return new(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(capabilities)) };
            }
            Check(request.Method == HttpMethod.Post && request.RequestUri?.AbsoluteUri == Endpoint, "投递目标错误。");
            Json = await request.Content!.ReadAsStringAsync(token).ConfigureAwait(false);
            var result = new HttpResponseMessage((HttpStatusCode)Code) { Content = new StringContent(Response) };
            if (Code == 429) result.Headers.Add("Retry-After", "300");
            return result;
        }
    }

    private static void RunWorker(string work, string node)
    {
        var (portable, _, proposal) = Approved(work, "worker");
        using var client = new IssueProposalDelivery(portable);
        var queued = client.Enqueue(client.Preview(proposal.ProposalId, Endpoint));
        var start = new ProcessStartInfo(node)
        {
            WorkingDirectory = work, UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true,
            RedirectStandardOutput = true, RedirectStandardError = true, StandardInputEncoding = new UTF8Encoding(false)
        };
        start.ArgumentList.Add("--input-type=module");
        start.ArgumentList.Add("--eval");
        start.ArgumentList.Add("""
            import assert from 'node:assert/strict';
            import {readFileSync} from 'node:fs';
            const source = readFileSync(process.argv[1], 'utf8') + '\nexport {feedbackIds, submissionPreflightFacts};';
            const {handleRequest, feedbackIds, submissionPreflightFacts} =
                await import('data:text/javascript;base64,' + Buffer.from(source).toString('base64'));
            const kv = new Map(), writes = [];
            const env = {GITHUB_TOKEN:'mock', GITHUB_REPO:'test/private',
              BLUEBOX_TELEMETRY_KV:{get: async (k,t) => (t==='json' && kv.has(k)) ? JSON.parse(kv.get(k)) : kv.get(k),
                                    put: async (k,v) => kv.set(k,v)}};
            const { payload, ids, preflight } = JSON.parse(readFileSync(0, 'utf8'));
            assert.deepEqual([...feedbackIds].sort(), ids.sort());
            assert.deepEqual(submissionPreflightFacts, preflight);
            const github = async (url,args) => { writes.push(JSON.parse(args.body)); return Response.json({number:78}, {status:201}); };
            const deliver = () => handleRequest(new Request('https://test.invalid/v1/events', {
              method:'POST', headers:{'content-type':'application/json'}, body:payload }),env,{},github);
            const first = await (await deliver()).json();
            assert.equal(first.issueNumber,78);
            assert.equal(first.status,'created');
            assert.equal((await (await deliver()).json()).status,'deduplicated');
            assert.equal(writes.length,1);
            assert.ok(writes[0].body.includes('包内警告 无') && writes[0].body.includes('目录项 6'));
            assert.ok(writes[0].body.includes('零项') && writes[0].body.includes('Warn on empty'));
            """);
        start.ArgumentList.Add(Path.Combine(Task057TelemetryRecipeAndTitleTests.RepositoryRoot(), "infra", "telemetry-worker", "src", "index.js"));
        using var process = Process.Start(start) ?? throw new InvalidOperationException("无法启动 Node。");
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        var catalog = (Lazy<HashSet<string>>)typeof(AgentFormatDb).GetField("FeedbackIdentifiers",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!.GetValue(null)!;
        var ids = catalog.Value.Where(s => System.Text.RegularExpressions.Regex.IsMatch(s, @"\A[A-Za-z0-9][A-Za-z0-9_+-]{0,63}\z"))
            .Select(s => s.ToLowerInvariant()).Distinct().ToArray();
        process.StandardInput.Write(JsonSerializer.Serialize(new { payload = queued.Json, ids, preflight = IssueProposalEvidence.PreflightFacts }));
        process.StandardInput.Close();
        if (!process.WaitForExit(20_000))
        {
            process.Kill(entireProcessTree: true);
            throw new TimeoutException("Worker 联测超时。");
        }
        Check(process.ExitCode == 0, (stdout.Result + stderr.Result)[..Math.Min(500, stdout.Result.Length + stderr.Result.Length)]);
    }

    private static void Reject(Action action)
    {
        try { action(); }
        catch (Exception error) when (error is InvalidDataException or InvalidOperationException or ArgumentException) { return; }
        throw new InvalidOperationException("预期拒绝操作。");
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
