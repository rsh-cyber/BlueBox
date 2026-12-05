using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace BlueBox.Core;

internal static partial class LegacyArchives
{
    private sealed record IgsResource(string Name, long Position, int Size);

    private const int IgsPlainPrefixSize = 256;
    private const int IgsCipherPrefixSize = 272;
    private const int IgsAesBlockSize = 16;

    private static IEnumerable<string> IgsIndexes(string archive)
    {
        var options = new EnumerationOptions
        {
            AttributesToSkip = FileAttributes.ReparsePoint,
            IgnoreInaccessible = true,
            MatchCasing = MatchCasing.CaseInsensitive,
        };
        return Directory.EnumerateFiles(Path.GetDirectoryName(archive)!, "*.db", options);
    }

    private static bool MayHaveIgsIndex(string archive, long length)
    {
        if (!OperatingSystem.IsWindows() || length < IgsCipherPrefixSize) return false;
        try { return IgsIndexes(archive).Any(); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return false; }
    }

    private static (string Path, List<IgsResource> Entries)? FindIgsIndex(DirectoryReader reader)
    {
        (string Path, List<IgsResource> Entries)? match = null;
        using var aes = Aes.Create();
        foreach (string candidate in IgsIndexes(reader.PathName).Order(StringComparer.OrdinalIgnoreCase))
        {
            reader.Cancellation.ThrowIfCancellationRequested();
            List<IgsResource>? entries;
            try
            {
                ProjectOrganizer.CheckPath(reader.Root, candidate);
                entries = ReadIgsIndex(candidate, reader.Stem, reader.Cancellation);
                if (entries == null || !MatchesIgsPayload(reader, entries, aes)) continue;
            }
            catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or System.Text.DecoderFallbackException)
            {
                continue;
            }
            if (match is { } previous && !previous.Entries.SequenceEqual(entries))
                throw new InvalidDataException("多个 SQLite 索引与 DAT 载荷匹配，但条目目录不同。");
            match ??= (candidate, entries);
        }
        return match;
    }

    private static int IgsStoredLength(int size) => IgsCipherPrefixSize + Math.Max(0, size - IgsPlainPrefixSize);

    private static bool MatchesIgsPayload(DirectoryReader reader, List<IgsResource> entries, Aes aes)
    {
        Span<byte> blocks = stackalloc byte[2 * IgsAesBlockSize];
        Span<byte> padding = stackalloc byte[IgsAesBlockSize];
        foreach (var entry in entries)
        {
            reader.Cancellation.ThrowIfCancellationRequested();
            if (entry.Position > reader.Length || IgsStoredLength(entry.Size) > reader.Length - entry.Position)
                return false;
            _ = CatalogArchives.SafeName(entry.Name);
            // CBC needs only the two final ciphertext blocks to verify the fixed, full PKCS#7 padding block.
            reader.SourceStream.Position = entry.Position + IgsCipherPrefixSize - blocks.Length;
            reader.SourceStream.ReadExactly(blocks);
            aes.Key = IgsKey(Utf8.GetBytes(entry.Name), 32);
            if (!aes.TryDecryptCbc(blocks[IgsAesBlockSize..], blocks[..IgsAesBlockSize], padding,
                                   out int written, PaddingMode.None) ||
                written != IgsAesBlockSize || padding.ContainsAnyExcept((byte)IgsAesBlockSize))
                return false;
        }
        return true;
    }

    private static void ReadIgsArchive(DirectoryReader reader)
    {
        if (FindIgsIndex(reader) is not { } index)
            throw new InvalidDataException("没有与该 DAT 载荷匹配的自包含 SQLite 索引。");
        reader.RequiredSourcePaths = [index.Path];
        foreach (var entry in index.Entries)
            reader.Add(entry.Name, entry.Position, IgsStoredLength(entry.Size), Storage.IgsAesPrefix,
                       entry.Size, mask: Utf8.GetBytes(entry.Name));
    }

    private static List<IgsResource>? ReadIgsIndex(string path, string stem, CancellationToken token)
    {
        // Keep this standalone snapshot stable for both the header check and SQLite's immutable read.
        using var file = File.OpenRead(path);
        if (file.Length < 100 || File.Exists(path + "-wal") || File.Exists(path + "-journal")) return null;
        Span<byte> head = stackalloc byte[16];
        file.ReadExactly(head);
        if (!head.SequenceEqual("SQLite format 3\0"u8)) return null;
        const string query = """
            SELECT filepath, offset, size
            FROM file_infos
            WHERE archiveID = (
                SELECT min(id) FROM archives WHERE name = ?1 HAVING count(*) = 1
            )
            """;
        const int readOnlyUri = 0x41; // SQLITE_OPEN_READONLY | SQLITE_OPEN_URI
        string uri = new Uri(path).AbsoluteUri + "?immutable=1";
        if (IgsSql.Open(uri, out IntPtr database, readOnlyUri, IntPtr.Zero) != 0)
        {
            if (database != IntPtr.Zero) IgsSql.Close(database);
            return null;
        }
        try
        {
            if (IgsSql.Prepare(database, query, -1, out IntPtr statement, IntPtr.Zero) != 0) return null;
            try
            {
                if (IgsSql.BindText(statement, 1, stem, -1, new IntPtr(-1)) != 0) return null;
                var entries = new List<IgsResource>();
                int result;
                while ((result = IgsSql.Step(statement)) == 100)
                {
                    token.ThrowIfCancellationRequested();
                    if (entries.Count == 200000 || IgsSql.Type(statement, 0) != 3 ||
                        IgsSql.Type(statement, 1) != 1 || IgsSql.Type(statement, 2) != 1) return null;
                    IntPtr value = IgsSql.Text(statement, 0);
                    int length = IgsSql.Bytes(statement, 0);
                    if (value == IntPtr.Zero || length is <= 0 or > 4096) return null;
                    var name = new byte[length];
                    Marshal.Copy(value, name, 0, length);
                    if (name.AsSpan().Contains((byte)0)) return null;
                    long start = IgsSql.Integer(statement, 1), size = IgsSql.Integer(statement, 2);
                    if (start < 0 || size < 0 || size > LegacyCompression.MaxOutput) return null;
                    entries.Add(new(Utf8.GetString(name), start, (int)size));
                }
                return result == 101 && entries.Count > 0 ? entries : null;
            }
            finally { IgsSql.Finalize(statement); }
        }
        finally { IgsSql.Close(database); }
    }

    private static byte[] RestoreIgsPayload(DirectoryReader reader, Entry entry, CancellationToken token)
    {
        var header = reader.Read(entry.Offset, IgsCipherPrefixSize);
        using var aes = Aes.Create();
        aes.Key = IgsKey(entry.Buffer!, 32);
        byte[] prefix;
        try
        {
            prefix = aes.DecryptCbc(header, IgsKey(entry.Buffer!, 16), PaddingMode.PKCS7);
        }
        catch (CryptographicException error)
        {
            throw new InvalidDataException("IGS 条目首块不能验证。", error);
        }
        Check(prefix.Length == IgsPlainPrefixSize);
        if (entry.Expanded <= IgsPlainPrefixSize) return prefix[..entry.Expanded];
        token.ThrowIfCancellationRequested();
        var body = new byte[entry.Expanded];
        prefix.CopyTo(body, 0);
        reader.Read(entry.Offset + IgsCipherPrefixSize, entry.Expanded - IgsPlainPrefixSize, LegacyCompression.MaxOutput)
              .CopyTo(body, IgsPlainPrefixSize);
        return body;
    }

    private static byte[] IgsKey(ReadOnlySpan<byte> name, int size)
    {
        var bytes = new byte[size];
        for (int i = 0; i < name.Length; i++) bytes[i % size] ^= name[i];
        return bytes;
    }

    private static class IgsSql
    {
        private const string Library = "winsqlite3.dll";

        [DllImport(Library, EntryPoint = "sqlite3_open_v2", CallingConvention = CallingConvention.Cdecl)]
        internal static extern int Open([MarshalAs(UnmanagedType.LPUTF8Str)] string filename, out IntPtr database, int flags, IntPtr vfs);

        [DllImport(Library, EntryPoint = "sqlite3_close_v2", CallingConvention = CallingConvention.Cdecl)]
        internal static extern int Close(IntPtr database);

        [DllImport(Library, EntryPoint = "sqlite3_prepare_v2", CallingConvention = CallingConvention.Cdecl)]
        internal static extern int Prepare(IntPtr database, [MarshalAs(UnmanagedType.LPUTF8Str)] string query,
                                           int bytes, out IntPtr statement, IntPtr tail);

        [DllImport(Library, EntryPoint = "sqlite3_bind_text", CallingConvention = CallingConvention.Cdecl)]
        internal static extern int BindText(IntPtr statement, int argument, [MarshalAs(UnmanagedType.LPUTF8Str)] string value,
                                            int bytes, IntPtr destructor);

        [DllImport(Library, EntryPoint = "sqlite3_step", CallingConvention = CallingConvention.Cdecl)]
        internal static extern int Step(IntPtr statement);

        [DllImport(Library, EntryPoint = "sqlite3_finalize", CallingConvention = CallingConvention.Cdecl)]
        internal static extern int Finalize(IntPtr statement);

        [DllImport(Library, EntryPoint = "sqlite3_column_type", CallingConvention = CallingConvention.Cdecl)]
        internal static extern int Type(IntPtr statement, int column);

        [DllImport(Library, EntryPoint = "sqlite3_column_text", CallingConvention = CallingConvention.Cdecl)]
        internal static extern IntPtr Text(IntPtr statement, int column);

        [DllImport(Library, EntryPoint = "sqlite3_column_bytes", CallingConvention = CallingConvention.Cdecl)]
        internal static extern int Bytes(IntPtr statement, int column);

        [DllImport(Library, EntryPoint = "sqlite3_column_int64", CallingConvention = CallingConvention.Cdecl)]
        internal static extern long Integer(IntPtr statement, int column);
    }
}
