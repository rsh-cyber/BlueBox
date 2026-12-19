using System.Buffers;
using System.Text;
using System.Text.Json;

namespace BlueBox.Core;

internal static class PgmmFormats
{
    internal const string ProjectTag = "PGMM/PROJECT";
    internal const string ImageTag = "PGMM/ENC/IMAGE";
    internal const string AudioTag = "PGMM/ENC/AUDIO";
    internal const string ScriptTag = "PGMM/ENC/TEXT";
    internal const string BinaryTag = "PGMM/ENC/BIN";
    private const int MaximumManifestBytes = 32 * 1024 * 1024;
    private const int MaximumScriptBytes = 16 * 1024 * 1024;
    private const int MaximumNodes = 200_000;
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);
    private static readonly (string Name, string Tag)[] Lists =
    [
        ("imageList", ImageTag), ("bgmList", AudioTag), ("seList", AudioTag),
        ("voiceList", AudioTag), ("pluginList", ScriptTag)
    ];

    private sealed record Reference(string Name, string Tag, string List);

    internal static string? Candidate(ScanInventory scan, ScanFile file, byte[] head)
    {
        if (WrapperTag(file.Extension) is { } tag && LooksEncrypted(head)) return tag;
        return ProjectRoot(file.Path) is { } root && scan.Inside(root) && LooksJson(head) ? ProjectTag : null;
    }

    internal static int Inspect(Stream input, string path, string tag, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (tag != ProjectTag) throw WrapperError(input, path, tag, probing: true);
        if (ProjectRoot(path) == null) return 0;
        return ParseManifest(input, token)?.Count + 1 ?? 0;
    }

    internal static IEnumerable<ResourceSlice> Read(string path, string tag, CancellationToken token,
        Action<string, string, string>? reject, string? root = null)
    {
        token.ThrowIfCancellationRequested();
        using var input = File.OpenRead(path);
        if (tag != ProjectTag) throw WrapperError(input, path, tag);
        string projectRoot = ProjectRoot(path) ?? throw new InvalidDataException("PGMM 项目清单应位于 data/project.json。");
        _ = SafeFiles.CheckProjectPath(root ?? projectRoot, path);
        var references = ParseManifest(input, token) ?? throw new InvalidDataException("JSON 不符合 PGMM 项目布局。");
        const string manifest = "data/project.json";
        yield return new(path, manifest, 0, input.Length, Decoder: ProjectTag)
        {
            ArchiveLayout = "PGMM clear project manifest",
            Role = "script"
        };
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { manifest };
        foreach (var reference in references)
        {
            token.ThrowIfCancellationRequested();
            string name = reference.Name;
            ResourceSlice? member = null;
            try
            {
                if (name.Length == 0) throw new InvalidDataException($"PGMM {reference.List} 资源路径缺失。");
                name = CatalogArchives.SafeName(name);
                string file = SafeFiles.CheckProjectPath(projectRoot, SafeFiles.Child(projectRoot, name));
                if (name.Equals(manifest, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("PGMM 资源引用指向清单自身。");
                if (WrapperTag(Path.GetExtension(name).ToLowerInvariant()) != reference.Tag)
                    throw new InvalidDataException($"PGMM {reference.List} 的资源类型与扩展名不符。");
                if (seen.Contains(name)) continue;
                using var resource = File.OpenRead(file);
                if (resource.Length == 0) throw new InvalidDataException("PGMM 资源为空或截断。");
                byte[] first = new byte[(int)Math.Min(32, resource.Length)];
                resource.ReadExactly(first);
                if (LooksEncrypted(first)) throw WrapperError(resource, file, reference.Tag);
                if (reference.Tag == ScriptTag)
                {
                    VerifyScript(resource, token);
                }
                else
                {
                    string? actual = ProjectAssetMedia.Extension(resource, 0, resource.Length, token, verifyPayloads: true);
                    string expected = Path.GetExtension(name).ToLowerInvariant();
                    if (expected == ".jpeg") expected = ".jpg";
                    if (expected == ".tga" && actual == null)
                    {
                        TargaImage.Inspect(first, resource.Length);
                        actual = ".tga";
                    }
                    if (actual != expected) throw new InvalidDataException($"PGMM {reference.List} 的载荷类型与扩展名不符。");
                }
                seen.Add(name);
                member = new(path, name, 0, resource.Length, Decoder: ProjectTag)
                {
                    Regions = [new SourceRegion(file, 0, resource.Length)],
                    ArchiveLayout = $"PGMM clear project {reference.List}",
                    Role = reference.Tag == ScriptTag ? "script" : ""
                };
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException)
            {
                reject?.Invoke(path, name.Length > 0 ? name : reference.List, ex.Message);
            }
            if (member != null) yield return member;
        }
    }

    private static List<Reference>? ParseManifest(Stream input, CancellationToken token)
    {
        if (input.Length > MaximumManifestBytes) throw new InvalidDataException("PGMM 项目清单超过读取上限。");
        input.Position = 0;
        byte[] bytes = new byte[(int)input.Length];
        for (int offset = 0; offset < bytes.Length;)
        {
            token.ThrowIfCancellationRequested();
            int length = Math.Min(128 * 1024, bytes.Length - offset);
            input.ReadExactly(bytes.AsSpan(offset, length));
            offset += length;
        }

        ReadOnlyMemory<byte> json = bytes;
        if (json.Span.StartsWith(new byte[] { 0xef, 0xbb, 0xbf })) json = json[3..];
        using var document = OpenManifest(json);
        if (document == null) return null;
        var project = document.RootElement;
        if (!Has(project, "gameInformation", JsonValueKind.Object) || !Has(project, "sceneList", JsonValueKind.Array) ||
            !Has(project, "objectList", JsonValueKind.Array) || Lists.Any(list => !Has(project, list.Name, JsonValueKind.Array)))
            return null;
        var found = new List<Reference>();
        int nodes = 0;
        foreach (var (list, tag) in Lists)
            Add(project.GetProperty(list), list, tag);
        return found;

        void Add(JsonElement array, string list, string tag)
        {
            foreach (var row in array.EnumerateArray())
            {
                token.ThrowIfCancellationRequested();
                if (++nodes > MaximumNodes) throw new InvalidDataException("PGMM 项目清单条目数量超过上限。");
                if (Has(row, "folder", JsonValueKind.True))
                {
                    if (Has(row, "children", JsonValueKind.Array)) Add(row.GetProperty("children"), list, tag);
                }
                else
                {
                    string name = Has(row, "folder", JsonValueKind.False) && Has(row, "filename", JsonValueKind.String) ?
                        row.GetProperty("filename").GetString()! : "";
                    found.Add(new(name, tag, list));
                }
            }
        }
    }

    private static JsonDocument? OpenManifest(ReadOnlyMemory<byte> json)
    {
        try { return JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 64 }); }
        catch (JsonException)
        {
            if (json.Span.IndexOf("\"gameInformation\""u8) >= 0 && json.Span.IndexOf("\"imageList\""u8) >= 0)
                throw new InvalidDataException("PGMM 项目清单 JSON 结构损坏或截断。");
            return null;
        }
    }

    private static bool Has(JsonElement value, string property, JsonValueKind kind) =>
        value.ValueKind == JsonValueKind.Object && value.TryGetProperty(property, out var member) && member.ValueKind == kind;

    private static Exception WrapperError(Stream input, string path, string tag, bool probing = false)
    {
        input.Position = 0;
        Span<byte> header = stackalloc byte[32];
        int read = input.ReadAtLeast(header, header.Length, false);
        if (WrapperTag(Path.GetExtension(path).ToLowerInvariant()) != tag || !LooksEncrypted(header[..read]))
            return new InvalidDataException($"PGMM {tag} 的封装标记或资源类型不符。");
        if (input.Length < 20 || (input.Length - 4) % 16 != 0)
            return new InvalidDataException($"PGMM {tag} 加密封装截断，载荷长度不是完整的 16 字节块。");
        string issue = $"{tag} 载荷已加密，无法读取。可使用项目的未加密资源。";
        return probing ? new NotSupportedException(issue) : new InvalidDataException(issue);
    }

    private static bool LooksEncrypted(ReadOnlySpan<byte> data)
    {
        if (data.Length < 4 || !data.StartsWith("enc"u8)) return false;
        // A text prefix such as "encounter" by itself is insufficient evidence of a binary wrapper.
        ReadOnlySpan<byte> tail = data[3..Math.Min(data.Length, 32)];
        foreach (byte value in tail)
            if (value < 32 && value is not (9 or 10 or 13) || value == 127)
                return true;
        while (!tail.IsEmpty)
        {
            var status = Rune.DecodeFromUtf8(tail, out _, out int consumed);
            if (status != OperationStatus.Done) return status == OperationStatus.InvalidData;
            tail = tail[consumed..];
        }
        return false;
    }

    private static bool LooksJson(ReadOnlySpan<byte> data)
    {
        if (data.StartsWith(new byte[] { 0xef, 0xbb, 0xbf })) data = data[3..];
        foreach (byte value in data)
            if (value is not (9 or 10 or 13 or 32)) return value == '{';
        return false;
    }

    private static void VerifyScript(Stream input, CancellationToken token)
    {
        if (input.Length > MaximumScriptBytes) throw new InvalidDataException("PGMM 脚本超过文本验证上限。");
        input.Position = 0;
        using var text = new StreamReader(input, StrictUtf8, detectEncodingFromByteOrderMarks: false, leaveOpen: true);
        Span<char> characters = stackalloc char[1024];
        int count;
        while ((count = text.Read(characters)) != 0)
        {
            token.ThrowIfCancellationRequested();
            foreach (char value in characters[..count])
                if (char.IsControl(value) && value is not ('\t' or '\r' or '\n'))
                    throw new InvalidDataException("PGMM 脚本的载荷类型不是可读文本。");
        }
    }

    private static string? ProjectRoot(string path)
    {
        if (!Path.GetFileName(path).Equals("project.json", StringComparison.OrdinalIgnoreCase)) return null;
        var data = new FileInfo(path).Directory;
        return data?.Name.Equals("data", StringComparison.OrdinalIgnoreCase) == true ? data.Parent?.FullName : null;
    }

    private static string? WrapperTag(string extension) => extension switch
    {
        ".png" or ".gif" or ".jpg" or ".jpeg" or ".bmp" or ".tga" or ".webp" => ImageTag,
        ".ogg" or ".wav" or ".mp3" => AudioTag,
        ".txt" or ".json" or ".xml" or ".lua" or ".js" or ".csv" => ScriptTag,
        ".dat" or ".bin" or ".exe" or ".dll" or ".ttf" or ".otf" or ".woff" => BinaryTag,
        _ => null
    };
}
