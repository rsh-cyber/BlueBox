using System.IO;
using System.Text.Json;
using BlueBox.Core;
using static Task029CliTests;

internal static class Task078ProposalTests
{
    private static IssueDraft Sample(string evidenceId) => new()
    {
        EvidenceId = evidenceId, Category = "bug", Title = "试提取没有成果却登记",
        Reproduction = "用空设置提取一个未知封包并请求登记", Actual = "零资产进入资源库",
        Expected = "保留诊断并跳过登记", Impact = "批处理把诊断当作成果",
        ProposedChange = "按实际产物判断登记条件", Acceptance = "零资产时资源库记录数不增加", EvidenceRefs = ["E1"]
    };

    private static JsonElement Legacy() => JsonSerializer.SerializeToElement(new
    {
        schemaVersion = 1, command = "extract", ok = true, exitCode = 2,
        data = new { source = @"D:\PrivateUser\Folder", assets = 0, registration = new { registered = true } },
        warnings = new[] { "hidden-warning" }
    });

    private static void Reject(Action operation)
    {
        try { operation(); }
        catch (Exception error) when (error is InvalidDataException or ArgumentException) { return; }
        throw new InvalidDataException("Invalid operation accepted.");
    }

    internal static void Run(string root, Action<string, Action> test)
    {
        string work = Directory.CreateDirectory(Path.Combine(root, "task078-proposals")).FullName;
        ArchiveFeedbackTests.Run(work, test);
        test("TASK-078 existing CLI and MCP reports produce one local proposal and no network queue", () =>
        {
            string portable = Path.Combine(work, "portable");
            string executable = Task032WorkspaceTests.CopyCli(portable);
            var input = Path.Combine(work, "legacy.json");
            DataJson.Save(input, Legacy());
            var prepared = InvokeFrom(executable, "issue-proposal", "prepare", input, "--quiet");
            Expect(prepared, 0, "issue-proposal prepare");
            string evidenceId = prepared.Data.GetProperty("evidenceId").GetString()!;
            var draft = Sample(evidenceId);
            var draftPath = Path.Combine(work, "draft.json");
            DataJson.Save(draftPath, draft);
            var submitted = InvokeFrom(executable, "issue-proposal", "submit", draftPath, "--quiet");
            Expect(submitted, 0, "issue-proposal submit");
            var id = submitted.Data.GetProperty("proposalId").GetString()!;
            using var client = new Task031McpClient(work, executable: executable);
            client.Initialize();
            var mcp = client.Call("bluebox_issue_proposal_prepare", new { report = Legacy() }).GetProperty("data");
            Require(evidenceId == mcp.GetProperty("evidenceId").GetString(), "CLI and MCP evidence diverged.");
            foreach (JsonElement preparation in new[] { prepared.Data, mcp })
            {
                string guidance = preparation.GetProperty("guidance").GetString()!;
                Require(guidance.Contains("问题反馈") && guidance.Contains("本机引擎") && guidance.Contains("官方"),
                    "CLI/MCP preparation must explain which channel to choose.");
                var guide = preparation.GetProperty("writingGuide");
                string actual = guide.GetProperty("actual").GetString()!;
                Require(actual.Contains("抽验") && actual.Contains("未验证") &&
                    guide.GetProperty("reproduction").GetString()!.Contains("发行版"), "Preparation lacks actionable guidance.");
                Require(!preparation.GetProperty("template").TryGetProperty("writingGuide", out _),
                    "The preparation guide leaked into the submitted draft.");
            }
            var result = client.Call("bluebox_issue_proposal_submit", new { draft }, contentLength: true).GetProperty("data");
            Require(result.GetProperty("proposalId").GetString() == id && !result.GetProperty("sent").GetBoolean(),
                "MCP duplicate submission changed identity or sent a proposal.");
            var listed = InvokeFrom(executable, "issue-proposal", "list", "--quiet");
            Expect(listed, 0);
            Require(listed.Data.GetProperty("proposals").GetArrayLength() == 1, "Repeated draft was stored twice.");
            var shown = InvokeFrom(executable, "issue-proposal", "show", id, "--quiet");
            Expect(shown, 0);
            Require(shown.Data.GetProperty("status").GetString() == "pending-review" &&
                !Directory.Exists(Path.Combine(portable, "Data", "telemetry")) &&
                !Directory.Exists(Path.Combine(portable, "Data", "engine-library")), "The draft escaped the local review queue.");
        });

        test("TASK-078 盲测提案措辞只跟随实际运行的安装目录", () =>
        {
            string portable = Path.Combine(work, "build-mode-cli");
            string executable = Task032WorkspaceTests.CopyCli(portable);
            string input = Path.Combine(work, "build-mode-report.json");
            string storage = Directory.CreateDirectory(Path.Combine(work, "build-mode-data")).FullName;
            DataJson.Save(input, Legacy());
            string[] roundPrefix = [];
            string PrepareGuidance()
            {
                var result = InvokeFrom(executable, [.. roundPrefix, "issue-proposal", "prepare", input, "--portable-root", storage, "--quiet"]);
                Expect(result, 0);
                return result.Data.GetProperty("guidance").GetString()!;
            }
            File.WriteAllText(Path.Combine(storage, BlindTestMode.MarkerFileName), BlindTestMode.MarkerValue);
            Require(!PrepareGuidance().Contains("盲测"), "A data root changed the release build's instructions.");
            string marker = Path.Combine(portable, BlindTestMode.MarkerFileName);
            File.WriteAllText(marker, "unknown policy");
            Require(!PrepareGuidance().Contains("盲测"), "An invalid build marker was accepted.");
            File.WriteAllText(marker, BlindTestMode.MarkerValue + Environment.NewLine);
            Expect(InvokeFrom(executable, "issue-proposal", "prepare", input, "--portable-root", storage, "--quiet"), 1);
            var fresh = InvokeFrom(executable, "workspace", "--new-round", "--quiet");
            Expect(fresh, 0);
            var round = fresh.Data.GetProperty("blindWorkspace");
            roundPrefix = ["--round", round.GetProperty("roundId").GetString()!];
            storage = round.GetProperty("state").GetString()!;
            Require(PrepareGuidance().Contains(BlindTestMode.ProposalGuidance), "Marked executable lost the blind-test context.");
            using var client = new Task031McpClient(work, executable: executable, prefix: roundPrefix);
            client.Initialize();
            var data = client.Call("bluebox_issue_proposal_prepare", new { report = Legacy() }, contentLength: true)
                .GetProperty("data");
            Require(data.GetProperty("guidance").GetString()!.Contains(BlindTestMode.ProposalGuidance) &&
                data.GetProperty("writingGuide").GetProperty("title").GetString()!.Contains("主体封包"),
                "MCP must publish the same build-aware issue drafting guidance.");
        });

        test("TASK-078 按目标来源区分已命中故障、陌生引擎、待核来源和软件问题", () =>
        {
            var store = new IssueProposalStore(Path.Combine(work, "channel-guidance"));
            string Hint(string command, object data) => IssueProposalRouting.Guidance(
                store.Prepare(JsonSerializer.SerializeToElement(new { command, data })));
            var missed = Hint("extract", new { reasonCode = "no-recognized-entry", filesVisited = 8 });
            Require(missed.Contains("本机引擎") && missed.Contains("确认"), "Unknown engine should be verified locally first.");
            var mixed = Hint("diagnose", new { engine = "kirikiri", packages = new { coverage = new[]
            {
                new { source = "a.xp3", sourceRole = "primary" }, new { source = "b.xp3", sourceRole = "unknown" }
            } } });
            Require(mixed.Contains("分来源") && mixed.Contains("问题反馈") && mixed.Contains("本机引擎"),
                "A known project or extension must not classify every source in a mixed report.");
            foreach (string code in new[] { "scan-incomplete", "empty-source", "excluded-by-scope" })
                Require(!Hint("extract", new { reasonCode = code }).Contains("本机引擎"),
                    "An incomplete scan is not evidence of a missing engine.");
            Require(Hint("scan", new { truncated = true, filesVisited = 3 }).Contains("扫描范围"),
                "A truncated scan should trigger a scope check.");
            Require(Hint("local-engine propose", new { reasonCode = "source-root-missing" }).Contains("绑定"),
                "A missing source binding is not a new engine.");
            var preflight = store.Prepare(JsonSerializer.SerializeToElement(new { command = "local-engine propose", data = new {
                submissionPreflight = new { field = "magicHex", stage = "payload", rule = "signature-content", message = "PrivateDraftValue" } } }));
            Require(preflight.Facts.Any(f => f.Name == "submissionPreflight.field" && f.Value == "magicHex")
                && preflight.Facts.Any(f => f.Value == "signature-content") && !JsonSerializer.Serialize(preflight).Contains("PrivateDraftValue")
                && IssueProposalRouting.Guidance(preflight).Contains("投稿预警"), "Issue review needs the safe preflight codes and no raw content.");
            Require(Hint("workspace", new { projectCount = 0 }).Contains("问题反馈"),
                "General software issues must stay reportable.");
            Require(Hint("extract", new { engine = "kirikiri", reasonCode = "primary-incomplete" }).Contains("官方识别器"),
                "A matched reader failure needs the issue proposal path.");
        });

        test("TASK-078 no-project, EVB, XP3 and command errors retain bounded facts without file names", () =>
        {
            var store = new IssueProposalStore(Path.Combine(work, "projection"));
            var evidence = store.Prepare(Legacy());
            Require(evidence.AppVersion == null && evidence.Missing.Contains("appVersion") &&
                evidence.Facts.Any(f => f.Name == "registration.registered" && f.Value == "true"), "Old report enriched incorrectly.");
            string json = JsonSerializer.Serialize(evidence);
            Require(!json.Contains("hidden-warning") && !json.Contains("PrivateUser"), "Raw private fields escaped.");
            foreach (string command in new[] { "project register", "voice-align", "local-engine propose", "workspace" })
            {
                var error = store.Prepare(JsonSerializer.SerializeToElement(new { command, exitCode = 1, ok = false,
                    error = new { type = "ArgumentException", message = "secret text" } }));
                Require(error.Facts.Any(f => f.Value == "ArgumentException"), "Command failure lost its type.");
            }
            var rows = Enumerable.Range(0, 60).Select(i => new
            {
                source = "Private" + i + ".xp3", headerHex = "DEADBEEF", directoryEntries = 6, exported = i < 58 ? 6 : 0,
                diagnosticCode = i == 59 ? "zero-export" : null,
                xp3Protection = i == 58 ? new { status = "profile-unverified", protectedEntries = 21903 } : null,
                unexported = i < 58 ? 0 : 6, format = i == 59 ? "EVB" : "XP3"
            }).ToArray();
            var record = store.Prepare(JsonSerializer.SerializeToElement(new { command = "diagnose",
                data = new { packages = new { coverage = rows } } }), observed: true);
            Require(record.Origin == "observed" && record.AppVersion == AppUpdateService.CurrentVersion &&
                record.Facts.Length <= 64 && record.Missing.Contains("additionalFacts") &&
                record.Facts.Any(f => f.Value == "profile-unverified") && record.Facts.Any(f => f.Value == "zero-export") &&
                !JsonSerializer.Serialize(record).Contains("Private59"), "Missing priority facts or redaction.");
            var scan = store.Prepare(JsonSerializer.SerializeToElement(new { command = "scan", appVersion = "01.1.2",
                data = new { entrances = new[] { new { index = 1, duplicateOf = 0, canStart = true,
                    coverageSummary = new { primary = 1, unknown = 1, recognizedArchives = 1 } } },
                    candidates = new[] { new { packageCoverage = rows } } } }));
            Require(scan.AppVersion == null && scan.Facts.Any(f => f.Name == "entry1.duplicateOf" && f.Value == "0") &&
                scan.Facts.Any(f => f.Name == "entry1.coverage.recognizedArchives" && f.Value == "1") &&
                scan.Facts.Any(f => f.Value == "profile-unverified"), "Scan coverage or entrance relation lost.");
        });

        test("TASK-078 distinguish null, absent counts and zero, and retain only bounded diagnostic summaries", () =>
        {
            var store = new IssueProposalStore(Path.Combine(work, "summaries"));
            var empty = store.Prepare(JsonSerializer.SerializeToElement(new
            {
                command = "extract", ok = true, data = new { assets = (int?)null, lines = (int?)null }
            }));
            var absent = store.Prepare(JsonSerializer.SerializeToElement(new { command = "extract", ok = true, data = new { } }));
            Require(empty.Facts.Count(f => (f.Name is "assets" or "lines") && f.Value == "null") == 2 &&
                !empty.Missing.Contains("assets") &&
                absent.Facts.All(f => f.Name is not ("assets" or "lines")) && absent.Missing.Contains("assets") &&
                store.Prepare(Legacy()).Facts.Any(f => f.Name == "assets" && f.Value == "0"),
                "Explicitly null, missing and zero counts cannot share the same meaning.");
            var scan = store.Prepare(JsonSerializer.SerializeToElement(new
            {
                command = "scan", data = new { packageCoverage = Enumerable.Range(0, 40)
                    .Select(i => new { source = "p" + i + ".dat", attempted = false, directoryEntries = 80, unexported = 80,
                        directoryReadable = i != 39, sourceRole = i == 39 ? "unknown" : "primary" }).ToArray() }
            }));
            Require(scan.Facts.Any(f => f.Name == "package1.sourceRole" && f.Value == "unknown"),
                "Unattempted scan rows hid the unreadable source.");
            var categories = new Dictionary<string, int>
            {
                ["CG"] = 4, ["立绘"] = 2, ["角色语音"] = 0, ["音乐"] = 1, ["待解码资源"] = 5, ["PrivateCategory"] = 120
            };
            var summary = store.Prepare(JsonSerializer.SerializeToElement(new
            {
                command = "diagnose", data = new
                {
                    classification = new { categories, pendingAssets = 7 },
                    packages = new
                    {
                        byContainerExtension = new[]
                        {
                            new { extension = ".Private", packageCount = 9, unexportedEntries = 99, unreadablePackages = 9 },
                            new { extension = ".dat", packageCount = 3, unexportedEntries = 0, unreadablePackages = 0 },
                            new { extension = ".XP3", packageCount = 9, unexportedEntries = 21903, unreadablePackages = 0 }
                        },
                        protectedUnverifiedByExtension = new Dictionary<string, int>
                            { [".Private"] = 8000, [".png"] = 0, [".ks"] = -1, [".OGG"] = 500 },
                        coverage = new object[]
                        {
                            new { source = "PrivateName.Private", warning = "PrivateDetail", looksLikeText = true },
                            new { source = "PrivateName.exe", format = "EVB", warning = "", directoryEntries = 6,
                                diagnosticCode = "zero-export", exported = 0, unexported = 6 },
                            new { source = "PrivateName.xp3", sampled = 8, verified = 2, verifiedContent = 1 }
                        }
                    }
                }
            }));
            var facts = summary.Facts.ToDictionary(f => f.Name, f => f.Value);
            Require(facts["container1.extension"] == ".xp3" && facts["container1.unexportedEntries"] == "21903" &&
                facts["protected1.extension"] == ".ogg" && facts["protected1.unverified"] == "500" &&
                !facts.ContainsKey("container2.extension") && !facts.ContainsKey("protected2.extension"),
                "Container gaps were mixed with unverified resources or included unrelated suffixes.");
            Require(facts["resources.images"] == "6" && facts["resources.voice"] == "0" &&
                facts["resources.otherAudio"] == "1" && facts["resources.pendingDecode"] == "5" &&
                facts["resources.pendingClassification"] == "7" && !facts.ContainsKey("resources.video"),
                "Category counts were fabricated, lost or misclassified.");
            Require(facts["source1.hasWarning"] == "false" && facts["source2.hasWarning"] == "true" &&
                facts["source2.looksLikeText"] == "true" && facts["source3.sampled"] == "8" &&
                facts["source3.verified"] == "2" && facts["source3.verifiedContent"] == "1" &&
                !JsonSerializer.Serialize(summary).Contains("Private", StringComparison.OrdinalIgnoreCase),
                "Package warning state, sanity checks or privacy protection lost.");
            var extract = store.Prepare(JsonSerializer.SerializeToElement(new { command = "extract", data = new { categories } }));
            Require(extract.Facts.Any(f => f.Name == "resources.pendingDecode" && f.Value == "5") &&
                extract.Facts.All(f => f.Name != "resources.pendingClassification"), "Extract category projection failed.");
            var bounded = store.Prepare(JsonSerializer.SerializeToElement(new
            {
                command = "diagnose",
                data = new { packages = new { protectedUnverifiedByExtension =
                    new Dictionary<string, int> { [".png"] = 1, [".ks"] = 4, [".ogg"] = 3, [".psb"] = 50 } } }
            }));
            Require(bounded.Facts.Where(f => f.Name.EndsWith(".extension", StringComparison.Ordinal)).Select(f => f.Value)
                    .SequenceEqual(new[] { ".psb", ".ks", ".ogg" }) && bounded.Missing.Contains("additionalFacts"),
                "A bounded extension summary must preserve the largest counts and flag omitted facts.");
            var complete = store.Prepare(JsonSerializer.SerializeToElement(new
            {
                command = "diagnose", data = new { packages = new { protectedUnverifiedByExtension =
                    new Dictionary<string, int> { [".ks"] = 4, [".ogg"] = 3, [".psb"] = 50 } } }
            }));
            Require(complete.Facts.SequenceEqual(bounded.Facts) && complete.EvidenceId != bounded.EvidenceId &&
                !complete.Missing.Contains("additionalFacts"), "A truncated report collided with a complete projection.");
        });

        test("TASK-078 concurrent draft creation, revision conflicts, review, export and delivery survive reopen", () =>
        {
            string portable = Path.Combine(work, "state");
            var store = new IssueProposalStore(portable);
            var draft = Sample(store.Prepare(Legacy()).EvidenceId);
            var results = Enumerable.Range(0, 5).AsParallel().Select(_ => new IssueProposalStore(portable).Submit(draft)).ToList();
            string id = results[0].ProposalId;
            Require(results.All(p => p.ProposalId == id && p.Revision == 1) && store.List().Count == 1, "Concurrent submit duplicated a case.");
            string markdown = Path.Combine(work, "review.md");
            Reject(() => store.Export(id, 1, markdown));
            var second = store.Submit(draft with { Revision = 1, Expected = "只保留诊断" });
            Require(second.Revision == 2, "Draft revision lost.");
            Reject(() => store.Review(id, 1, "approved"));
            store.Review(id, 2, "deferred");
            store.Review(id, 2, "pending-review");
            store.Review(id, 2, "approved");
            var third = store.Edit(id, 2, draft);
            Require(third.Status == "pending-review" && third.Revision == 3, "Edited draft inherited approval.");
            store.Review(id, 3, "approved");
            store.Export(id, 3, markdown);
            store.Export(id, 3, Path.Combine(work, "review.json"));
            Require(File.ReadAllText(markdown).Contains(draft.Title), "Offline Markdown incomplete.");
            store.MarkQueued(id, 3);
            Reject(() => store.Edit(id, 3, draft));
            store.Unqueue(id, 3);
            store.MarkQueued(id, 3);
            store.MarkDelivered(id, 3, 37);
            var reopened = new IssueProposalStore(portable).Get(id);
            Require(reopened.IssueNumber == 37 && reopened.Status == "delivered" && reopened.ExportedUtc.HasValue, "Receipt lost.");
        });

        test("TASK-114 imported recipe diagnostics are typed and cannot be attached to an observed scan", () =>
        {
            var store = new IssueProposalStore(Path.Combine(work, "preflight-rules"));
            foreach (var (name, allowed) in IssueProposalEvidence.PreflightFacts)
            {
                var field = name.Split('.')[1];
                foreach (string value in allowed)
                {
                    var preflight = new Dictionary<string, string> { [field] = value, ["message"] = "omit" };
                    JsonElement Report(string command) => JsonSerializer.SerializeToElement(
                        new { command, exitCode = 1, data = new { submissionPreflight = preflight } });
                    var evidence = store.Prepare(Report("local-engine propose"));
                    Require(evidence.Facts.Length == 2 && evidence.Facts[1] == new IssueFact("E2", name, value),
                        "A safe preflight diagnostic was missing.");
                    Require(store.Prepare(Report("local-engine propose"), true).Facts.Length == 1 &&
                        store.Prepare(Report("scan")).Facts.Length == 1, "Diagnostic crossed origin or command.");
                    preflight[field] = new string('a', 1000);
                    Require(store.Prepare(Report("local-engine propose")).Facts.Length == 1, "Invalid preflight fact accepted.");
                }
            }
        });

        test("TASK-114 scan, project, import and edited feedback reject private shapes while preserving public digests", () =>
        {
            var store = new IssueProposalStore(Path.Combine(work, "private-identifiers"));
            string code = new string('a', 32), digest = new string('b', 64);
            var rows = new[]
            {
                new { source = "fixture.xp3", format = "fixture.xp3", readerKey = code, directoryEntries = 1 },
                new { source = "other.xp3", format = "XP3", readerKey = "kirikiri", directoryEntries = 2 }
            };
            foreach (string command in new[] { "scan", "extract" })
            foreach (bool observed in new[] { true, false })
            {
                object data = command == "scan" ? new { packageCoverage = rows } : new { packages = new { coverage = rows } };
                var evidence = store.Prepare(JsonSerializer.SerializeToElement(new { command, data }), observed);
                var values = evidence.Facts.Select(f => f.Value).ToArray();
                Require(!values.Contains(code) && !values.Contains("fixture.xp3") && values.Contains("kirikiri") &&
                    values.Contains("XP3"), "Official identifiers lost or untrusted labels leaked.");
            }
            var draft = Sample(store.Prepare(Legacy()).EvidenceId);
            var proposal = store.Submit(draft with { Actual = "0/12 · SHA-256 " + digest });
            foreach (var text in new[] { code, "相对路径 folder/fixture.dat", @"路径 folder\fixture.dat" })
            {
                Reject(() => store.Edit(proposal.ProposalId, 1, draft with { Actual = text }));
                Reject(() => store.Submit(draft with { Expected = text }));
            }
            var approved = store.Review(proposal.ProposalId, 1, "approved");
            var destination = Path.Combine(work, "public.json");
            store.Export(approved.ProposalId, 1, destination);
            Require(File.ReadAllText(destination).Contains(digest), "Public hash lost from offline export.");
            Reject(() => IssueProposalStore.Share(approved with { Draft = draft with { Actual = code } }));
        });

        test("TASK-114 private legacy draft stays removable without blocking or exposing other records", () =>
        {
            string portable = Path.Combine(work, "legacy-private");
            var store = new IssueProposalStore(portable);
            var draft = Sample(store.Prepare(Legacy()).EvidenceId);
            var old = store.Submit(draft);
            string path = Directory.GetFiles(Path.Combine(portable, "Data", "issue-proposals", "proposals")).Single();
            var record = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(path))!;
            record["proposal"]!["draft"]!["title"] = "folder/fixture.dat";
            File.WriteAllText(path, record.ToJsonString());
            string before = File.ReadAllText(path);
            store.Submit(draft with { Category = "feature" });
            var list = store.List();
            Require(list.Count == 2 && !JsonSerializer.Serialize(list).Contains("fixture.dat") &&
                File.ReadAllText(path) == before, "Legacy private entry disclosed or changed.");
            Reject(() => store.Get(old.ProposalId));
            Reject(() => store.Review(old.ProposalId, 1, "approved"));
            var deferred = store.Review(old.ProposalId, 1, "deferred");
            using var delivery = new IssueProposalDelivery(portable);
            delivery.DeleteRecord(old.ProposalId, 1, deferred.Status, deferred.UpdatedUtc);
            Require(store.List().Single().Draft.Category == "feature", "Legacy entry not removable.");
        });

        test("TASK-078 reject forged approvals, bad citations, private data, duplicate keys and oversized imports", () =>
        {
            string portable = Path.Combine(work, "bad");
            var store = new IssueProposalStore(portable);
            var draft = Sample(store.Prepare(Legacy()).EvidenceId);
            Reject(() => store.Submit(draft with { EvidenceRefs = ["E404"] }));
            Reject(() => store.Submit(draft with { Actual = "" }));
            Reject(() => store.Submit(draft with { Title = @"C:\Users\someone\private" }));
            Reject(() => store.Submit(draft with { Inference = "[link](https://example.invalid)" }));
            Reject(() => store.Submit(draft with { Impact = "Bearer hidden" }));
            Reject(() => store.Submit(draft with { Impact = "copy ..\\private\\logs.txt" }));
            Reject(() => store.Submit(draft with { Impact = "ftp://example.invalid" }));
            Reject(() => store.Submit(draft with { EvidenceId = "../bad" }));
            string path = Path.Combine(work, "invalid.json");
            File.WriteAllText(path, JsonSerializer.Serialize(draft, DataJson.LineOptions).TrimEnd('}') + ",\"status\":\"approved\"}");
            Reject(() => store.SubmitFile(path));
            File.WriteAllText(path, "{\"command\":\"extract\",\"command\":\"scan\",\"data\":{\"assets\":0}}");
            Reject(() => store.PrepareFile(path));
            File.WriteAllText(path, new string('x', 65537));
            Reject(() => store.SubmitFile(path));
            Reject(() => store.Prepare(JsonSerializer.SerializeToElement(new { command = "scan", schemaVersion = 9, data = new { assets = 0 } })));
            Require(store.List().Count == 0, "Bad drafts were persisted.");
            var proposal = store.Submit(draft);
            var another = store.Submit(draft with { EvidenceRefs = ["E2"] });
            Require(another.ProposalId != proposal.ProposalId, "Distinct issues in one report were merged.");
            store.Review(proposal.ProposalId, 1, "approved");
            string file = Path.Combine(portable, "Data", "issue-proposals", "proposals", proposal.ProposalId + ".json");
            string before = File.ReadAllText(file);
            File.WriteAllText(file, before.Replace(draft.Title, "forged-title", StringComparison.Ordinal));
            Reject(() => store.Export(proposal.ProposalId, 1, Path.Combine(work, "forged.md")));
            Require(!File.Exists(Path.Combine(work, "forged.md")), "Modified approved draft was exported.");
        });
    }
}
