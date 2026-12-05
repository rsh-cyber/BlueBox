using System.Buffers;
using System.Collections.Frozen;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Unicode;
using Microsoft.Win32.SafeHandles;

namespace BlueBox.Core;

public sealed record AuxiliaryTranslationEntry(
    string LineId,
    string OriginalSha256,
    string TargetLanguage,
    string TranslatedText,
    string Model,
    string ProfileName,
    DateTimeOffset UpdatedUtc)
{
    internal bool MatchesOriginal(string? original) => original != null &&
        string.Equals(OriginalSha256, AuxiliaryTranslationStore.HashOriginal(original), StringComparison.OrdinalIgnoreCase);
}

public sealed class AuxiliaryTranslationSnapshot
{
    internal AuxiliaryTranslationSnapshot(Dictionary<(string LineId, string TargetLanguage), AuxiliaryTranslationEntry> entries,
        List<string> diagnostics)
    {
        Entries = entries.ToFrozenDictionary();
        Diagnostics = Array.AsReadOnly(diagnostics.ToArray());
    }

    public IReadOnlyDictionary<(string LineId, string TargetLanguage), AuxiliaryTranslationEntry> Entries { get; }
    public IReadOnlyList<string> Diagnostics { get; }

    public bool TryGet(DialogueLine line, string targetLanguage, [NotNullWhen(true)] out AuxiliaryTranslationEntry? entry)
    {
        string? language = TranslationStorageFile.LanguageKey(targetLanguage);
        if (language != null && Entries.TryGetValue((line.Id, language), out var found) && found.MatchesOriginal(line.Original))
        {
            entry = found;
            return true;
        }

        entry = null;
        return false;
    }
}

public sealed class AuxiliaryTranslationStore
{
    private sealed record OriginalFingerprint(string Sha256);
    private static readonly ConditionalWeakTable<string, OriginalFingerprint> OriginalFingerprints = new();
    private const int CompactionStepBytes = 1024 * 1024;
    private const int MinimumDuplicateRecords = 8;
    private static readonly JsonSerializerOptions LineReadOptions = new(DataJson.LineOptions)
    {
        RespectNullableAnnotations = true,
        RespectRequiredConstructorParameters = true
    };
    private readonly ProjectSession _project;
    private readonly TranslationStorageFile _file;

    public AuxiliaryTranslationStore(ProjectSession project)
    {
        _file = TranslationStorageFile.ForProject(project, "辅助翻译.jsonl");
        _project = project;
    }

    public static string HashOriginal(string original) => OriginalFingerprints.GetValue(original,
        static text => new(Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text))))).Sha256;

    public AuxiliaryTranslationSnapshot Load() => _file.Access(() =>
    {
        var contents = ReadUnlocked();
        return new AuxiliaryTranslationSnapshot(contents.Entries, contents.Diagnostics);
    });

    public AuxiliaryTranslationEntry Save(DialogueLine line, string targetLanguage, string translatedText, string model, string profileName)
    {
        TranslationStorageFile.EnsureWritable(_project);
        ArgumentNullException.ThrowIfNull(line);
        string lineId = line.Id;
        ArgumentException.ThrowIfNullOrWhiteSpace(lineId);
        ArgumentException.ThrowIfNullOrWhiteSpace(translatedText);
        ArgumentNullException.ThrowIfNull(model);
        ArgumentNullException.ThrowIfNull(profileName);
        string language = RequireLanguage(targetLanguage);
        string hash = HashOriginal(line.Original);
        return _file.Access(() =>
        {
            var entry = new AuxiliaryTranslationEntry(lineId, hash, language, translatedText, model, profileName, DateTimeOffset.UtcNow);
            WriteEntryUnlocked(entry);
            return entry;
        });
    }

    public bool Delete(DialogueLine line, string targetLanguage)
    {
        TranslationStorageFile.EnsureWritable(_project);
        ArgumentNullException.ThrowIfNull(line);
        string language = RequireLanguage(targetLanguage);
        return _file.Access(() =>
        {
            var entries = ReadUnlocked().Entries;
            var key = (line.Id, language);
            if (!entries.TryGetValue(key, out var entry) || !entry.MatchesOriginal(line.Original)) return false;
            entries.Remove(key);
            ReplaceEntries(entries.Values);
            return true;
        });
    }

    public int Clear(string targetLanguage)
    {
        TranslationStorageFile.EnsureWritable(_project);
        string language = RequireLanguage(targetLanguage);
        return _file.Access(() =>
        {
            var entries = ReadUnlocked().Entries;
            var removed = entries.Keys.Where(key => key.TargetLanguage == language).ToArray();
            if (removed.Length == 0) return 0;
            foreach (var key in removed) entries.Remove(key);
            ReplaceEntries(entries.Values);
            return removed.Length;
        });
    }

    private void WriteEntryUnlocked(AuxiliaryTranslationEntry entry)
    {
        byte[] record = JsonSerializer.SerializeToUtf8Bytes(entry, DataJson.LineOptions);
        _file.PrepareParent();
        Contents? replacement = null;
        using (var stream = new FileStream(_file.FilePath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.Read))
        {
            long length = stream.Length;
            bool mayAppend = HasSingleLink(stream.SafeFileHandle);
            // Inspect for duplicates only as the journal crosses a size boundary. A batch does not rescan on every sentence.
            if (!mayAppend || length / CompactionStepBytes != (length + record.Length + 2) / CompactionStepBytes)
            {
                var contents = ReadRecords(stream);
                if (!mayAppend || (contents.Diagnostics.Count == 0 && contents.ValidRecords - contents.Entries.Count >= MinimumDuplicateRecords))
                    replacement = contents;
            }

            if (replacement == null)
            {
                if (length != 0)
                {
                    stream.Position = length - 1;
                    // Keep a truncated last record isolated so a later valid write can still be read.
                    if (stream.ReadByte() != '\n') stream.WriteByte((byte)'\n');
                }
                stream.Write(record);
                stream.WriteByte((byte)'\n');
                stream.Flush(flushToDisk: true);
                return;
            }
        }

        replacement.Entries[(entry.LineId, entry.TargetLanguage)] = entry;
        ReplaceEntries(replacement.Entries.Values);
    }

    private void ReplaceEntries(IEnumerable<AuxiliaryTranslationEntry> entries) => _file.Replace(output =>
    {
        foreach (var entry in entries)
        {
            JsonSerializer.Serialize(output, entry, DataJson.LineOptions);
            output.WriteByte((byte)'\n');
        }
    });

    private Contents ReadUnlocked()
    {
        using var input = _file.OpenRead();
        return input == null ? new() : ReadRecords(input);
    }

    private static Contents ReadRecords(Stream input)
    {
        var contents = new Contents();
        byte[] buffer = new byte[64 * 1024];
        var partial = new ArrayBufferWriter<byte>();
        int lineNumber = 0;
        int count;
        while ((count = input.Read(buffer)) != 0)
        {
            ReadOnlySpan<byte> remainder = buffer.AsSpan(0, count);
            int newline;
            while ((newline = remainder.IndexOf((byte)'\n')) >= 0)
            {
                var segment = remainder[..newline];
                lineNumber++;
                if (partial.WrittenCount == 0) ReadRecord(segment, lineNumber, contents);
                else
                {
                    partial.Write(segment);
                    ReadRecord(partial.WrittenSpan, lineNumber, contents);
                    partial.Clear();
                }
                remainder = remainder[(newline + 1)..];
            }
            partial.Write(remainder);
        }
        if (partial.WrittenCount != 0) ReadRecord(partial.WrittenSpan, lineNumber + 1, contents);
        return contents;
    }

    private static void ReadRecord(ReadOnlySpan<byte> record, int number, Contents contents)
    {
        if (number == 1 && record.StartsWith("\uFEFF"u8)) record = record[3..];
        record = record.Trim(" \t\r"u8);
        if (record.IsEmpty) return;

        try
        {
            if (Utf8.IsValid(record) && JsonSerializer.Deserialize<AuxiliaryTranslationEntry>(record, LineReadOptions) is { } entry &&
                !string.IsNullOrWhiteSpace(entry.LineId) && !string.IsNullOrWhiteSpace(entry.TranslatedText) &&
                entry.OriginalSha256.Length == 64 && entry.OriginalSha256.All(Uri.IsHexDigit) &&
                TranslationStorageFile.LanguageKey(entry.TargetLanguage) is { } language && entry.UpdatedUtc != default)
            {
                contents.Entries[(entry.LineId, language)] = language == entry.TargetLanguage ? entry : entry with { TargetLanguage = language };
                contents.ValidRecords++;
                return;
            }
        }
        catch (JsonException) { }

        contents.Diagnostics.Add($"辅助翻译.jsonl 第 {number} 行损坏，已跳过。");
    }

    private static string RequireLanguage(string language) => TranslationStorageFile.LanguageKey(language)
        ?? throw new ArgumentException("请选择支持的目标语种。", nameof(language));

    private static bool HasSingleLink(SafeFileHandle file) => OperatingSystem.IsWindows() &&
        GetFileInformationByHandleEx(file, FileStandardInfoClass, out var info, (uint)Marshal.SizeOf<FileStandardInfo>()) && info.NumberOfLinks == 1;

    // Appending to a multiply-linked file would change the other link, which may be an existing project file.
    private const int FileStandardInfoClass = 1;

    [StructLayout(LayoutKind.Sequential)]
    private struct FileStandardInfo
    {
        public long AllocationSize;
        public long EndOfFile;
        public uint NumberOfLinks;
        public byte DeletePending;
        public byte Directory;
    }

    [DllImport("kernel32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandleEx(SafeFileHandle file, int informationClass, out FileStandardInfo info, uint size);

    private sealed class Contents
    {
        internal Dictionary<(string LineId, string TargetLanguage), AuxiliaryTranslationEntry> Entries { get; } = new();
        internal List<string> Diagnostics { get; } = [];
        internal int ValidRecords { get; set; }
    }
}
