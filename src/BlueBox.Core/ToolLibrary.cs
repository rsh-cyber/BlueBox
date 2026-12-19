using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace BlueBox.Core;

/// <summary>Local scripts are inert content. SQLite commits metadata and text together.
/// scripts/ and backups/ are recoverable, plain UTF-8 mirrors of the committed revisions.</summary>
public sealed partial class ToolLibrary
{
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private readonly string directory;
    private readonly string official;
    private string Local => Path.Combine(directory, "local-tools.sqlite3");
    private sealed record State(int Revision, string? Metadata, string? Script, string? Previous, string? Backup);
    internal sealed record Entry(LibraryTool Card, string Source, int Revision, bool HasBackup, float[]? Vector);

    public ToolLibrary(string portableRoot)
    {
        var root = AgentPaths.Output(portableRoot, true);
        directory = Path.Combine(root, "Data", "tool-library");
        // Blind rounds keep mutable state outside the application. The shipped catalog stays with the binaries.
        official = Path.Combine(BlindRoundPaths.Current?.Package ?? root, "工具库", OfficialTools.FileName);
    }

    // Shared with the JSON schema. Reject Windows device stems before constructing any paths.
    public const string IdPattern = @"^(?!(?:con|prn|aux|nul|com[0-9]|lpt[0-9])$)[a-z0-9][a-z0-9-]{0,63}(?![\s\S])";
    public static bool ValidId(string? id) => id is { Length: > 0 and <= 64 } &&
        Regex.IsMatch(id, IdPattern, RegexOptions.CultureInvariant);

    private static void CheckId(string id, bool writing)
    {
        if (!ValidId(id))
            throw new ArgumentException("工具 ID 需为 1 至 64 位小写字母、数字或短横线，不能以短横线开头或使用设备名。");
        UpdateInstallPathPolicy.ValidateRelative(id);
        if (writing && OfficialTools.Reserved(id)) throw new InvalidOperationException("官方工具只读。");
    }

    private const string LegacyPrefix = "local~";
    private static void Validate(LibraryTool card, bool writing = true)
    {
        CheckId(card.Id, writing);
        static void Field(string value, int limit, bool optional = false)
        {
            if (value is null || !optional && string.IsNullOrWhiteSpace(value) || value.Length > limit ||
                value.Any(c => char.IsControl(c) && c is not ('\n' or '\r' or '\t')))
                throw new ArgumentException("工具信息为空、过长或含无效字符。");
        }
        Field(card.Name, 128); Field(card.Category, 64); Field(card.Summary, 512); Field(card.Runtime, 64);
        Field(card.Usage, 4096); Field(card.LastVerifiedNote, 1024, true);
        foreach (var fields in new[] {card.Tags, card.Extensions, card.MagicHints, card.EngineHints, card.Dependencies})
        {
            if (fields is null || fields.Length > 64) throw new ArgumentException("工具提示字段需为最多 64 项的数组。");
            foreach (string text in fields) Field(text, 128);
        }
        if (writing && OfficialTools.ReservedName(card.Name)) throw new InvalidOperationException("工具名称与官方工具冲突。");
    }

    private static LibraryTool Parse(string metadata, string id)
    {
        var tool = JsonSerializer.Deserialize<LibraryTool>(metadata, DataJson.LineOptions);
        if (tool == null || tool.Id != id) throw new InvalidDataException("工具 ID 与索引不一致。");
        Validate(tool, writing: false);
        // A future package may reserve a previously valid local ID. Never rename the user's database or mirrors.
        return tool with { Id = OfficialTools.Reserved(id) ? LegacyPrefix + id : id, Conditions = null };
    }

    private static void CheckScript(string? script)
    {
        if (string.IsNullOrWhiteSpace(script) || script.Contains('\0') || Utf8.GetByteCount(script) > 256 * 1024)
            throw new ArgumentException("脚本需要非空 UTF-8 文本，最大 256 KiB。");
    }

    private string Mirror(string id, bool previous) => AgentPaths.Output(
        Path.Combine(directory, previous ? "backups" : "scripts", id + ".txt"), false);

    private static State? Read(ToolDatabase db, string id) => db.Query(
        "SELECT revision, metadata, script, previousMetadata, previousScript FROM tools WHERE id=?",
        r => new State(r.Number(0), r.Text(1), r.Text(2), r.Text(3), r.Text(4)), id).SingleOrDefault();

    private ToolDatabase OpenLocal(string? id, List<string>? conflicts = null)
    {
        Directory.CreateDirectory(AgentPaths.Output(directory, true));
        var db = new ToolDatabase(Local, false);
        try
        {
            db.Initialize();
            var pending = id == null
                ? db.Query("SELECT id FROM tools WHERE pending=1", r => r.Text(0)!)
                : db.Query("SELECT id FROM tools WHERE id=? AND pending=1", r => r.Text(0)!, id);
            foreach (string key in pending)
            {
                try { Sync(db, key); }
                catch (MirrorConflictException e) when (conflicts != null) { conflicts.Add(e.Message); }
            }
            return db;
        }
        catch { db.Dispose(); throw; }
    }

    private static IEnumerable<Entry> ReadCards(ToolDatabase db, bool builtin, ToolQuery? query)
    {
        // Filter large local catalogues in SQLite. Never load stored scripts on the summary path.
        bool semantic = query is {Semantic:true} && !string.IsNullOrWhiteSpace(query.Query);
        string sql = "SELECT id,metadata,revision,previousMetadata IS NOT NULL," +
            (semantic ? "vector,model " : "NULL,NULL ") + "FROM tools WHERE metadata IS NOT NULL AND pending=0";
        var parameters = new List<object?>();
        if (!builtin && query?.Category != null)
        {
            sql += " AND category=?";
            parameters.Add(ToolSearch.Normalize(query.Category));
        }
        if (!builtin && query?.Runtime != null)
        {
            sql += " AND runtime=?";
            parameters.Add(ToolSearch.Normalize(query.Runtime));
        }
        var cards = db.Query(sql + " ORDER BY id", r =>
        {
            string id = r.Text(0)!, json = r.Text(1)!;
            var card = builtin ? OfficialTools.Cards.SingleOrDefault(c => c.Id == id) : Parse(json, id);
            if (card == null || builtin && (json != JsonSerializer.Serialize(card, DataJson.LineOptions) || r.Number(2) != 1))
                throw new InvalidDataException("官方工具库内容与当前程序版本不一致。");
            return new Entry(card, builtin ? "official" : "local", r.Number(2), !builtin && r.Number(3) != 0,
                r.Text(5) == ToolSearch.Model ? r.Vector(4) : null);
        }, parameters.ToArray());
        if (builtin && (cards.Count != OfficialTools.Cards.Length || cards.Select(x => x.Card.Id).Distinct().Count() != cards.Count))
            throw new InvalidDataException("官方工具库条目缺失或重复。");
        return cards;
    }

    private IEnumerable<Entry> Official(ToolQuery? query = null)
    {
        if (!File.Exists(official))
            return OfficialTools.Cards.Select(c => new Entry(c, "official", 1, false, null));
        using var db = new ToolDatabase(official, true);
        return ReadCards(db, true, query);
    }

    public ToolResults Search(ToolQuery query, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        token.ThrowIfCancellationRequested();
        if (BlindTestMode.IsActive)
        {
            if (query.Source is not (null or "official")) throw new ArgumentException("盲测仅检索随包官方工具。");
            query = query with { Source = "official" };
        }
        var all = new List<Entry>();
        var conflicts = new List<string>();
        if (query.Source != "local") all.AddRange(Official(query));
        if (query.Source != "official")
        {
            using var gate = ProjectMutationGate.Enter(directory, token);
            if (File.Exists(Local))
            {
                using var db = OpenLocal(null, conflicts);
                all.AddRange(ReadCards(db, false, query));
            }
        }
        var result = ToolSearch.Rank(query, all, token);
        if (conflicts.Count == 0) return result;
        var notice = $"{conflicts.Count} 项本机工具同步冲突，暂未列出。{conflicts[0]}";
        return result with { Guidance = notice + result.Guidance };
    }

    public ToolDetails Get(string id, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(id);
        bool legacy = id.StartsWith(LegacyPrefix, StringComparison.Ordinal);
        if (legacy) id = id[LegacyPrefix.Length..];
        CheckId(id, false);
        token.ThrowIfCancellationRequested();
        if (legacy && !OfficialTools.Reserved(id)) throw new ArgumentException("本机兼容 ID 无效。");
        if (BlindTestMode.IsActive && (legacy || !OfficialTools.Reserved(id))) throw new ArgumentException("盲测仅能读取随包官方工具。");
        if (!legacy && OfficialTools.Reserved(id)) return new(Official().Single(e => e.Card.Id == id).Card, "official", 1, false, null);
        using var gate = ProjectMutationGate.Enter(directory, token);
        if (File.Exists(Local))
        {
            using var db = OpenLocal(id);
            if (Read(db, id) is { Metadata: not null } state)
            {
                CheckScript(state.Script);
                return new(Parse(state.Metadata, id), "local", state.Revision, state.Backup != null, state.Script);
            }
        }
        throw new ArgumentException("未找到对应工具。");
    }

    public ToolDetails Save(LibraryTool tool, string script, int expectedRevision, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(tool);
        Validate(tool);
        CheckScript(script);
        return Change(tool.Id, expectedRevision, tool, script, false, token)!;
    }

    public ToolDetails RestoreBackup(string id, int expectedRevision, CancellationToken token = default) =>
        Change(id, expectedRevision, null, null, true, token)!;

    public void Delete(string id, int expectedRevision, CancellationToken token = default) =>
        Change(id, expectedRevision, null, null, false, token);

    private ToolDetails? Change(string id, int expected, LibraryTool? card, string? script, bool restore, CancellationToken token)
    {
        if (BlindTestMode.IsActive) throw new InvalidOperationException("盲测工具库只读，请将本轮自写脚本保存在工作目录。");
        CheckId(id, true);
        if (expected < 0 || card == null && expected == 0) throw new ArgumentException("请提供当前工具修订号。");
        using var gate = ProjectMutationGate.Enter(directory, token);
        using var db = OpenLocal(id);
        var before = Read(db, id);
        if (expected != (before?.Metadata == null ? 0 : before.Revision))
            throw new InvalidOperationException("工具已被修改或删除，请重新读取修订号。");
        if (restore)
        {
            if (before?.Previous == null || before.Backup == null) throw new InvalidOperationException("没有可以恢复的备份。");
            card = Parse(before.Previous, id);
            script = before.Backup;
            CheckScript(script);
        }
        int next = checked((before?.Revision ?? 0) + 1);
        string? json = card == null ? null : JsonSerializer.Serialize(card, DataJson.LineOptions);
        float[]? vector = card == null ? null : ToolSearch.EncodeCards([card], token)?[id];
        token.ThrowIfCancellationRequested();
        string? backup = card == null ? null : before?.Script;
        var plan = new MirrorPlan(
            PlanMirror(id, false, before?.Script, script),
            PlanMirror(id, true, before?.Backup, backup));
        // The tombstone keeps revisions monotonic after delete + recreate. Journal only hashes,
        // not another copy of the scripts. The journal and new revision commit in one statement.
        db.Execute("""
            INSERT OR REPLACE INTO tools(id,revision,metadata,script,previousMetadata,previousScript,vector,model,pending,category,runtime,mirrorPlan)
            VALUES (?,?,?,?,?,?,?,?,1,?,?,?)
            """, id, next, json, script, card == null ? null : before?.Metadata, backup,
            vector, vector == null ? null : ToolSearch.Model, ToolSearch.Normalize(card?.Category), ToolSearch.Normalize(card?.Runtime),
            JsonSerializer.Serialize(plan, DataJson.LineOptions));
        Sync(db, id);
        return card == null ? null : new(card, "local", next, before?.Metadata != null, script);
    }
}
