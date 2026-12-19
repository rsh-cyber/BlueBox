using System.Runtime.InteropServices;

namespace BlueBox.Core;

// Windows already ships the SQLite provider used by IgsArchives. All values are bound parameters.
internal sealed class ToolDatabase : IDisposable
{
    private nint handle;
    private const int Row = 100, Done = 101;
    internal ToolDatabase(string path, bool readOnly)
    {
        AgentPaths.Output(path, false);
        foreach (string suffix in new[] { "-journal", "-wal", "-shm" })
            AgentPaths.Output(path + suffix, false);
        try
        {
            Check(Native.sqlite3_open_v2(path, out handle, readOnly ? 1 : 6, 0));
            Check(Native.sqlite3_busy_timeout(handle, 5000));
            Execute("PRAGMA trusted_schema=OFF");
            if (readOnly) Execute("PRAGMA query_only=ON");
        }
        catch { Dispose(); throw; }
    }

    internal void Initialize(bool local = true)
    {
        var version = Query("PRAGMA user_version", s => s.Number(0)).Single();
        if (version == (local ? 3 : 1)) return;
        if (version != 0 && !(local && version is 1 or 2)) throw new InvalidDataException("工具库版本不兼容，请使用匹配的蓝匣版本。");
        Execute("BEGIN IMMEDIATE");
        Execute("""
            CREATE TABLE IF NOT EXISTS tools (
                id TEXT PRIMARY KEY, revision INTEGER NOT NULL, metadata TEXT, script TEXT,
                previousMetadata TEXT, previousScript TEXT, vector BLOB, model TEXT, pending INTEGER NOT NULL)
            """);
        if (local && version < 2)
        {
            Execute("ALTER TABLE tools ADD COLUMN category TEXT");
            Execute("ALTER TABLE tools ADD COLUMN runtime TEXT");
            Execute("CREATE INDEX tools_category ON tools(category)");
            Execute("CREATE INDEX tools_runtime ON tools(runtime)");
            Execute("CREATE INDEX tools_pending ON tools(pending) WHERE pending=1");
            foreach (var row in Query("SELECT id,metadata FROM tools WHERE metadata IS NOT NULL", r => (Id:r.Text(0), Json:r.Text(1)!)))
            {
                var card = System.Text.Json.JsonSerializer.Deserialize<LibraryTool>(row.Json, DataJson.LineOptions)
                    ?? throw new InvalidDataException("无法重建本机工具分类。");
                Execute("UPDATE tools SET category=?, runtime=? WHERE id=?", ToolSearch.Normalize(card.Category),
                    ToolSearch.Normalize(card.Runtime), row.Id);
            }
        }
        if (local)
        {
            // NULL distinguishes pending operations left by clients without a mirror journal.
            Execute("ALTER TABLE tools ADD COLUMN mirrorPlan TEXT");
            Execute("PRAGMA user_version=3");
        }
        else Execute("PRAGMA user_version=1");
        Execute("COMMIT");
    }

    private void Check(int result)
    {
        if (result != 0) throw new IOException($"工具库操作失败 (SQLite {result})。请检查权限、文件完整性和占用情况。");
    }

    internal readonly record struct Statement(nint Handle)
    {
        internal string? Text(int index) => Marshal.PtrToStringUTF8(Native.sqlite3_column_text(Handle, index));
        internal int Number(int index) => Native.sqlite3_column_int(Handle, index);
        internal float[]? Vector(int index)
        {
            if (Native.sqlite3_column_bytes(Handle, index) != 384 * sizeof(float)) return null;
            var vector = new float[384];
            Marshal.Copy(Native.sqlite3_column_blob(Handle, index), vector, 0, vector.Length);
            return vector.All(float.IsFinite) ? vector : null;
        }
    }

    internal void Execute(string sql, params object?[] values) => Query(sql, _ => 0, values);

    internal List<T> Query<T>(string sql, Func<Statement,T> read, params object?[] values)
    {
        ObjectDisposedException.ThrowIf(handle == 0, this);
        Check(Native.sqlite3_prepare_v2(handle, sql, -1, out var statement, 0));
        try
        {
            for (int i = 0; i < values.Length; i++)
                Check(values[i] switch
                {
                    null => Native.sqlite3_bind_null(statement, i + 1),
                    int n => Native.sqlite3_bind_int(statement, i + 1, n),
                    string text => Native.sqlite3_bind_text(statement, i + 1, text, -1, -1),
                    float[] vector => Native.sqlite3_bind_blob(statement, i + 1, vector, vector.Length * sizeof(float), -1),
                    _ => throw new ArgumentException("不支持的工具库字段类型。")
                });
            var rows = new List<T>();
            int step;
            while ((step = Native.sqlite3_step(statement)) == Row) rows.Add(read(new(statement)));
            if (step != Done) Check(step);
            return rows;
        }
        finally { Native.sqlite3_finalize(statement); }
    }

    public void Dispose()
    {
        if (handle != 0) Native.sqlite3_close_v2(handle);
        handle = 0;
    }

    private static class Native
    {
        private const string Dll = "winsqlite3.dll";
        private const CallingConvention C = CallingConvention.Cdecl;
        [DllImport(Dll, CallingConvention = C)] internal static extern int sqlite3_open_v2([MarshalAs(UnmanagedType.LPUTF8Str)] string path, out nint db, int flags, nint vfs);
        [DllImport(Dll, CallingConvention = C)] internal static extern int sqlite3_close_v2(nint db);
        [DllImport(Dll, CallingConvention = C)] internal static extern int sqlite3_busy_timeout(nint db, int ms);
        [DllImport(Dll, CallingConvention = C)] internal static extern int sqlite3_prepare_v2(nint db, [MarshalAs(UnmanagedType.LPUTF8Str)] string sql, int length, out nint statement, nint tail);
        [DllImport(Dll, CallingConvention = C)] internal static extern int sqlite3_bind_text(nint st, int index, [MarshalAs(UnmanagedType.LPUTF8Str)] string text, int length, nint destructor);
        [DllImport(Dll, CallingConvention = C)] internal static extern int sqlite3_bind_blob(nint st, int index, float[] data, int length, nint destructor);
        [DllImport(Dll, CallingConvention = C)] internal static extern int sqlite3_bind_int(nint st, int index, int value);
        [DllImport(Dll, CallingConvention = C)] internal static extern int sqlite3_bind_null(nint st, int index);
        [DllImport(Dll, CallingConvention = C)] internal static extern int sqlite3_step(nint st);
        [DllImport(Dll, CallingConvention = C)] internal static extern int sqlite3_finalize(nint st);
        [DllImport(Dll, CallingConvention = C)] internal static extern nint sqlite3_column_text(nint st, int index);
        [DllImport(Dll, CallingConvention = C)] internal static extern int sqlite3_column_int(nint st, int index);
        [DllImport(Dll, CallingConvention = C)] internal static extern int sqlite3_column_bytes(nint st, int index);
        [DllImport(Dll, CallingConvention = C)] internal static extern nint sqlite3_column_blob(nint st, int index);
    }
}
