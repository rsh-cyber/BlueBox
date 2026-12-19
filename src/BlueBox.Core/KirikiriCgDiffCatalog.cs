using System.Text;

namespace BlueBox.Core;

public sealed record CoHxCatalogAudit(int TagCount, int MappingCount, int MappedMatched, int MappedMissingContainer,
    int MappedMissingLayer, int UnmappedTags, int AmbiguousEntries, int ContainerExtraDiffs,
    string CgListEncoding, string DiffMapEncoding)
{
    public int UnknownEntries { get; init; }
    public int InvalidStacks { get; init; }
    public int MatchedStacks { get; init; }
    public int UnsupportedMultiContainerCount { get; init; }
}

internal sealed record CgCatalogDetail(string Tag, string BaseFile, string Diff, string Container, int? LayerId,
    string Status, bool InCgList = false, string Thumbnail = "")
{
    public string[] LayerNames { get; init; } = [];
    public int[] LayerIds { get; init; } = [];
    internal PimgPlan? Plan { get; init; }
}

// Columns preserves order, duplicates and extensions, including malformed pairs. Never use them as paths.
internal sealed record CgDefinition(string[] Columns, Dictionary<string, string> Properties, string[] LayerNames, string? Error)
{
    public string Tag => Columns[0];
    public string BaseFile => Columns.Length < 2 ? "" : Columns[1].Replace('\\', '/');
    internal bool Equivalent(CgDefinition other) =>
        StringComparer.OrdinalIgnoreCase.Equals(BaseFile, other.BaseFile) && Error == other.Error &&
        Properties.Count == other.Properties.Count && Properties.All(p =>
            other.Properties.TryGetValue(p.Key, out string? value) && StringComparer.OrdinalIgnoreCase.Equals(p.Value, value));
}

internal sealed record CgCatalogFormat(int RowCount, Dictionary<string, int> PropertyKeys,
    Dictionary<int, int> ColumnCounts, Dictionary<int, int> LayerDepths, int UnknownRows, CgDefinition[] Examples);
internal sealed record CgCatalogResult(CoHxCatalogAudit Summary, CgCatalogDetail[] Details,
    CgCatalogFormat Format, CgDefinition[] Definitions);

/// <summary>Catalog keys are logical names. No string from either catalog is ever opened as a path.</summary>
internal static class KirikiriCgDiffCatalog
{
    internal const int MaxBytes = 16 << 20;
    private const int MaxEntries = 200_000;
    private static readonly StringComparer Names = StringComparer.OrdinalIgnoreCase;
    private static readonly Encoding Utf8 = new UTF8Encoding(false, true);
    private static readonly Encoding Utf16Le = new UnicodeEncoding(false, false, true);
    private static readonly Encoding Utf16Be = new UnicodeEncoding(true, false, true);

    private static (string Text, string Encoding) Decode(byte[]? bytes)
    {
        if (bytes == null) return ("", "absent");
        if (bytes.Length > MaxBytes) throw new InvalidDataException("catalog-too-large");
        try
        {
            if (KirikiriTextStream.IsEncoded(bytes))
                return (KirikiriTextStream.Decode(bytes, MaxBytes, out int mode).TrimStart('\ufeff'), $"Kirikiri-{mode}");
            if (bytes is [0xff, 0xfe, ..]) return (Utf16Le.GetString(bytes, 2, bytes.Length - 2), "UTF-16LE");
            if (bytes is [0xfe, 0xff, ..]) return (Utf16Be.GetString(bytes, 2, bytes.Length - 2), "UTF-16BE");
            if (bytes is [0xef, 0xbb, 0xbf, ..]) return (Utf8.GetString(bytes, 3, bytes.Length - 3), "UTF-8-BOM");
            // A BOM-less catalog can contain CJK cells. Inspect the byte order of ASCII punctuation.
            if ((bytes.Length & 1) == 0 && bytes.AsSpan().Contains((byte)0))
            {
                int le = 0, be = 0;
                for (int i = 0; i < bytes.Length; i += 2)
                {
                    if (bytes[i] is 44 or 10 or 13 && bytes[i + 1] == 0) le++;
                    if (bytes[i + 1] is 44 or 10 or 13 && bytes[i] == 0) be++;
                }
                if (le > be) return (Utf16Le.GetString(bytes), "UTF-16LE");
                if (be > le) return (Utf16Be.GetString(bytes), "UTF-16BE");
            }
            try { return (Utf8.GetString(bytes), "UTF-8"); }
            catch (DecoderFallbackException) { return (DataJson.Japanese.GetString(bytes), "CP932"); }
        }
        catch (DecoderFallbackException error) { throw new InvalidDataException("catalog-encoding", error); }
    }

    private static IEnumerable<string[]> Rows(string text, CancellationToken token)
    {
        if (text.Contains('\0')) throw new InvalidDataException("catalog-encoding");
        using var reader = new StringReader(text);
        int rows = 0;
        while (reader.ReadLine() is { } line)
        {
            token.ThrowIfCancellationRequested();
            line = line.Trim();
            if (line.Length == 0 || line[0] is '#' or ':' or '*') continue;
            if (++rows > MaxEntries || line.Length > 128 * 1024) throw new InvalidDataException("catalog-too-large");
            var fields = new List<string>();
            var value = new StringBuilder();
            bool quoted = false;
            for (int i = 0; i < line.Length; i++)
            {
                char c = line[i];
                if (c == '"')
                {
                    if (quoted && i + 1 < line.Length && line[i + 1] == '"') { value.Append('"'); i++; }
                    else quoted = !quoted;
                }
                else if (c == ',' && !quoted)
                {
                    if (fields.Count >= 4096) throw new InvalidDataException("catalog-too-large");
                    fields.Add(value.ToString().Trim());
                    value.Clear();
                }
                else value.Append(c);
            }
            if (quoted) throw new InvalidDataException("catalog-unclosed-quote");
            fields.Add(value.ToString().Trim());
            yield return fields.ToArray();
        }
    }

    private static Dictionary<string, string> Tags(string text, CancellationToken token, out int rowCount)
    {
        rowCount = 0;
        var tags = new Dictionary<string, string>(Names);
        // The journal repeats the thumbnail for each distinct tag. A single long name
        // with thousands of short tag cells must not amplify into a multi-GB report.
        long thumbnailCharacters = 0;
        foreach (var row in Rows(text, token))
        {
            rowCount++;
            for (int column = 1; column < row.Length; column++)
            {
                string cell = row[column];
                int condition = cell.IndexOf('?');
                if (condition >= 0) cell = cell[..condition];
                foreach (string part in cell.Split('|', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
                {
                    string tag = part.TrimStart('*').Trim();
                    int at = tag.LastIndexOf('<');
                    if (at >= 0 && tag.EndsWith('>') && tag.AsSpan(at).Contains(':')) tag = tag[..at].TrimEnd();
                    if (tag.Length == 0) continue;
                    if (!tags.TryAdd(tag, row[0])) continue; // Keep the first declaration.
                    thumbnailCharacters += row[0].Length;
                    if (tags.Count > MaxEntries || thumbnailCharacters > MaxBytes)
                        throw new InvalidDataException("catalog-too-large");
                }
            }
        }
        return tags;
    }

    private sealed class Table
    {
        internal readonly List<CgDefinition> Rows = [];
        internal readonly Dictionary<string, CgDefinition> Unique = new(Names);
        internal readonly HashSet<string> Conflicts = new(Names);
        internal readonly Dictionary<string, int> PropertyKeys = new(Names);

        internal CgCatalogFormat Describe() => new(Rows.Count, PropertyKeys,
            Rows.GroupBy(r => r.Columns.Length).ToDictionary(g => g.Key, g => g.Count()),
            Rows.GroupBy(r => r.LayerNames.Length).ToDictionary(g => g.Key, g => g.Count()),
            Rows.Count(r => r.Error == "unknown-diff-format"),
            Rows.DistinctBy(r => (r.Error, r.Properties.ContainsKey("seton"), r.LayerNames.Length, r.Columns.Length))
                .Take(12).ToArray());
    }

    private static Table Definitions(string text, CancellationToken token)
    {
        var table = new Table();
        int cellsLeft = 1_048_576;
        foreach (var row in Rows(text, token))
        {
            if ((cellsLeft -= row.Length) < 0) throw new InvalidDataException("catalog-too-large");
            var props = new Dictionary<string, string>(Names);
            bool invalid = row.Length < 4 || row[0].Length == 0 || row[1].Length == 0;
            bool conflict = false;
            for (int i = 2; i < row.Length; i += 2)
            {
                string key = row[i];
                string value = i + 1 < row.Length ? row[i + 1] : "";
                if (key.Length == 0 && value.Length == 0) continue; // trailing empty CSV cells
                if (key.Length == 0 || i + 1 == row.Length) invalid = true;
                table.PropertyKeys[key] = table.PropertyKeys.GetValueOrDefault(key) + 1;
                if (!props.TryAdd(key, value) && !Names.Equals(value, props[key])) conflict = true;
            }

            // Yuzusoft seton lists visible layers from front to back. A diff is a single
            // named target and may already carry an internal diff_id chain.
            bool set = props.TryGetValue("seton", out string? order);
            bool diff = props.TryGetValue("diff", out string? name);
            string[] stack = set ? order!.Split(':', StringSplitOptions.TrimEntries) : diff ? [name!] : [];
            if (set) Array.Reverse(stack);
            if (set && diff && !Names.Equals(name, stack[^1])) conflict = true;
            if (stack.Length is 0 or > 32768 || stack.Any(n => n.Length is 0 or > 512)) invalid = true;
            if ((cellsLeft -= stack.Length) < 0) throw new InvalidDataException("catalog-too-large");
            if (!invalid && stack.Length > 1 && stack.Distinct(Names).Count() != stack.Length) conflict = true;
            var entry = new CgDefinition(row, props, stack,
                conflict ? "ambiguous-diff-entry" : invalid ? "unknown-diff-format" : null);
            table.Rows.Add(entry);
            if (entry.Tag.Length == 0) continue;
            if ((!table.Unique.TryAdd(entry.Tag, entry) && !table.Unique[entry.Tag].Equivalent(entry)) || conflict)
                table.Conflicts.Add(entry.Tag);
        }
        return table;
    }

    // Keep the same CSV, text-stream, quoting and conflict rules as the renderer.
    // Only the aggregate counts leave the host. A rejected mapping cannot support a pair.
    internal static (string Encoding, int Rows, HashSet<string> Keys) Preview(byte[] bytes, bool list,
        CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var decoded = Decode(bytes);
        if (list)
        {
            var tags = Tags(decoded.Text, token, out int rows);
            return (decoded.Encoding, rows, tags.Keys.ToHashSet(Names));
        }
        var table = Definitions(decoded.Text, token);
        return (decoded.Encoding, table.Rows.Count, table.Unique.Values.Where(d => d.Error == null &&
            !table.Conflicts.Contains(d.Tag)).Select(d => d.Tag).ToHashSet(Names));
    }

    internal static string[] BaseFiles(byte[] diffMap, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var table = Definitions(Decode(diffMap).Text, token);
        return table.Unique.Values.Where(d => d.Error == null && !table.Conflicts.Contains(d.Tag))
            .Select(d => d.BaseFile).Distinct(Names).ToArray();
    }

    // The live host and the project-only continuation must form exactly the same queue.
    internal static PimgContainer Bind(PimgContainer model, IEnumerable<CgCatalogDetail> matches)
    {
        static string Stack(PimgPlan p) => string.Join(",", p.Stack.Select(l => l.LayerId));
        var mapped = matches.Select(d => d.Plan!).DistinctBy(Stack).ToList();
        if (mapped.Count == 0) return model;
        var keys = mapped.Select(Stack).ToHashSet();
        var backed = mapped.SelectMany(p => p.Stack.Skip(1)).Select(l => l.Order).ToHashSet();
        foreach (var native in model.Plans)
        {
            if (native.Error == "partial-layer-without-base" && backed.Contains(native.Target.Order)) continue;
            if (native.Error == null && keys.Contains(Stack(native))) continue;
            mapped.Add(native);
        }
        return new(model.Width, model.Height, model.Layers, mapped.ToArray());
    }

    private static string Key(string path) => Path.GetExtension(path).ToLowerInvariant() switch
    {
        ".psb" or ".pimg" => path[..path.LastIndexOf('.')],
        _ => path
    };

    internal static CgCatalogResult Audit(byte[]? cgList, byte[]? diffMap,
        IReadOnlyList<(string RelativePath, bool Anonymous, PimgContainer Container)> containers,
        CancellationToken token = default, IReadOnlyDictionary<string, string>? aliases = null,
        IReadOnlySet<string>? selectedSource = null)
    {
        token.ThrowIfCancellationRequested();
        var list = Decode(cgList);
        var diff = Decode(diffMap);
        var tags = Tags(list.Text, token, out _);
        var table = Definitions(diff.Text, token);
        var details = new List<CgCatalogDetail>();
        var paths = new Dictionary<string, int?>(Names);
        var logicalNames = new Dictionary<string, string>(Names);
        var preferred = new Dictionary<string, int?>(Names);
        void Register(string key, string logical, string path, int index)
        {
            if (!paths.TryAdd(key, index)) paths[key] = null;
            // Never use the selected archive to choose between unrelated directory stems or
            // different extensions. Two candidates in the selected archive remain ambiguous.
            if (!logicalNames.TryAdd(key, logical) && !Names.Equals(logicalNames[key], logical)) preferred[key] = null;
            if (selectedSource?.Contains(path) == true && !preferred.TryAdd(key, index)) preferred[key] = null;
        }
        for (int i = 0; i < containers.Count; i++)
        {
            token.ThrowIfCancellationRequested();
            var (path, anonymous, _) = containers[i];
            if (anonymous && aliases?.ContainsKey(path) != true)
            {
                details.Add(new("", "", "", path, null, "anonymous-container"));
                continue;
            }
            string logical = (aliases?.GetValueOrDefault(path) ?? path).Replace('\\', '/');
            string key = Key(logical);
            Register(key, logical, path, i);
            string stem = Path.GetFileName(key);
            if (stem != key) Register(stem, logical, path, i);
        }
        foreach (var (key, index) in preferred)
            if (paths[key] == null && index != null) paths[key] = index;

        // Include each declared reference even when two rows disagree. Neither may establish a match.
        var referenced = new HashSet<(int, string)>();
        int unknown = 0, invalid = 0, multi = 0, remaining = 1_048_576;
        foreach (var row in table.Rows)
        {
            token.ThrowIfCancellationRequested();
            if (row.Tag.Length == 0)
            {
                unknown++;
                details.Add(new("", row.BaseFile, "", "", null, "unknown-diff-format"));
            }
            if (paths.TryGetValue(Key(row.BaseFile), out var match) && match is int i)
                foreach (string layer in row.LayerNames) referenced.Add((i, layer.ToUpperInvariant()));
        }
        int hits = 0, missingContainers = 0, missingLayers = 0, unmapped = 0, ambiguous = 0, extras = 0;
        int multiContainer = 0;
        foreach (var tag in tags.Keys.Union(table.Unique.Keys, Names))
        {
            token.ThrowIfCancellationRequested();
            bool inList = tags.TryGetValue(tag, out string? thumbnail);
            string path = "", file = "";
            string[] names = [];
            PimgPlan? plan = null;
            string status;
            if (!table.Unique.TryGetValue(tag, out var entry))
            {
                status = "unmapped-tag"; unmapped++;
            }
            else if (table.Conflicts.Contains(tag))
            {
                status = "ambiguous-diff-entry"; ambiguous++;
            }
            else
            {
                file = entry.BaseFile;
                names = entry.LayerNames;
                if (entry.Error != null)
                {
                    status = entry.Error; unknown++;
                }
                else if (file.Contains('|'))
                {
                    // A cross-container expression cannot be interpreted as one filename.
                    status = "unsupported-multi-container"; multiContainer++;
                }
                else if (!paths.TryGetValue(Key(file), out int? match))
                {
                    status = "mapped-missing-container"; missingContainers++;
                }
                else if (names.Any(name => name.Contains('|')))
                {
                    status = "mapped-missing-layer"; missingLayers++;
                }
                else if (match is not int index)
                {
                    status = "ambiguous-container"; ambiguous++;
                }
                else
                {
                    var source = containers[index];
                    path = source.RelativePath;
                    try
                    {
                        plan = source.Container.ResolveStack(tag, names);
                        status = "mapped-matched"; hits++;
                        if (plan.Stack.Length > 1) multi++;
                    }
                    catch (InvalidDataException ex) when (ex.Message == "missing-layer")
                    {
                        status = "mapped-missing-layer"; missingLayers++;
                    }
                    catch (InvalidDataException ex) when (ex.Message is "ambiguous-layer" or "conflicting-layer-stack")
                    {
                        status = ex.Message; ambiguous++;
                    }
                    catch (InvalidDataException ex)
                    {
                        status = ex.Message; invalid++;
                    }
                }
            }
            if ((remaining -= plan?.Stack.Length ?? 0) < 0) throw new InvalidDataException("catalog-too-large");
            details.Add(new(tag, file, names.LastOrDefault() ?? "", path, plan?.Target.LayerId,
                status, inList, thumbnail ?? "")
            {
                LayerNames = names, LayerIds = plan?.Stack.Select(l => l.LayerId).ToArray() ?? [], Plan = plan
            });
        }
        if (diffMap != null)
            for (int i = 0; i < containers.Count; i++)
            {
                token.ThrowIfCancellationRequested();
                var (path, anonymous, container) = containers[i];
                if (anonymous && aliases?.ContainsKey(path) != true) continue;
                foreach (var layer in container.Layers)
                    if (!layer.IsFolder && layer.DiffId != null && !referenced.Contains((i, layer.Name.ToUpperInvariant())))
                    {
                        details.Add(new("", "", layer.Name, path, layer.LayerId, "container-extra-diff"));
                        extras++;
                    }
            }

        return new(new(tags.Count, table.Unique.Count, hits, missingContainers, missingLayers, unmapped, ambiguous, extras,
            list.Encoding, diff.Encoding) { UnknownEntries = unknown, InvalidStacks = invalid, MatchedStacks = multi,
                UnsupportedMultiContainerCount = multiContainer },
            details.ToArray(), table.Describe(), table.Rows.ToArray());
    }
}
