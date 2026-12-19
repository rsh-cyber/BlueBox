using System.Globalization;
using System.Text;
using System.Text.Json;

namespace BlueBox.Core;

public enum KirikiriStandEncoding { Auto, ShiftJis, Utf8, Utf16Le }

public sealed record KirikiriStandGroup(string GroupId, string Name, string ParentGroupId = "0");

public sealed record KirikiriStandLayer(string Name, string LayerId, string GroupId, string GroupName,
    int Left, int Top, int Width, int Height, int Opacity, bool Visible, string? ImagePath, string? AssetId,
    int? ZOrder = null, string? GroupPath = null);

public sealed record KirikiriStandSet(string CharacterName, string TablePath, KirikiriStandEncoding Encoding,
    IReadOnlyList<KirikiriStandLayer> Layers, IReadOnlyList<KirikiriStandGroup> Groups,
    string? CharacterDisplayName = null, KirikiriStandInfo? StandInfo = null, int? CanvasWidth = null, int? CanvasHeight = null)
{
    public string DisplayName => string.IsNullOrWhiteSpace(CharacterDisplayName) ||
        string.Equals(CharacterDisplayName, CharacterName, StringComparison.OrdinalIgnoreCase)
        ? CharacterName : CharacterDisplayName + " · " + CharacterName;
}

public static class KirikiriStandParser
{
    private const int MaxTableBytes = 4 * 1024 * 1024;
    private const string RootGroupId = "0";
    private const string RootGroupName = "未分组 / 根图层";

    private static readonly Encoding StrictUtf8 = new UTF8Encoding(false, throwOnInvalidBytes: true);
    private static readonly Encoding StrictUtf16Le = new UnicodeEncoding(false, false, throwOnInvalidBytes: true);
    private static readonly JsonDocumentOptions JsonOptions = new()
    {
        AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip, MaxDepth = KirikiriStandLiteralReader.MaxDepth
    };
    private static readonly HashSet<string> ExcludedDirectories = new(StringComparer.OrdinalIgnoreCase) { "整理结果", "诊断", "文本" };

    public static KirikiriStandSet Parse(string path, KirikiriStandEncoding encoding = KirikiriStandEncoding.Auto,
        ProjectSession? project = null, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        try { path = AgentPaths.Input(path, directory: false); }
        catch (ArgumentException ex) { throw new InvalidDataException("无法打开立绘坐标表：" + ex.Message, ex); }

        string? root = null;
        KirikiriStandImages images = new();
        AssetRecord? tableAsset = null;
        if (project != null)
        {
            root = AgentPaths.Input(project.Root, directory: true);
            if (KirikiriStandImages.ProjectPath(root, path) == null)
                throw new InvalidDataException("立绘坐标表路径超出当前项目。");
            images = new(project, root, token);
            tableAsset = project.Assets.FirstOrDefault(asset => KirikiriStandImages.PathComparer.Equals(
                KirikiriStandImages.ProjectPath(root, asset.RawPath), path));
        }
        return ParseTable(path, encoding, images, new KirikiriStandCompanions(root), tableAsset, token);
    }

    public static IReadOnlyList<KirikiriStandSet> DiscoverInProject(ProjectSession project, CancellationToken token = default) =>
        Discover(project, token, hostOnly: false);

    internal static IReadOnlyList<KirikiriStandSet> Discover(ProjectSession project, CancellationToken token,
        bool hostOnly, string? tableId = null)
    {
        ArgumentNullException.ThrowIfNull(project);
        token.ThrowIfCancellationRequested();
        string root;
        try { root = AgentPaths.Input(project.Root, directory: true); }
        catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException) { return []; }

        var images = new KirikiriStandImages(project, root, token);
        var companions = new KirikiriStandCompanions(root);
        var entries = new List<KirikiriStandSet>();
        var visited = new HashSet<string>(KirikiriStandImages.PathComparer);
        foreach (var asset in project.Assets)
        {
            token.ThrowIfCancellationRequested();
            if (hostOnly && (asset.ExternalMediaFormat != "pbd" || asset.KirikiriStandMemberName == null ||
                asset.SourceBinding is not { Kind: "member", SourceSha256.Length: 64 } ||
                tableId != null && tableId != asset.Id)) continue;
            if (asset.ExternalMediaFormat != "pbd" && Path.GetExtension(asset.RawPath).ToLowerInvariant() is not (".txt" or ".json" or ".pbd") ||
                KirikiriStandImages.ProjectPath(root, asset.RawPath) is not { } path ||
                Path.GetRelativePath(root, Path.GetDirectoryName(path)!).Split(Path.DirectorySeparatorChar).Any(ExcludedDirectories.Contains)) continue;

            try
            {
                path = AgentPaths.Input(asset.RawPath, directory: false);
                if (!visited.Add(path)) continue;
                var entry = ParseTable(path, KirikiriStandEncoding.Auto, images, companions, asset, token, hostOnly);
                if (entry.Layers.Any(layer => layer.ImagePath != null)) entries.Add(entry);
            }
            catch (Exception ex) when (ex is ArgumentException or IOException or InvalidDataException or UnauthorizedAccessException)
            {
                // Most text assets are unrelated to portraits, and an individual unavailable asset must not end discovery.
            }
        }
        return entries.OrderBy(entry => entry.CharacterDisplayName ?? entry.CharacterName, StringComparer.OrdinalIgnoreCase)
            .ThenBy(entry => entry.CharacterName, StringComparer.OrdinalIgnoreCase)
            .ThenBy(entry => entry.TablePath, KirikiriStandImages.PathComparer).ToArray();
    }

    private static KirikiriStandSet ParseTable(string path, KirikiriStandEncoding encoding, KirikiriStandImages images,
        KirikiriStandCompanions companions, AssetRecord? tableAsset, CancellationToken token, bool hostOnly = false)
    {
        string extension = Path.GetExtension(path).ToLowerInvariant();
        bool binary = extension == ".pbd" || tableAsset?.ExternalMediaFormat == "pbd";
        string characterName = Path.GetFileNameWithoutExtension(path);
        KirikiriStandEncoding actualEncoding = KirikiriStandEncoding.Auto;
        StandTable table;
        if (binary)
        {
            var bytes = ReadTableBytes(path, KirikiriPbdReader.MaxInputBytes, token);
            if (tableAsset?.ExternalMediaFormat == "pbd" &&
                !StringComparer.OrdinalIgnoreCase.Equals(Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes)), tableAsset.Sha256))
                throw new InvalidDataException("PBD 立绘表指纹已变化。");
            var root = KirikiriPbdReader.Read(bytes, token);
            table = ReadBinaryRows(root, token);
            if (tableAsset?.ExternalMediaFormat == "pbd")
            {
                characterName = Path.GetFileNameWithoutExtension(tableAsset.KirikiriStandMemberName ?? tableAsset.Name);
                var header = root is List<object?> { Count: > 0 } items ? items[0] : root;
                if (header is Dictionary<string, object?> fields && fields.GetValueOrDefault("table_name") is string name &&
                    Xp3HxNameResolver.IsSafePath(name) && !name.Contains('/') && !name.Contains('\\'))
                    characterName = name.EndsWith(".pbd", StringComparison.OrdinalIgnoreCase) ? name[..^4] : name;
                if (string.IsNullOrWhiteSpace(characterName))
                    throw new InvalidDataException("匿名 PBD 缺少明确的立绘表名。");
            }
        }
        else
        {
            if (extension is not (".txt" or ".json"))
                throw new InvalidDataException("立绘坐标表须为 .pbd、.txt 或 .json 文件。");
            var (text, detectedEncoding) = ReadText(path, encoding, token);
            actualEncoding = detectedEncoding;
            if (text.Contains('\0')) throw new InvalidDataException("立绘坐标表含无效字符，请检查文件编码。");
            table = extension == ".txt" ? new(ReadTabularRows(text, token)) : ReadJsonRows(text, token);
        }
        var rows = table.Rows;
        if (!rows.Any(row => row.Type == 0)) throw new InvalidDataException("未找到有效的立绘图层坐标。");

        var groups = new Dictionary<string, KirikiriStandGroup>(StringComparer.Ordinal);
        if (rows.Any(row => row.Type == 0 && row.GroupId == RootGroupId))
            groups.Add(RootGroupId, new(RootGroupId, RootGroupName));
        foreach (var row in rows)
        {
            if (row.Type == 2 && row.Id != RootGroupId)
                groups.TryAdd(row.Id, new(row.Id, row.Name, row.GroupId));
        }

        var layers = new List<KirikiriStandLayer>();
        var groupPaths = new Dictionary<string, string>(StringComparer.Ordinal);
        for (int index = 0; index < rows.Count; index++)
        {
            token.ThrowIfCancellationRequested();
            var row = rows[index];
            if (row.Type != 0) continue;
            if (!groups.TryGetValue(row.GroupId, out var group))
            {
                group = new(row.GroupId, "分组 " + row.GroupId);
                groups.Add(group.GroupId, group);
            }
            if (!groupPaths.TryGetValue(group.GroupId, out string? groupPath))
                groupPaths.Add(group.GroupId, groupPath = GroupPath(group, groups));
            var (imagePath, assetId) = images.Find(path, tableAsset, characterName + "_" + row.Id, token);
            layers.Add(new(row.Name, row.Id, group.GroupId, group.Name, row.Left, row.Top, row.Width, row.Height,
                row.Opacity, row.Visible, imagePath, assetId, table.TopToBottom ? rows.Count - index : null, groupPath));
        }
        string? logicalFolder = binary && tableAsset != null ? Path.GetFileName(Path.GetDirectoryName(tableAsset.Name)) : null;
        var set = new KirikiriStandSet(characterName, path, actualEncoding, layers.ToArray(), groups.Values.ToArray(),
            KirikiriStandCompanions.FriendlyFolder(logicalFolder), CanvasWidth: table.CanvasWidth, CanvasHeight: table.CanvasHeight);
        // Host recipes use the verified PBD only. Loose info files may still help manual editing.
        return hostOnly ? set : companions.Enrich(set, token);
    }

    private static string GroupPath(KirikiriStandGroup group, Dictionary<string, KirikiriStandGroup> groups)
    {
        var names = new List<string> { group.Name };
        var current = group;
        int length = group.Name.Length;
        var seen = new HashSet<string>(StringComparer.Ordinal) { group.GroupId };
        while (current.ParentGroupId != RootGroupId && groups.TryGetValue(current.ParentGroupId, out var parent))
        {
            length += parent.Name.Length + 1;
            if (length > 4096 || names.Count == 64 || !seen.Add(parent.GroupId)) return group.Name;
            names.Add(parent.Name);
            current = parent;
        }
        names.Reverse();
        return string.Join('/', names);
    }

    private static byte[] ReadTableBytes(string path, int maximum, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        long length = input.Length;
        if (length <= 0 || length > maximum)
            throw new InvalidDataException($"立绘坐标表须为非空文件且不超过 {maximum / (1024 * 1024)} MB。");
        var bytes = new byte[(int)length];
        input.ReadExactly(bytes);
        token.ThrowIfCancellationRequested();
        return bytes;
    }

    private static (string Text, KirikiriStandEncoding Encoding) ReadText(string path, KirikiriStandEncoding requested,
        CancellationToken token)
    {
        var bytes = ReadTableBytes(path, MaxTableBytes, token);
        if (KirikiriTextStream.IsEncoded(bytes))
        {
            try { return (KirikiriTextStream.Decode(bytes, MaxTableBytes, out _), KirikiriStandEncoding.Utf16Le); }
            catch (DecoderFallbackException ex) { throw new InvalidDataException("立绘 TextStream 包含无效的 UTF-16。", ex); }
        }
        ReadOnlySpan<byte> payload = bytes;
        var detected = KirikiriStandEncoding.Auto;
        if (payload.StartsWith(new byte[] { 0xef, 0xbb, 0xbf }))
        {
            detected = KirikiriStandEncoding.Utf8;
            payload = payload[3..];
        }
        else if (payload.StartsWith(new byte[] { 0xff, 0xfe }))
        {
            detected = KirikiriStandEncoding.Utf16Le;
            payload = payload[2..];
        }

        var encoding = requested == KirikiriStandEncoding.Auto ? detected : requested;
        try
        {
            if (encoding == KirikiriStandEncoding.Auto)
            {
                if (LooksLikeUtf16Le(payload, token)) encoding = KirikiriStandEncoding.Utf16Le;
                else
                {
                    try { return (StrictUtf8.GetString(payload), KirikiriStandEncoding.Utf8); }
                    catch (DecoderFallbackException) { encoding = KirikiriStandEncoding.ShiftJis; }
                }
            }

            Encoding decoder = encoding switch
            {
                KirikiriStandEncoding.Utf8 => StrictUtf8,
                KirikiriStandEncoding.Utf16Le => StrictUtf16Le,
                KirikiriStandEncoding.ShiftJis => DataJson.Japanese,
                _ => throw new ArgumentOutOfRangeException(nameof(requested))
            };
            return (decoder.GetString(payload), encoding);
        }
        catch (DecoderFallbackException ex) { throw new InvalidDataException("无法按所选编码读取立绘坐标表。", ex); }
    }

    private static bool LooksLikeUtf16Le(ReadOnlySpan<byte> data, CancellationToken token)
    {
        if (data.Length % 2 != 0) return false;
        int wideAscii = 0, reversedAscii = 0;
        for (int offset = 0; offset < data.Length; offset += 2)
        {
            if ((offset & 0xffff) == 0) token.ThrowIfCancellationRequested();
            if (data[offset + 1] == 0 && data[offset] is > 0 and < 128) wideAscii++;
            if (data[offset] == 0 && data[offset + 1] is > 0 and < 128) reversedAscii++;
        }
        return wideAscii >= 4 && wideAscii > reversedAscii * 3;
    }

    private static List<StandRow> ReadTabularRows(string text, CancellationToken token)
    {
        string[] fieldNames = ["layer_type", "name", "left", "top", "width", "height", "type", "opacity", "visible", "layer_id", "group_layer_id"];
        var columns = ColumnMap(fieldNames);
        var rows = new List<StandRow>();
        using var lines = new StringReader(text);
        while (lines.ReadLine() is { } line)
        {
            token.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(line)) continue;
            string content = line.TrimStart(' ');
            bool comment = content.StartsWith('#');
            if (comment) content = content[1..].TrimStart(' ', '\t');
            if (!content.Contains('\t')) continue;
            string[] fields = content.Split('\t');
            if (fields.Any(field => field.Trim().Equals("layer_type", StringComparison.OrdinalIgnoreCase)))
            {
                var header = ColumnMap(fields);
                if (header.ContainsKey("layer_id") && header.ContainsKey("name"))
                {
                    columns = header;
                    continue;
                }
            }
            if (comment) continue;
            if (MakeRow(Field, RootGroupId) is { } row) rows.Add(row);

            string? Field(string key) => columns.TryGetValue(key, out int index) && index < fields.Length ? fields[index] : null;
        }
        return rows;
    }

    private static Dictionary<string, int> ColumnMap(string[] fields)
    {
        var columns = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < fields.Length; i++) columns.TryAdd(fields[i].Trim(), i);
        return columns;
    }

    private static StandTable ReadJsonRows(string text, CancellationToken token)
    {
        var rows = new List<StandRow>();
        using var document = ReadJson(text, token);
        try
        {
            var root = document.RootElement;
            JsonElement header = root.ValueKind == JsonValueKind.Array && root.GetArrayLength() > 0 ? root[0] : root;
            var canvas = header.ValueKind == JsonValueKind.Object ? ReadCanvas(key => JsonField(header, key)) : null;
            AddRows(root, RootGroupId);
            return new(rows, canvas?.Width, canvas?.Height, canvas != null && root.ValueKind == JsonValueKind.Array);
        }
        catch (InvalidOperationException ex) { throw new InvalidDataException("立绘 JSON 包含损坏的字符串。", ex); }

        void AddRows(JsonElement current, string inheritedGroup)
        {
            token.ThrowIfCancellationRequested();
            if (current.ValueKind == JsonValueKind.Object)
            {
                string group = inheritedGroup;
                if (current.TryGetProperty("layer_type", out _) && MakeRow(key => JsonField(current, key), inheritedGroup) is { } row)
                {
                    rows.Add(row);
                    if (row.Type == 2 && row.Id != RootGroupId) group = row.Id;
                }
                foreach (var property in current.EnumerateObject()) AddRows(property.Value, group);
            }
            else if (current.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in current.EnumerateArray()) AddRows(item, inheritedGroup);
            }
        }
    }

    internal static bool HasLayers(object? root, CancellationToken token)
    {
        try { return ReadBinaryRows(root, token).Rows.Any(row => row.Type == 0); }
        catch (InvalidDataException) { return false; }
    }

    private static StandTable ReadBinaryRows(object? root, CancellationToken token)
    {
        object? header = root is List<object?> { Count: > 0 } sequence ? sequence[0] : root;
        var canvas = header is Dictionary<string, object?> properties ? ReadCanvas(key => BinaryField(properties, key)) : null;
        if (canvas == null && header is Dictionary<string, object?> envelope &&
            envelope.GetValueOrDefault("canvas") is Dictionary<string, object?> headerFields)
            canvas = ReadCanvas(key => BinaryField(headerFields, key));

        var rows = new List<StandRow>();
        var ids = new HashSet<string>(StringComparer.Ordinal);
        AddRows(root, RootGroupId);
        return new(rows, canvas?.Width, canvas?.Height, TopToBottom: true);

        void AddRows(object? value, string inheritedGroup)
        {
            token.ThrowIfCancellationRequested();
            if (value is List<object?> list)
            {
                foreach (var element in list) AddRows(element, inheritedGroup);
            }
            else if (value is Dictionary<string, object?> fields)
            {
                string group = inheritedGroup;
                if (fields.ContainsKey("layer_type") && MakeRow(key => BinaryField(fields, key), inheritedGroup) is { } row)
                {
                    if (!ids.Add(row.Id)) throw new InvalidDataException("PBD 立绘坐标表包含重复的图层 ID。");
                    rows.Add(row);
                    if (row.Type == 2 && row.Id != RootGroupId) group = row.Id;
                }
                foreach (var child in fields.Values) AddRows(child, group);
            }
        }
    }

    private static (int Width, int Height)? ReadCanvas(Func<string, string?> field) =>
        field("layer_type") == null && TryNumber(field("width"), out int width) && width > 0 &&
        TryNumber(field("height"), out int height) && height > 0 ? (width, height) : null;

    private static string? BinaryField(Dictionary<string, object?> data, string key) => data.GetValueOrDefault(key) switch
    {
        string value => value,
        long value => value.ToString(CultureInfo.InvariantCulture),
        double value => value.ToString("R", CultureInfo.InvariantCulture),
        _ => null
    };

    private static JsonDocument ReadJson(string text, CancellationToken token)
    {
        try { return JsonDocument.Parse(text, JsonOptions); }
        catch (JsonException)
        {
            try { return KirikiriStandLiteralReader.Parse(text, token); }
            catch (JsonException ex) { throw new InvalidDataException("立绘 JSON 须为对象或数组形式的静态数据。", ex); }
        }
    }

    private static string? JsonField(JsonElement element, string key)
    {
        if (!element.TryGetProperty(key, out var field)) return null;
        return field.ValueKind switch
        {
            JsonValueKind.String => field.GetString(),
            JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False => field.GetRawText(),
            _ => null
        };
    }

    private static StandRow? MakeRow(Func<string, string?> field, string inheritedGroup)
    {
        if (!TryNumber(field("layer_type"), out int type) || type is not (0 or 2) || field("layer_id")?.Trim() is not { Length: > 0 } id)
            return null;

        string name = field("name")?.Trim() is { Length: > 0 } label ? label : id;
        string groupId = field("group_layer_id")?.Trim() is { Length: > 0 } group ? group : inheritedGroup;
        if (!TryCoordinate(field("left"), out int left) || !TryCoordinate(field("top"), out int top)) return null;
        int width = TryNumber(field("width"), out int w) ? Math.Max(0, w) : 0;
        int height = TryNumber(field("height"), out int h) ? Math.Max(0, h) : 0;
        int opacity = TryNumber(field("opacity"), out int alpha) ? Math.Clamp(alpha, 0, 255) : 255;
        string? visibility = field("visible")?.Trim();
        bool visible = !string.Equals(visibility, "false", StringComparison.OrdinalIgnoreCase) && visibility != "0";
        return new(type, name, id, groupId, left, top, width, height, opacity, visible);
    }

    private static bool TryCoordinate(string? value, out int number)
    {
        if (!string.IsNullOrWhiteSpace(value)) return TryNumber(value, out number);
        number = 0;
        return true;
    }

    private static bool TryNumber(string? value, out int number) => int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out number);

    private sealed record StandRow(int Type, string Name, string Id, string GroupId, int Left, int Top, int Width, int Height,
        int Opacity, bool Visible);

    private sealed record StandTable(List<StandRow> Rows, int? CanvasWidth = null, int? CanvasHeight = null, bool TopToBottom = false);
}
