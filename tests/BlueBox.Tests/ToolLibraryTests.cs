using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json;
using BlueBox.Core;

namespace BlueBox.Tests;

internal static class ToolLibraryTests
{
    internal static readonly LibraryTool Example = new("layer-merge", "差分立绘拼合", "image",
        "根据坐标合成差分图层，输出一张完整图像。", "python3", "python merge.py --help",
        ["layered image composition", "立ち絵差分合成", "sprite merge"], [".pimg"], ["50534200"], ["kirikiri"], [], "本地示例");
    private static void Require(bool ok, string what)
    {
        if (!ok) throw new InvalidDataException(what);
    }

    private static void Reject(Action action)
    {
        try { action(); }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException or IOException or InvalidDataException) { return; }
        throw new Exception("预期拒绝，但操作成功。");
    }

    private static string Prepare(string root, string name)
    {
        var dir = Directory.CreateDirectory(Path.Combine(root, name, Guid.NewGuid().ToString("N"))).FullName;
        var folder = Directory.CreateDirectory(Path.Combine(dir, "工具库")).FullName;
        File.Copy(Path.Combine(AppContext.BaseDirectory, "工具库", OfficialTools.FileName), Path.Combine(folder, OfficialTools.FileName));
        return dir;
    }

    internal static void RunStore(string root, Action<string, Action> test)
    {
        test("A1 官方 SQLite、预计算向量、独立索引、禁止同名覆盖", () =>
        {
            string dir = Prepare(root, "a1-protect");
            var lib = new ToolLibrary(dir);
            var official = Path.Combine(dir, "工具库", OfficialTools.FileName);
            var hash = SafeFiles.HashFile(official);
            using (var db = new ToolDatabase(official, true))
            {
                Require(db.Query("SELECT COUNT(*) FROM tools WHERE length(vector)=1536 AND model=?", s => s.Number(0), ToolSearch.Model)
                    .Single() == OfficialTools.Cards.Length, "官方索引向量缺失");
                Reject(() => db.Execute("DELETE FROM tools"));
            }
            Require(lib.Get("inspect") is { Source:"official", Script:null }, "官方详情");
            Reject(() => lib.Save(Example with { Id = "inspect" }, "fail", 0));
            Reject(() => lib.Save(Example with { Name = lib.Get("inspect").Tool.Name }, "fail", 0));
            Reject(() => lib.Delete("inspect", 1));
            Reject(() => lib.RestoreBackup("inspect", 1));
            Require(!Directory.Exists(Path.Combine(dir, "Data")) && hash == SafeFiles.HashFile(official), "官方操作越界");
        });
        test("A1 跨项目修改、重启、一次备份、恢复、删除和过期写入", () =>
        {
            string dir = Prepare(root, "a1-reopen");
            var lib = new ToolLibrary(dir);
            var first = lib.Save(Example, "print('甲')", 0);
            var next = new ToolLibrary(dir).Save(Example with { Summary = "乙" }, "print('乙')", first.Revision);
            string local = Path.Combine(dir, "Data", "tool-library");
            Require(File.ReadAllText(Path.Combine(local,"backups","layer-merge.txt")) == first.Script && next.HasBackup, "上一版丢失");
            Reject(() => lib.Delete(Example.Id, 1));
            Reject(() => lib.Save(Example, "old", 1));
            var restored = lib.RestoreBackup(Example.Id, 2);
            Require(restored.Revision == 3 && restored.Script == first.Script && restored.Tool.Summary == Example.Summary, "未完整恢复");
            Require(File.ReadAllText(Path.Combine(local,"scripts","layer-merge.txt")) == first.Script &&
                File.ReadAllText(Path.Combine(local,"backups","layer-merge.txt")) == next.Script, "镜像不同步");
            lib.Delete(Example.Id, 3);
            Reject(() => lib.Get(Example.Id));
            Require(Directory.GetFiles(Path.Combine(local,"scripts")).Length == 0 && Directory.GetFiles(Path.Combine(local,"backups")).Length == 0, "删除残留");
            Require(lib.Save(Example, "new", 0).Revision > 3, "复用 ID 后旧修订号重新生效");
            Reject(() => lib.Save(Example, "stale", 1));
        });
        test("A1 模拟提交后中断，恢复脚本和备份，保护库外编辑", () =>
        {
            string dir = Prepare(root, "a1-recovery");
            var lib = new ToolLibrary(dir);
            lib.Save(Example, "old", 0);
            string local = Path.Combine(dir, "Data", "tool-library");
            using (var db = new ToolDatabase(Path.Combine(local, "local-tools.sqlite3"), false))
                db.Execute("UPDATE tools SET revision=2, previousMetadata=metadata, previousScript=script, script=?, pending=1", "recovered");
            Require(new ToolLibrary(dir).Get(Example.Id) is { Revision:2, Script:"recovered", HasBackup:true }, "中断恢复失败");
            string target = Path.Combine(local, "scripts", "layer-merge.txt");
            Require(File.ReadAllText(target) == "recovered" &&
                File.ReadAllText(Path.Combine(local,"backups","layer-merge.txt")) == "old", "恢复后脚本不一致");
            File.WriteAllText(target, "manual");
            Reject(() => lib.Delete(Example.Id, 2));
            Require(File.ReadAllText(target) == "manual", "覆盖了库外变更");
        });
        test("TASK-112 本机工具提交后脚本与备份外改，搜索、重开均保留原件和可校核副本", () =>
        {
            string dir = Prepare(root, "a1-conflict");
            var lib = new ToolLibrary(dir);
            lib.Save(Example, "first", 0);
            lib.Save(Example, "second", 1);
            string local = Path.Combine(dir, "Data", "tool-library");
            string script = Path.Combine(local, "scripts", "layer-merge.txt");
            string backup = Path.Combine(local, "backups", "layer-merge.txt");
            using (File.OpenRead(backup)) Reject(() => lib.Save(Example, "third", 2));
            File.WriteAllText(script, "edited-script");
            File.WriteAllBytes(backup, [0xef, 0xbb, 0xbf, 0x61, 0x0d, 0x0a]);
            string edited = SafeFiles.HashFile(script), saved = SafeFiles.HashFile(backup);
            var result = new ToolLibrary(dir).Search(new(Source:"local", Semantic:false));
            Require(result.Total == 0 && result.Guidance?.Contains("同步冲突") == true, "搜索未揭示冲突");
            Reject(() => new ToolLibrary(dir).Get(Example.Id));
            Reject(() => lib.Delete(Example.Id, 3));
            Require(SafeFiles.HashFile(script) == edited && SafeFiles.HashFile(backup) == saved, "外部修改被覆写");
            var copies = Directory.GetFiles(Path.Combine(local, "conflicts"), "*.external.*").Select(SafeFiles.HashFile).ToArray();
            Require(copies.Length == 2 && copies.Contains(edited) && copies.Contains(saved), "冲突副本丢失或重复");
            lib.Save(Example with { Id = "unrelated" }, "unrelated", 0);
            Require(lib.Get("unrelated").Script == "unrelated", "冲突阻断无关工具");
            File.WriteAllText(script, "third");
            File.WriteAllText(backup, "first");
            Require(lib.Get(Example.Id).Revision == 3 && File.ReadAllText(backup) == "second", "确认后未继续同步");
        });
        test("TASK-112 恢复上一版时两次中断，删除时保留外改，已写目标不重复替换", () =>
        {
            string dir = Prepare(root, "a1-mirror-restart");
            var lib = new ToolLibrary(dir);
            lib.Save(Example, "first", 0);
            lib.Save(Example, "second", 1);
            string local = Path.Combine(dir, "Data", "tool-library");
            string script = Path.Combine(local, "scripts", "layer-merge.txt");
            string backup = Path.Combine(local, "backups", "layer-merge.txt");
            string database = Path.Combine(local, "local-tools.sqlite3");
            using (File.OpenRead(script)) Reject(() => lib.RestoreBackup(Example.Id, 2));
            Require(File.ReadAllText(backup) == "second", "第一步未成功");
            string held;
            using (var db = new ToolDatabase(database, true))
            {
                string json = db.Query("SELECT mirrorPlan FROM tools WHERE pending=1", r => r.Text(0)!).Single();
                using var plan = JsonDocument.Parse(json);
                held = script + "." + plan.RootElement.GetProperty("operation").GetGuid().ToString("N") + ".pending";
            }
            // Simulate a second stop after claiming the old file, before publishing the replacement.
            File.Move(script, held);
            using (File.OpenRead(backup))
                Require(new ToolLibrary(dir).Get(Example.Id) is { Revision:3, Script:"first" }, "已写备份被重写");
            Require(!File.Exists(held) && File.ReadAllText(script) == "first", "二次恢复未收尾");
            using (File.OpenRead(backup)) Reject(() => lib.Delete(Example.Id, 3));
            File.WriteAllText(backup, "user-backup");
            var result = lib.Search(new(Source:"local", Semantic:false));
            Require(result.Guidance?.Contains("同步冲突") == true && File.ReadAllText(backup) == "user-backup" &&
                File.ReadAllText(script) == "first", "删除遇到备份外改仍推进了其他副本");
            File.Delete(backup);
            Require(lib.Search(new(Source:"local")).Guidance == null && !File.Exists(script), "删除未正确续办");
            Require(lib.Save(Example, "again", 0).Revision == 5, "重建工具修订号倒退");
        });
        test("TASK-112 升级 v1/v2 待恢复工具，不覆盖新建冲突或旧版删除残留", () =>
        {
            foreach (int version in new[] { 1, 2 })
            {
                string dir = Prepare(root, "a1-legacy");
                string local = Directory.CreateDirectory(Path.Combine(dir, "Data", "tool-library")).FullName;
                string database = Path.Combine(local, "local-tools.sqlite3");
                string script = Path.Combine(Directory.CreateDirectory(Path.Combine(local, "scripts")).FullName, "layer-merge.txt");
                using (var db = new ToolDatabase(database, false))
                {
                    db.Initialize(local:false);
                    if (version == 2)
                    {
                        db.Execute("ALTER TABLE tools ADD COLUMN category TEXT");
                        db.Execute("ALTER TABLE tools ADD COLUMN runtime TEXT");
                        db.Execute("PRAGMA user_version=2");
                    }
                    string? json = version == 1 ? JsonSerializer.Serialize(Example, DataJson.LineOptions) : null;
                    db.Execute("INSERT INTO tools(id, revision, metadata, script, pending) VALUES (?,1,?,?,1)",
                        Example.Id, json, version == 1 ? "committed" : null);
                }
                File.WriteAllText(script, "kept");
                var lib = new ToolLibrary(dir);
                Require(lib.Search(new(Source:"local")).Guidance?.Contains("同步冲突") == true &&
                    File.ReadAllText(script) == "kept", "旧版无所有权证据仍覆盖了人工内容");
                File.Delete(script);
                if (version == 1)
                    Require(lib.Get(Example.Id).Revision == 1 && File.ReadAllText(script) == "committed", "旧版新建恢复失败");
                else
                    Require(lib.Save(Example, "again", 0).Revision == 2, "旧版删除恢复失败");
                using var migrated = new ToolDatabase(database, true);
                Require(migrated.Query("PRAGMA user_version", s => s.Number(0)).Single() == 3 &&
                    migrated.Query("SELECT COUNT(*) FROM tools WHERE pending!=0 OR mirrorPlan IS NOT NULL", s => s.Number(0)).Single() == 0,
                    "迁移或清理未完成");
            }
        });
        test("A1 并发写冲突、路径越界、过长和二进制负测", () =>
        {
            var lib = new ToolLibrary(Prepare(root, "a1-concurrent"));
            foreach (var id in new[] {"../other", "COM1", "aux", "demo.ps1", "a/b", "id\n", "-bad"})
                Reject(() => lib.Save(Example with { Id = id }, "bad", 0));
            Reject(() => lib.Save(Example, new string('x', 262145), 0));
            Reject(() => lib.Save(Example, "bad\0tail", 0));
            lib.Save(Example, "first", 0);
            int success = 0;
            Parallel.For(0, 4, i =>
            {
                try { lib.Save(Example, "write-" + i, 1); Interlocked.Increment(ref success); }
                catch (InvalidOperationException) { }
            });
            Require(success == 1 && lib.Get(Example.Id).Revision == 2, "并发修订冲突");
        });
        test("A1 更新路径管官方库，禁止更新、删除本机库", () =>
        {
            Require(UpdateInstallPathPolicy.IsKnownRoot("工具库"), "官方库不在更新范围");
            foreach (var name in new[] { "local-tools.sqlite3", "scripts/demo.txt", "backups/demo.txt" })
                Reject(() => UpdateInstallPathPolicy.ValidateDeletion("Data/tool-library/" + name, []));
        });
    }

    internal static void RunSearch(string root, Action<string, Action> test)
    {
        test("A2 现场意图优先推荐可用步骤并允许无答案", () =>
        {
            var lib = new ToolLibrary(Prepare(root, "a2-replay"));
            (ToolQuery query, string? expected)[] cases = [
                (new(Engine:"livemaker",Magic:"76666600"),null),
                (new(Engine:"livemaker",Magic:"76666600",Extension:".exe"),"inspect"),
                (new("LiveMaker VFF"),null),
                (new("EXE 叠加层 未知封包"),"probe"),
                (new("查找文件签名"),"probe"),
                (new("Gale106 图像解码"),null),
                (new(Extension:".gal", Magic:"47616C65313036"),null),
                (new(Extension:".lsb"),null),
                (new("Ogg EOS 结束页之后仍有数据", Extension:".ogg",Magic:"4F676753"),"verify-audio"),
                (new("检查图像红蓝通道和透明度"),"verify-pixels"),
                (new("外部素材入库 逐包来源"),"ingest"),
                (new("补全已有项目"),"patch"),
                (new("ai-recipe 试跑"),null),
                (new("语音与台词对齐"),"voice-align"),
                (new("未知文件签名",Extension:".exe",Magic:"76666600"),"probe"),
                (new("找出嵌套媒体并确认原始区段"),"probe")
            ];
            var metrics=new List<object>();
            var errors=new List<string>();
            foreach (bool semantic in new[]{false,true})
            {
                int first=0, top3=0, strongErrors=0, correctEmpty=0, totalBytes=0;
                foreach (var (q,expected) in cases)
                {
                    var result=lib.Search(q with { Source="official", Semantic=semantic });
                    var ids=result.Items.Select(t=>t.Id).ToArray();
                    if (expected!=null && ids.FirstOrDefault()==expected) first++;
                    if (expected!=null && ids.Take(3).Contains(expected)) top3++;
                    if (expected==null && ids.Length==0) correctEmpty++;
                    strongErrors += result.Items.Count(t => t.Applicability == "direct" && t.Id != expected);
                    if (expected!=null && ids.FirstOrDefault()!=expected || expected==null && ids.Length!=0)
                        errors.Add($"{q.Query ?? q.Extension ?? q.Magic}: {string.Join(",",ids)}");
                    totalBytes+=JsonSerializer.SerializeToUtf8Bytes(result,DataJson.LineOptions).Length;
                }
                if (strongErrors != 0) errors.Add($"错误强推荐 {strongErrors} 次");
                metrics.Add(new{semantic, first,top3, positives=cases.Count(c=>c.expected!=null),strongErrors,correctEmpty,negatives=cases.Count(c=>c.expected==null), totalBytes});
            }
            DataJson.Save(Path.Combine(root,"tool-replay-metrics.json"),metrics);
            Require(errors.Count==0, string.Join("; ",errors));
        });
        test("A2 强前提和未知格式隔离，不把格式线索当解码承诺", () =>
        {
            var lib=new ToolLibrary(Prepare(root,"a2-preconditions"));
            foreach (bool semantic in new[] {true,false})
            {
                ToolCandidate[] Find(ToolQuery q)=>lib.Search(q with {Semantic=semantic,Source="official"}).Items.ToArray();
                Require(Find(new("查找文件签名",Extension:".exe"))[0] is {Id:"probe", Mismatches.Length:0, Applicability:"direct"},"通用探测器错误拒绝 EXE");
                Require(Find(new("核对源区段",Extension:".ogg",HasReference:true))[0] is {Id:"verify-range",Mismatches.Length:0},"通用核对器错误拒绝 OGG");
                Require(!Find(new("Ogg EOS",Extension:".ogg")).Any(t=>t.Id=="decode" && t.Applicability=="direct"),"独立 decode 不支持 OGG");
                Require(!Find(new("试跑",RecipeKind:"ai-recipe")).Any(t=>t.Id=="local-engine-dry-run"),"AI 配方错误推荐");
                Require(lib.Search(new("AI_recipe 试跑",Semantic:semantic)).Guidance?.Contains("人工复现")==true,"缺 AI 配方复现提示");
                Require(Find(new("试跑"))[0] is { Applicability:"auxiliary", MissingConditions.Length:>0 }, "未声明规则类型");
                Require(Find(new("补全已有项目",HasProject:true))[0] is { Id:"patch", Applicability:"auxiliary", MissingConditions.Length:>0 },"未见增量清单不能直接补丁");
                Require(Find(new("补全已有项目", HasProject:true, HasPatch:true))[0] is { Id:"patch", Applicability:"direct" },"有项目及补丁清单的操作应可执行");
                Require(Find(new(Extension:".exe",Magic:"0102"))[0] is { Applicability:"auxiliary", Mismatches.Length:>0 },"仅扩展名不代表格式支持");
                Require(Find(new("试跑",RecipeKind:"reader-route"))[0].Id=="local-engine-dry-run","机械试跑");
                Require(!Find(new("补全已有项目",HasProject:false)).Any(t=>t.Id=="patch"),"无项目");
                Require(!Find(new("语音对齐",HasDialogue:false)).Any(t=>t.Id=="voice-align"),"无台词");
                Require(!Find(new("图像透明度",HasReference:false)).Any(t=>t.Id=="verify-pixels"),"无参照");
                Require(!Find(new("解码",Extension:".abcxyz")).Any(t=>t.Applicability=="direct"),"未知格式误报");
                Require(Find(new("未知封包",Stage:"inspect",InputKind:"file")).Take(3).Any(t=>t.Id=="probe"),"探测");
                Require(Find(new("外部入库",Stage:"ingest",InputKind:"staging"))[0].Id=="ingest","暂存区");
                Require(Find(new("文件签名",Stage:"inspect",InputKind:"directory")).All(t=>t.Id!="probe"),"目录误判");
                Require(Find(new("核对源区段",Stage:"verify",HasReference:true))[0].Id=="verify-range","源区段");
                Require(Find(new("入库预检",Stage:"ingest"))[0].Id=="verify-manifest","入库预检");
                Require(Find(new("ファイル署名"))[0].Id=="probe" && Find(new("singature scan"))[0].Id=="probe","多语言或拼写");
            }
            Require(lib.Get("probe").Tool.Conditions is { WritesFiles:false },"官方卡片缺前提");
            Reject(()=>lib.Search(new(Stage:"typo")));
            Reject(()=>lib.Search(new(RecipeKind:"manual")));
        });
        test("A2 CLI 与 MCP 同一查询的阶段、布尔条件、无模型降级和空结果一致", () =>
        {
            string dir = Prepare(root, "a2-transport");
            string exe = Task032WorkspaceTests.CopyCli(dir);
            using var session = new Task031McpClient(dir, executable: exe);
            session.Initialize();
            foreach (bool hasProject in new[] { true, false })
            {
                var mcp = session.Call("bluebox_tool_search", new { query="补全已有项目", stage="project",
                    inputKind="project", source="official", hasProject }).GetProperty("data");
                var cli = Task029CliTests.InvokeFrom(exe, "tool-library", "search", "--query", "补全已有项目",
                    "--stage", "project", "--input-kind", "project", "--source", "official",
                    "--has-project", hasProject ? "true" : "false", "--quiet").Data;
                Require(JsonElement.DeepEquals(mcp,cli) && cli.GetProperty("semanticStatus").GetString()=="unavailable",
                    "客户端和命令行结果不一致，或无模型降级未生效");
                Require(cli.GetProperty("items").GetArrayLength() == (hasProject ? 1 : 0), "项目条件未正确传递");
            }
        });
        test("A2 按文件特征、关键词和运行环境过滤，结果只含摘要", () =>
        {
            var lib = new ToolLibrary(Prepare(root, "a2-filter"));
            const string marker = "not-in-results-xyz";
            lib.Save(Example, marker, 0);
            var selected = lib.Search(new(Extension:"PIMG", Magic:"50 53 42 00 03", Engine:"KiriKiri", Runtime:"python3", Semantic:false));
            Require(selected.Items is [{ Id: "layer-merge" }] && selected.Items[0].Reasons.Length >= 3, "特征排序");
            Require(selected.Items[0].Applicability == "unknown", "旧本机卡片不能推断前提");
            Require(!JsonSerializer.Serialize(selected).Contains(marker) && lib.Get(Example.Id).Script == marker, "脚本泄漏或无详情");
            Require(lib.Search(new("立ち絵差分合成", Semantic:false)).Items[0].Id == Example.Id, "关键词检索");
            Require(lib.Search(new("xx-absent-0000",Semantic:false)).Total == 0, "无关搜索应为空");
            Require(lib.Search(new(Source:"official", Limit:100)).Total == OfficialTools.Cards.Length, "来源过滤");
            Reject(() => lib.Search(new(Magic:"fff")));
            Reject(() => lib.Search(new(Limit:101)));
        });
        test("A2 修改、回退、删除后索引与向量一致", () =>
        {
            string dir = Prepare(root, "a2-update");
            var lib = new ToolLibrary(dir);
            lib.Save(Example, "v1", 0);
            using var db = new ToolDatabase(Path.Combine(dir,"Data","tool-library","local-tools.sqlite3"), true);
            float[]? Read() => db.Query("SELECT vector FROM tools WHERE metadata IS NOT NULL", r => r.Vector(0)).SingleOrDefault();
            var vector = Read();
            lib.Save(Example with { Name="音量统计", Tags=["volume-normalization"], Summary="audio loudness histogram" }, "v2", 1);
            Require(lib.Search(new("volume-normalization", Semantic:false)).Items[0].Revision == 2, "新标签未更新");
            if (vector != null) Require(!vector.SequenceEqual(Read()!), "向量未更新");
            lib.RestoreBackup(Example.Id, 2);
            Require(lib.Search(new("volume-normalization", Semantic:false)).Total == 0, "回退后旧标签残留");
            if (vector != null) Require(vector.SequenceEqual(Read()!), "回退语义索引不同");
            lib.Delete(Example.Id, 3);
            Require(Read() == null && lib.Search(new(Source:"local")).Total == 0, "删除后记录残留");
        });
        test("A2 中日英候选命中率、摘要开销及降级", () =>
        {
            var lib = new ToolLibrary(Prepare(root, "a2-profile"));
            lib.Save(Example, new string('x', 8192), 0);
            var cases = new[] { ("把差分立绘按坐标拼成完整图片","layer-merge"), ("立ち絵差分合成","layer-merge"),
                ("align the voice clips with dialogue lines","voice-align"), ("语音对齐","voice-align"),
                ("画像変換","decode"), ("scan file signatures","probe") };
            var rows = new List<object>();
            int hits = 0;
            foreach (var (query,id) in cases)
            {
                var direct = lib.Search(new(query,Semantic:false));
                var clock = Stopwatch.StartNew();
                var results = lib.Search(new(query));
                clock.Stop();
                if (results.Items.FirstOrDefault()?.Id == id && direct.Items.FirstOrDefault()?.Id == id) hits++;
                Require(results.Items.Count <= 5 && direct.SemanticStatus == "disabled", "候选或禁用模式");
                rows.Add(new { query, id, results.SemanticStatus, keyword = direct.Items.Select(x=>x.Id),
                    hybrid = results.Items.Select(x=>x.Id), milliseconds = clock.Elapsed.TotalMilliseconds,
                    bytes = JsonSerializer.SerializeToUtf8Bytes(results, DataJson.LineOptions).Length });
            }
            var all = lib.Search(new(Limit:100)).Items.Select(x => lib.Get(x.Id)).ToArray();
            var bytes = JsonSerializer.SerializeToUtf8Bytes(all, DataJson.LineOptions).Length;
            DataJson.Save(Path.Combine(root,"tool-search-metrics.json"), new { hits, count=cases.Length, fullBytes=bytes, rows });
            Require(hits == cases.Length, "中日英检索未命中");
        });
    }
}
