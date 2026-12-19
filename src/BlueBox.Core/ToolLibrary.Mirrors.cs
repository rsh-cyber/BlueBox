using System.Security.Cryptography;
using System.Text.Json;

namespace BlueBox.Core;

public sealed partial class ToolLibrary
{
    private const string Absent = "-";
    private sealed record MirrorChange(string Before, string After);
    private sealed record MirrorPlan(MirrorChange Script, MirrorChange Backup)
    {
        public Guid Operation { get; init; } = Guid.NewGuid();
    }

    private sealed class MirrorConflictException(string message) : IOException(message) { }

    private static string Digest(string? value) =>
        value == null ? Absent : Convert.ToHexString(SHA256.HashData(Utf8.GetBytes(value)));

    private static string ReadDigest(string path)
    {
        try { return SafeFiles.HashFile(AgentPaths.Output(path, false)); }
        catch (FileNotFoundException) { return Absent; }
        catch (DirectoryNotFoundException) { return Absent; }
    }

    private MirrorChange PlanMirror(string id, bool previous, string? before, string? after)
    {
        string actual = ReadDigest(Mirror(id, previous));
        if (actual != Absent && actual != Digest(before))
            throw new IOException("脚本副本已在库外变更，请先将其另存后重试。");
        return new(actual, Digest(after));
    }

    // Always publish a new path. A concurrent editor creating the destination wins.
    private static void Publish(string path, Action<Stream> write)
    {
        AgentPaths.Output(path, false);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        string temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        bool owned = false;
        try
        {
            using (var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                owned = true;
                write(output);
                output.Flush(true);
            }
            File.Move(temp, AgentPaths.Output(path, false));
            owned = false;
        }
        finally { if (owned) File.Delete(temp); }
    }

    private void Sync(ToolDatabase db, string id)
    {
        if (BlindTestMode.IsActive) throw new InvalidOperationException("盲测工具库只读，请将本轮自写脚本保存在工作目录。");
        CheckId(id, false);
        var record = Read(db, id) ?? throw new InvalidDataException("待恢复工具记录缺失。");
        if (record.Script != null) CheckScript(record.Script);
        if (record.Backup != null) CheckScript(record.Backup);
        string? json = db.Query("SELECT mirrorPlan FROM tools WHERE id=? AND revision=? AND pending=1",
            r => r.Text(0), id, record.Revision).Single();
        MirrorPlan plan;
        if (json == null)
        {
            // Older clients kept the previous main script only. There is no proof for
            // a replaced backup or deleted tool, so never assume ownership of those bytes.
            string old = ReadDigest(Mirror(id, false)) == Absent ? Absent : Digest(record.Backup);
            plan = new(new(old, Digest(record.Script)), new(Absent, Digest(record.Backup)));
            db.Execute("UPDATE tools SET mirrorPlan=? WHERE id=? AND revision=? AND pending=1",
                JsonSerializer.Serialize(plan, DataJson.LineOptions), id, record.Revision);
        }
        else
        {
            plan = JsonSerializer.Deserialize<MirrorPlan>(json, DataJson.LineOptions)
                ?? throw new InvalidDataException("工具库同步记录缺失。");
            if (plan.Script == null || plan.Backup == null ||
                plan.Script.After != Digest(record.Script) || plan.Backup.After != Digest(record.Backup))
                throw new InvalidDataException("工具库同步记录与目标版本不符。");
        }

        // Check both paths before touching either one. A claimed old file is retained
        // across interruption until the new bytes are verifiably in place.
        var notices = new List<string>();
        Check(false, plan.Script, record.Script);
        Check(true, plan.Backup, record.Backup);
        if (notices.Count != 0) throw new MirrorConflictException(string.Join(" ", notices));
        Apply(true, plan.Backup, record.Backup);
        Apply(false, plan.Script, record.Script);
        db.Execute("UPDATE tools SET pending=0, mirrorPlan=NULL WHERE id=? AND revision=?", id, record.Revision);

        string Held(string path) => path + "." + plan.Operation.ToString("N") + ".pending";

        void Check(bool backup, MirrorChange change, string? value)
        {
            string path = Mirror(id, backup);
            string hash = ReadDigest(path), held = ReadDigest(Held(path));
            if (held != Absent && held != change.Before)
                throw new MirrorConflictException($"工具 {id} 的同步临时文件已被修改，已保留原件，请先另存并移出。");
            if (hash == change.After || hash == change.Before || hash == Absent && held != Absent) return;

            var role = backup ? "backups" : "scripts";
            string prefix = Path.Combine(directory, "conflicts", $"{id}.{record.Revision}.{role}.");
            if (hash != Absent)
            {
                using var input = File.OpenRead(path);
                if (input.Length > 8 * 1024 * 1024)
                    throw new MirrorConflictException($"工具 {id} 的 {role} 文件超出自动备份上限，原件已保留，请先另存。");
                SaveCopy(prefix + "external." + hash + ".txt", hash, output => input.CopyTo(output));
            }
            if (value != null)
                SaveCopy(prefix + "target." + change.After + ".txt", change.After, output => output.Write(Utf8.GetBytes(value)));
            string next = value == null ? "移出该文件" : "将 target 副本恢复到原位";
            notices.Add($"工具 {id} 的 {role} 副本同步冲突，保留现场。请检查 Data/tool-library/conflicts，确认后{next}并重试。");
        }

        static void SaveCopy(string path, string digest, Action<Stream> write)
        {
            if (ReadDigest(path) == Absent) Publish(path, write);
            if (ReadDigest(path) != digest) throw new IOException("工具冲突备份校验失败，原文件已保留。");
        }

        void Apply(bool backup, MirrorChange change, string? value)
        {
            string path = Mirror(id, backup), held = Held(path);
            string hash = ReadDigest(path);
            if (hash != change.After)
            {
                if (hash != Absent)
                {
                    if (hash != change.Before) throw Changed();
                    File.Move(path, AgentPaths.Output(held, false));
                    if (ReadDigest(held) != change.Before)
                    {
                        File.Move(held, AgentPaths.Output(path, false));
                        throw Changed();
                    }
                }
                else if (change.Before != Absent && ReadDigest(held) != change.Before) throw Changed();
                if (value != null) Publish(path, output => output.Write(Utf8.GetBytes(value)));
            }
            if (ReadDigest(path) != change.After) throw Changed();
            string old = ReadDigest(held);
            if (old != Absent)
            {
                if (old != change.Before) throw Changed();
                File.Delete(held);
            }
        }

        MirrorConflictException Changed() => new($"工具 {id} 的脚本或备份在同步期间改变，请重新检查。");
    }
}
