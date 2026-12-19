using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using BlueBox.Core;
using BlueBox.Desktop;
using static Task051LocalEngineUiTests;
using EngineFixture = Task051LocalEngineUiTests.Fixture;
using TelemetryWindow = Task056TelemetryUiTests.TelemetryWindowFixture;

internal static class Task060SubmissionModeTests
{
    internal static void Run(string root, Action<string, Action> test, Action<Task> pump)
    {
        string work = Directory.CreateDirectory(Path.Combine(root, "task060-submission-mode")).FullName;
        test("TASK-060 同一扫描的自动采集和桌面单次手动反馈来源不同、指纹相同", () =>
        {
            using var fixture = new TelemetryWindow(work, "unknown-feedback", pump);
            var scan = fixture.Scan(fixture.UnknownFolder());
            string portable = Path.Combine(work, "automatic-collection");
            new UserSettingsStore(UserSettingsStore.GetDefaultPath(portable))
                .UpdateTelemetryPreferences(enabled: true, collectUnknownEngines: true, endpointUrl: "https://example.invalid/v1/events");
            var relay = new CapturingRelay();
            var coordinator = new TelemetryCoordinator(portable, handler: relay);
            JsonElement automatic;
            try
            {
                Check(coordinator.TryCollectUnknownEngine(scan), "未成功入队自动采集线索。");
                var request = relay.Request.Task.WaitAsync(TimeSpan.FromSeconds(10));
                pump(request);
                automatic = request.GetAwaiter().GetResult();
            }
            finally { pump(coordinator.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10))); }

            JsonElement preview = default;
            fixture.Window.ConfirmManualTelemetry = json =>
            {
                using var document = JsonDocument.Parse(json);
                preview = document.RootElement.Clone();
                return (true, null);
            };
            fixture.Click("ManualUnknownFeedbackButton");
            fixture.Wait(() => fixture.Outbox.GetSummary().SentCount == 1);
            var manual = fixture.Requests.Single();
            Check(Mode(automatic) == "auto" && Mode(preview) == "manual" && Mode(manual) == "manual",
                "自动投递或无附言的桌面手动反馈未标注正确来源。");
            Check(JsonElement.DeepEquals(preview, manual) && !manual.TryGetProperty("userNote", out _),
                "无附言的手动发送与确认预览不一致。");
            Check(automatic.GetProperty("fingerprintHash").GetString() == manual.GetProperty("fingerprintHash").GetString() &&
                JsonElement.DeepEquals(automatic.GetProperty("payload"), manual.GetProperty("payload")) &&
                !fixture.Settings.Read().TelemetryEnabled, "来源改变了指纹、业务载荷或长期授权。");
        });

        test("TASK-060 未知引擎按附言标注默认来源并优先采用显式值", () =>
        {
            var scan = Unknown();
            Check(Mode(Wire(TelemetrySanitizer.CreateUnknownEngine(scan))) == "auto" &&
                Mode(Wire(TelemetrySanitizer.CreateUnknownEngine(scan, ""))) == "manual" &&
                Mode(Wire(TelemetrySanitizer.CreateUnknownEngine(scan, "已复核结构。"))) == "manual",
                "缺省来源没有按是否提供附言判定。");
            Check(Mode(Wire(TelemetrySanitizer.CreateUnknownEngine(scan, submissionMode: "manual"))) == "manual" &&
                Mode(Wire(TelemetrySanitizer.CreateUnknownEngine(scan, "已复核结构。", submissionMode: "auto"))) == "auto",
                "显式来源没有覆盖附言推断。");
        });

        test("TASK-060 解包异常固定标注为自动采集", () =>
        {
            Check(Mode(Wire(ExtractFailure())) == "auto", "解包异常信封缺少自动来源。");
        });

        test("TASK-060 配方预览、用户确认和入队保持手动来源与已审核字节", () =>
        {
            var preview = Recipe(work, "signed-preview");
            string portable = Path.Combine(work, "recipe-outbox");
            var outbox = new TelemetryOutbox(portable);
            Check(Mode(Wire(preview)) == "manual", "本机配方预览缺少手动来源。");
            Check(outbox.EnqueueRecipe(preview) &&
                outbox.ReadPendingJson(preview.EventId) == Encoding.UTF8.GetString(TelemetrySanitizer.ValidateAndSerialize(preview)),
                "本机配方入队后没有保持审核时的字节。");
        });

        test("TASK-060 信封校验只接受两种来源值并兼容缺省与 null", () =>
        {
            var envelope = TelemetrySanitizer.CreateUnknownEngine(Unknown());
            foreach (string invalid in new[] { "\"\"", "\"AUTO\"", "\"Manual\"", "\"script\"", "\"manual \"", "1", "true", "{}" })
            {
                try
                {
                    _ = TelemetrySanitizer.ReadValidated(JsonWithMode(envelope, invalid));
                    throw new InvalidOperationException("接受了非法来源 " + invalid);
                }
                catch (InvalidDataException) { }
            }
            foreach (string valid in new[] { "auto", "manual" })
            {
                var restored = TelemetrySanitizer.ReadValidated(JsonWithMode(envelope, JsonSerializer.Serialize(valid)));
                Check(Mode(Wire(restored)) == valid && restored.FingerprintHash == envelope.FingerprintHash,
                    "合法来源无法往返或改变了既有指纹。");
            }
            var legacy = TelemetrySanitizer.ReadValidated(JsonWithMode(envelope, null));
            var withNull = TelemetrySanitizer.ReadValidated(JsonWithMode(envelope, "null"));
            Check(!Wire(legacy).TryGetProperty("submissionMode", out _) && !Wire(withNull).TryGetProperty("submissionMode", out _) &&
                legacy.FingerprintHash == envelope.FingerprintHash && withNull.FingerprintHash == envelope.FingerprintHash,
                "历史信封与显式 null 应保持可读并在序列化时省略来源。");
        });

        test("TASK-060 WPF 发件箱显示显式及历史来源，明文预览保持实存内容", () =>
        {
            using var fixture = new TelemetryWindow(work, "legacy-and-current", pump);
            var automatic = TelemetrySanitizer.CreateUnknownEngine(Unknown());
            var manual = TelemetrySanitizer.CreateUnknownEngine(Unknown());
            var recipe = Recipe(work, "legacy-recipe");
            var oldRecipe = TelemetrySanitizer.ReadValidated(JsonWithMode(recipe, null));
            byte[] oldRecipeBytes = TelemetrySanitizer.ValidateAndSerialize(oldRecipe);
            oldRecipe = oldRecipe with { LocalRecipeReceipt = TelemetryRecipeReceipt.Create(oldRecipeBytes) };
            var oldAuto = TelemetrySanitizer.ReadValidated(JsonWithMode(automatic, null));
            var oldManual = TelemetrySanitizer.ReadValidated(JsonWithMode(manual, null));
            var newManual = TelemetrySanitizer.CreateUnknownEngine(Unknown(), "已复核结构。");
            var newAuto = ExtractFailure();
            Check(fixture.Outbox.Enqueue(oldAuto) && fixture.Outbox.EnqueueManual(oldManual) &&
                fixture.Outbox.EnqueueRecipe(oldRecipe) && fixture.Outbox.Enqueue(newManual) && fixture.Outbox.Enqueue(newAuto),
                "无法载入新旧混合的待发队列。");
            Check(fixture.Outbox.ReadPendingJson(oldRecipe.EventId) == Encoding.UTF8.GetString(oldRecipeBytes),
                "读取历史配方改变了签收时的原有字节。");

            fixture.Click("OpenTelemetrySettingsButton");
            var panel = fixture.Control<TelemetrySettingsPanel>("TelemetrySettingsView");
            var list = Find<ListBox>(panel, "TelemetryPendingList");
            string[] labels = ["未知引擎线索 · 自动采集", "未知引擎线索 · 手动提交", "本机引擎配方 · 手动提交",
                "未知引擎线索 · 手动提交", "解包异常线索 · 自动采集"];
            fixture.Wait(() => list.Items.Count == labels.Length);
            for (int i = 0; i < labels.Length; i++)
            {
                list.ScrollIntoView(list.Items[i]);
                list.UpdateLayout();
                Check(list.ItemContainerGenerator.ContainerFromIndex(i) is DependencyObject row && HasText(row, labels[i]),
                    "发件箱行缺少来源标识 " + labels[i]);
            }

            var preview = Find<TextBox>(panel, "TelemetryPreviewBox");
            var previewButton = Find<Button>(panel, "PreviewTelemetryButton");
            list.SelectedValue = oldManual.EventId;
            fixture.Wait(() => previewButton.IsEnabled && Equals(list.SelectedValue, oldManual.EventId));
            Click(previewButton);
            fixture.Wait(() => preview.IsVisible && preview.Text.Length > 0);
            using (var json = JsonDocument.Parse(preview.Text))
                Check(!json.RootElement.TryGetProperty("submissionMode", out _), "历史来源推断写回了原始信封。");
            list.SelectedValue = newManual.EventId;
            fixture.Wait(() => previewButton.IsEnabled && Equals(list.SelectedValue, newManual.EventId));
            Click(previewButton);
            fixture.Wait(() => preview.IsVisible && preview.Text.Length > 0);
            using (var json = JsonDocument.Parse(preview.Text))
                Check(Mode(json.RootElement) == "manual" && json.RootElement.GetProperty("eventId").GetString() == newManual.EventId &&
                    fixture.Requests.IsEmpty, "明文预览没有显示所选信封的原有来源，或访问了网络。");
        });

        if (Task057TelemetryRecipeAndTitleTests.FindNode() is { } node)
            test("TASK-060 Node Worker 接收实际客户端信封、生成来源标签并按同指纹聚合", () => CheckWorker(work, node));
    }

    private static ScanResult Unknown() => new() { FilesVisited = 1, ExtensionCounts = new() { [".dat"] = 1 } };

    private static TelemetryEventEnvelope ExtractFailure() => TelemetrySanitizer.CreateExtractFailure(new()
    {
        EngineId = "kirikiri", Format = "xp3", ErrorCategory = TelemetryErrorCategory.Rejected
    });

    private static TelemetryEventEnvelope Recipe(string work, string label)
    {
        var fixture = new EngineFixture(work, label);
        var record = fixture.Store.ConfirmProposal(fixture.Propose("来源标记测试配方"));
        var preview = TelemetrySanitizer.CreateLocalEngineRecipe(fixture.Store, record.Id);
        var confirmed = TelemetrySanitizer.ConfirmLocalEngineRecipe(fixture.Store, record.Id, preview);
        Check(Wire(preview).GetRawText() == Wire(confirmed).GetRawText(), "无附言确认改变了预览信封。");
        return confirmed;
    }

    private static JsonElement Wire(TelemetryEventEnvelope envelope)
    {
        using var document = JsonDocument.Parse(TelemetrySanitizer.ValidateAndSerialize(envelope));
        return document.RootElement.Clone();
    }

    private static string? Mode(JsonElement envelope) =>
        envelope.TryGetProperty("submissionMode", out var mode) ? mode.GetString() : null;

    private static byte[] JsonWithMode(TelemetryEventEnvelope envelope, string? modeJson)
    {
        var json = JsonNode.Parse(TelemetrySanitizer.ValidateAndSerialize(envelope))!.AsObject();
        if (modeJson == null) json.Remove("submissionMode");
        else json["submissionMode"] = JsonNode.Parse(modeJson);
        return Encoding.UTF8.GetBytes(json.ToJsonString());
    }

    private static bool HasText(DependencyObject node, string text)
    {
        if (node is TextBlock label && label.Text == text) return true;
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(node); i++)
            if (HasText(VisualTreeHelper.GetChild(node, i), text)) return true;
        return false;
    }

    private static void CheckWorker(string work, string node)
    {
        var scan = Unknown();
        string autoFile = Path.Combine(work, "worker-auto.json");
        string manualFile = Path.Combine(work, "worker-manual.json");
        File.WriteAllBytes(autoFile, TelemetrySanitizer.ValidateAndSerialize(TelemetrySanitizer.CreateUnknownEngine(scan)));
        File.WriteAllBytes(manualFile, TelemetrySanitizer.ValidateAndSerialize(TelemetrySanitizer.CreateUnknownEngine(scan, submissionMode: "manual")));
        var start = new ProcessStartInfo(node)
        {
            WorkingDirectory = work, UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true, StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8
        };
        start.ArgumentList.Add("--input-type=module");
        start.ArgumentList.Add("--eval");
        start.ArgumentList.Add("""
            import assert from "node:assert/strict";
            import { readFileSync } from "node:fs";
            const [source, ...files] = process.argv.slice(1);
            const { validateEvent, handleRequest } = await import("data:text/javascript;base64," + readFileSync(source).toString("base64"));
            globalThis.fetch = () => { throw new Error("Network access is not part of this test."); };

            function fixture() {
              const calls = [], records = new Map();
              const env = {
                GITHUB_REPO: "bluebox/telemetry-test", GITHUB_TOKEN: "test-token",
                BLUEBOX_TELEMETRY_KV: {
                  get: async key => records.has(key) ? JSON.parse(records.get(key)) : null,
                  put: async (key, value) => records.set(key, value),
                },
              };
              const submit = async body => {
                const response = await handleRequest(new Request("https://example.invalid/v1/events", {
                  method: "POST", headers: { "content-type": "application/json" }, body,
                }), env, {}, async (url, options) => {
                  calls.push({ url, body: JSON.parse(options.body) });
                  return new Response(JSON.stringify({ number: 42 }), { status: 201 });
                });
                assert.equal(response.status, 202);
                return response.json();
              };
              return { calls, submit };
            }

            const auto = fixture(), manual = fixture();
            const bodies = files.map(file => readFileSync(file));
            for (const [index, scenario, mode, title] of [[0, auto, "auto", "自动采集"], [1, manual, "manual", "用户提交"]]) {
              const event = JSON.parse(bodies[index].toString("utf8"));
              assert.equal(event.submissionMode, mode);
              assert.equal(event.userNote, undefined);
              assert.equal(validateEvent(event).ok, true);
              const result = await scenario.submit(bodies[index]);
              assert.equal(result.status, "created");
              assert.equal(scenario.calls.length, 1);
              const issue = scenario.calls[0].body;
              assert.ok(issue.labels.includes("source:" + mode));
              assert.ok(issue.body.split("\n").includes("| Source | \x60" + mode + "\x60 (" + title + ") |"));
            }
            const aggregated = await auto.submit(bodies[1]);
            assert.deepEqual(aggregated, { ok: true, status: "aggregated", issueNumber: 42, count: 2 });
            assert.equal(auto.calls.length, 2);
            assert.ok(auto.calls[1].url.endsWith("/issues/42/comments"));
            assert.ok(auto.calls[1].body.body.includes("seen sources: \x60auto\x60, \x60manual\x60"));
            console.log("TASK-060 Worker: source:auto / source:manual, Source rows, same-fingerprint aggregation verified");
            """);
        start.ArgumentList.Add("--");
        start.ArgumentList.Add(Path.Combine(Task057TelemetryRecipeAndTitleTests.RepositoryRoot(), "infra", "telemetry-worker", "src", "index.js"));
        start.ArgumentList.Add(autoFile);
        start.ArgumentList.Add(manualFile);
        using var process = Process.Start(start) ?? throw new InvalidOperationException("无法启动本机 Node.js。");
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        if (!process.WaitForExit(25_000))
        {
            process.Kill(entireProcessTree: true);
            throw new TimeoutException("本机 Node Worker 互检超时。");
        }
        string errors = stderr.GetAwaiter().GetResult();
        string output = stdout.GetAwaiter().GetResult();
        Check(process.ExitCode == 0, "本机 Worker 拒绝信封、缺少来源标识或未正确聚合。" + errors + output);
        Console.Write(output);
    }

    private sealed class CapturingRelay : HttpMessageHandler
    {
        internal TaskCompletionSource<JsonElement> Request { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            using var document = JsonDocument.Parse(await request.Content!.ReadAsByteArrayAsync(token).ConfigureAwait(false));
            Request.TrySetResult(document.RootElement.Clone());
            return new(HttpStatusCode.Accepted)
            {
                Content = new StringContent("""{"ok":true,"status":"created","issueNumber":42}""", Encoding.UTF8, "application/json")
            };
        }
    }
}
