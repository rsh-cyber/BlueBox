using System.Globalization;
using System.Text;
using System.Text.Json;

namespace BlueBox.Core;

internal static class UnityStructuredText
{
    private static readonly UTF8Encoding Utf8 = new(false, true);

    private enum Column { Invalid, Label, Key, Speaker, Text, Locale }

    internal static bool IsCandidate(AssetRecord asset)
    {
        string name = asset.UnityVirtualPath ?? asset.OriginalName ?? asset.Name;
        if (UnityDialogueNames.Technical(name) || UnityDialogueNames.Technical(asset.Name)) return false;
        string extension = Path.GetExtension(name).ToLowerInvariant();
        return extension is "" or ".txt" or ".json" or ".csv" or ".tsv" or ".bytes" ||
            extension == ".asset" || !extension.Any(character => char.IsAsciiLetter(character));
    }

    internal static UnityDialogueContent? Read(byte[] data, string name, CancellationToken token)
    {
        if (data.Length > UnityDialogueNames.MaxBytes || UnityDialogueNames.Technical(name)) return null;
        try
        {
            string text = Utf8.GetString(data);
            if (text.StartsWith('\ufeff')) text = text[1..];
            if (text.IndexOf('\0') >= 0) return null;
            string extension = Path.GetExtension(name).ToLowerInvariant();
            bool storyName = name.Replace('\\', '/').Split('/').Select(UnityDialogueNames.WithoutTextExtension).Any(UnityDialogueNames.IsDialogue);
            var prefix = text.AsSpan().TrimStart();
            UnityDialogueContent? content;
            if (prefix.StartsWith("{") || prefix.StartsWith("["))
                content = ReadJson(text, storyName, token);
            else
            {
                char separator = extension == ".tsv" ? '\t' : extension == ".csv" ? ',' : DetectSeparator(prefix);
                content = separator == '\0' ? null : ReadDelimited(text, separator, storyName, token);
            }
            if (content == null || content.Rows.Count == 0) return null;
            var seen = new HashSet<(string? Locale, string Label, string Key)>();
            foreach (var row in content.Rows)
            {
                token.ThrowIfCancellationRequested();
                if (row.Key != null && !seen.Add((row.Locale ?? content.Locale, row.Label, row.Key))) return null;
            }
            return content;
        }
        catch (Exception error) when (error is DecoderFallbackException or JsonException or InvalidOperationException)
        {
            return null;
        }
    }

    private static Column Role(string name)
    {
        string field = UnityDialogueNames.Field(name);
        if (UnityDialogueNames.IsLabel(field)) return Column.Label;
        if (UnityDialogueNames.IsKey(field)) return Column.Key;
        if (UnityDialogueNames.IsSpeaker(field)) return Column.Speaker;
        if (UnityDialogueNames.IsText(field)) return Column.Text;
        if (field is "locale" or "language" or "lang" or "localecode" or "languagecode") return Column.Locale;
        return Column.Invalid;
    }

    private static bool ValidSchema(Column[] columns, bool storyName, bool voiceRole) =>
        columns.Length <= 5 && !columns.Contains(Column.Invalid) && columns.Distinct().Count() == columns.Length &&
        columns.Contains(Column.Text) &&
        (columns.Contains(Column.Key) && (columns.Contains(Column.Label) || voiceRole || storyName) ||
         columns.Contains(Column.Speaker) && (columns.Contains(Column.Label) || storyName));

    private static bool TryRow(Column[] columns, string[] values, int line, string scope, out UnityDialogueRow row)
    {
        int Get(Column role) => Array.IndexOf(columns, role);
        string Read(Column role) => Get(role) is >= 0 and var at ? values[at] : "";
        string text = Read(Column.Text), speaker = Read(Column.Speaker);
        string label = Get(Column.Label) >= 0 ? Read(Column.Label) : scope;
        string? key = Get(Column.Key) >= 0 ? Read(Column.Key) : null;
        string locale = Read(Column.Locale);
        string? language = UnityDialogueNames.LocaleToken(locale);
        row = new(label, key, speaker, text, line, -1, language);
        return (label.Length == 0 && Get(Column.Label) < 0 || UnityDialogueNames.KeyToken(label)) &&
            (key == null || UnityDialogueNames.KeyToken(key)) && (Get(Column.Locale) < 0 || language != null) &&
            speaker.Length <= 1024 && !speaker.Any(char.IsControl) && UnityDialogueNames.DialogueText(text);
    }

    private static UnityDialogueContent? ReadJson(string text, bool storyName, CancellationToken token)
    {
        using var json = JsonDocument.Parse(text, new JsonDocumentOptions { MaxDepth = 12 });
        var records = json.RootElement;
        string? locale = null, sourceLocale = null;
        string scope = "";
        if (records.ValueKind == JsonValueKind.Object)
        {
            JsonElement list = default;
            var seen = new HashSet<Column>();
            foreach (var property in records.EnumerateObject())
            {
                string name = UnityDialogueNames.Field(property.Name);
                var value = property.Value;
                if (value.ValueKind == JsonValueKind.Array && (UnityDialogueNames.IsDialogue(name) || name is "entries" or "records" or "strings"))
                {
                    if (list.ValueKind != JsonValueKind.Undefined) return null;
                    list = value;
                    storyName |= UnityDialogueNames.IsDialogue(name);
                }
                else if (value.ValueKind != JsonValueKind.String) return null;
                else if (Role(name) == Column.Locale && seen.Add(Column.Locale))
                {
                    locale = UnityDialogueNames.LocaleToken(value.GetString()!);
                    if (locale == null) return null;
                }
                else if (UnityDialogueNames.IsSourceLocale(name) && sourceLocale == null)
                {
                    sourceLocale = UnityDialogueNames.LocaleToken(value.GetString()!);
                    if (sourceLocale == null) return null;
                }
                else if (Role(name) == Column.Label && seen.Add(Column.Label))
                {
                    scope = value.GetString()!;
                    if (!UnityDialogueNames.KeyToken(scope)) return null;
                }
                else return null;
            }
            records = list;
        }
        if (records.ValueKind != JsonValueKind.Array || records.GetArrayLength() > UnityDialogueNames.MaxRows) return null;
        var rows = new List<UnityDialogueRow>();
        foreach (var record in records.EnumerateArray())
        {
            token.ThrowIfCancellationRequested();
            if (record.ValueKind != JsonValueKind.Object) return null;
            var fields = new List<Column>(5);
            var values = new List<string>(5);
            bool voiceRole = false;
            foreach (var property in record.EnumerateObject())
            {
                var role = Role(property.Name);
                if (role == Column.Invalid || fields.Count == 5) return null;
                fields.Add(role);
                if (role == Column.Speaker) voiceRole = UnityDialogueNames.Field(property.Name) != "name";
                var value = property.Value;
                if (value.ValueKind == JsonValueKind.String) values.Add(value.GetString()!);
                else if (role == Column.Key && value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out long signed))
                    values.Add(signed.ToString(CultureInfo.InvariantCulture));
                else if (role == Column.Key && value.ValueKind == JsonValueKind.Number && value.TryGetUInt64(out ulong unsigned))
                    values.Add(unsigned.ToString(CultureInfo.InvariantCulture));
                else return null;
            }
            var columns = fields.ToArray();
            if (!ValidSchema(columns, storyName, voiceRole) ||
                !TryRow(columns, values.ToArray(), rows.Count + 1, scope, out var row)) return null;
            rows.Add(row);
        }
        return new("Unity TextAsset (49) JSON", rows, locale, sourceLocale);
    }

    private static char DetectSeparator(ReadOnlySpan<char> text)
    {
        int end = text.IndexOfAny('\r', '\n');
        if (end >= 0) text = text[..end];
        return text.Contains('\t') ? '\t' : text.Contains(',') ? ',' : '\0';
    }

    private static UnityDialogueContent? ReadDelimited(string text, char separator, bool storyName, CancellationToken token)
    {
        var cursor = new Delimited(text, separator);
        if (!cursor.TryRead(out var header)) return null;
        var columns = header.Select(Role).ToArray();
        bool voiceRole = header.Any(name => UnityDialogueNames.Field(name) is "speaker" or "actor" or "character");
        if (!ValidSchema(columns, storyName, voiceRole)) return null;
        var rows = new List<UnityDialogueRow>();
        while (!cursor.End)
        {
            token.ThrowIfCancellationRequested();
            int sourceLine = cursor.Line;
            if (!cursor.TryRead(out var fields)) return null;
            if (fields is [""]) continue;
            if (rows.Count >= UnityDialogueNames.MaxRows || fields.Length != columns.Length ||
                !TryRow(columns, fields, sourceLine, "", out var row)) return null;
            rows.Add(row);
        }
        return new(separator == '\t' ? "Unity TextAsset (49) TSV" : "Unity TextAsset (49) CSV", rows);
    }

    private sealed class Delimited(string text, char separator)
    {
        private int at;
        internal int Line { get; private set; } = 1;
        internal bool End => at == text.Length;

        internal bool TryRead(out string[] fields)
        {
            fields = [];
            if (End) return false;
            var row = new List<string>(5);
            do
            {
                if (row.Count == 5) return false;
                string? field = !End && text[at] == '"' ? Quoted() : Plain();
                if (field == null) return false;
                row.Add(field);
                if (End) break;
                if (text[at] is '\r' or '\n')
                {
                    SkipNewline();
                    break;
                }
                if (text[at] != separator) return false;
                at++;
            }
            while (true);
            fields = row.ToArray();
            return true;
        }

        private string? Plain()
        {
            int start = at;
            while (!End && text[at] != separator && text[at] is not ('\r' or '\n'))
            {
                if (text[at] == '"' || at - start >= UnityDialogueNames.MaxText) return null;
                at++;
            }
            return text[start..at];
        }

        private string? Quoted()
        {
            at++;
            var field = new StringBuilder();
            while (!End && field.Length <= UnityDialogueNames.MaxText)
            {
                char character = text[at++];
                if (character == '"')
                {
                    if (End || text[at] != '"') return field.ToString();
                    at++;
                }
                if (character == '\n' || character == '\r' && (End || text[at] != '\n')) Line++;
                field.Append(character);
            }
            return null;
        }

        private void SkipNewline()
        {
            if (text[at++] == '\r' && !End && text[at] == '\n') at++;
            Line++;
        }
    }
}
