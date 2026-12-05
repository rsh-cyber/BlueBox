using System.Globalization;
using System.Text.Json;

namespace BlueBox.Core;

internal static class RpgMakerFiles
{
    private static readonly StringComparer Names = StaticScenarioFiles.Names;
    private static readonly string[] DataExtensions = [".json", ".rxdata", ".rvdata", ".rvdata2"];

    internal static bool IsDataMember(string member)
    {
        ReadOnlySpan<char> path = member;
        if (path.StartsWith("www/", StringComparison.OrdinalIgnoreCase))
        {
            if (!path.EndsWith(".json", StringComparison.OrdinalIgnoreCase)) return false;
            path = path[4..];
        }
        if (!path.StartsWith("data/", StringComparison.OrdinalIgnoreCase) || path[5..].Contains('/')) return false;
        var extension = Path.GetExtension(path);
        if (!IsDataExtension(extension)) return false;
        var name = path[5..^extension.Length];
        return name.Equals("System", StringComparison.OrdinalIgnoreCase) ||
            name.Equals("MapInfos", StringComparison.OrdinalIgnoreCase) ||
            name.Equals("CommonEvents", StringComparison.OrdinalIgnoreCase) || IsMap(name);
    }

    private static bool IsDataExtension(ReadOnlySpan<char> extension)
    {
        foreach (string allowed in DataExtensions)
            if (extension.Equals(allowed, StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    private static bool IsMap(ReadOnlySpan<char> name) =>
        name.Length is >= 6 and <= 13 && name.StartsWith("Map", StringComparison.OrdinalIgnoreCase) &&
        (name.Length == 6 || name[3] != '0') &&
        !name[3..].ContainsAnyExceptInRange('0', '9') &&
        int.TryParse(name[3..], NumberStyles.None, CultureInfo.InvariantCulture, out int id) && id > 0;

    internal static void Register(ScanInventory scan)
    {
        foreach (var directory in scan.Files.Where(file => file.Name.StartsWith("System.", StringComparison.OrdinalIgnoreCase) &&
                     Names.Equals(Path.GetFileName(file.Directory), "Data") && DataExtensions.Contains(file.Extension))
                     .GroupBy(file => file.Directory, Names))
        {
            scan.Token.ThrowIfCancellationRequested();
            string root = scan.RootFor(directory.Key);
            if (new DirectoryInfo(directory.Key).Parent is not { } content || !scan.Inside(content.FullName))
                continue;
            if (ScanInventory.Same(root, directory.Key)) root = content.FullName;
            var files = scan.DirectFiles(directory.Key).ToLookup(file => file.Name, Names);
            foreach (var system in directory)
            {
                string ext = system.Extension;
                var infos = files["MapInfos" + ext].Take(2).ToArray();
                if (!Names.Equals(system.Name, "System" + ext) || infos is not [var maps] ||
                    files[system.Name].Take(2).Count() != 1 ||
                    !scan.DirectFiles(directory.Key).Any(file => file.Extension == ext &&
                        IsMap(Path.GetFileNameWithoutExtension(file.Name)))) continue;

                bool json = ext == ".json";
                bool webRoot = json && Names.Equals(content.Name, "www") &&
                    content.Parent is { } install && scan.Inside(install.FullName);
                string owner = webRoot ? content.Parent!.FullName : content.FullName;
                if (!ScanInventory.Same(root, content.FullName) && !ScanInventory.Same(root, owner)) continue;
                if (webRoot && scan.DirectFiles(content.FullName).Any(file => file.Extension == ".exe")) continue;
                if (!(json ? JsonHeaders(scan, system, maps) : MarshalHeaders(scan, system, maps))) continue;

                if (webRoot) scan.AddContentRoot(content.FullName, owner);
                scan.Findings.Add(new()
                {
                    File = system, EngineId = "rgss", Role = "script", Strong = true,
                    Format = json ? "RPG Maker JSON" : "RPG Maker Marshal",
                    Description = json ? "System、MapInfos 与同级地图入口" : "Ruby Marshal 4.8 的 RPG::System、地图索引与入口",
                });
            }
        }
    }

    private static bool MarshalHeaders(ScanInventory scan, ScanFile system, ScanFile maps) =>
        scan.Read(system, 0, 16).AsSpan().StartsWith("\u0004\u0008o:\u0010RPG::System"u8) &&
        scan.Read(maps, 0, 3).AsSpan().SequenceEqual("\u0004\u0008{"u8);

    private static bool JsonHeaders(ScanInventory scan, ScanFile system, ScanFile maps)
    {
        const int maxProbeBytes = 2 * 1024 * 1024;
        if (system.Length is <= 0 or > maxProbeBytes || maps.Length is <= 0 or > maxProbeBytes) return false;
        var options = new JsonDocumentOptions { MaxDepth = 32 };
        try
        {
            using var metadata = JsonDocument.Parse(JsonBytes(scan, system), options);
            var record = metadata.RootElement;
            if (record.ValueKind != JsonValueKind.Object || !HasUniqueProperties(record) ||
                !HasProperty(record, "gameTitle", JsonValueKind.String) ||
                !record.TryGetProperty("startMapId", out var start) || start.ValueKind != JsonValueKind.Number ||
                !start.TryGetInt32(out int mapId) || mapId <= 0 ||
                !HasProperty(record, "partyMembers", JsonValueKind.Array) ||
                !HasProperty(record, "titleBgm", JsonValueKind.Object)) return false;

            using var index = JsonDocument.Parse(JsonBytes(scan, maps), options);
            return index.RootElement.ValueKind == JsonValueKind.Array && index.RootElement.EnumerateArray().Any(row =>
                row.ValueKind == JsonValueKind.Object && HasUniqueProperties(row) &&
                row.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.Number &&
                id.TryGetInt32(out int number) && number > 0 && HasProperty(row, "name", JsonValueKind.String));
        }
        catch (Exception error) when (error is JsonException or InvalidOperationException)
        {
            return false;
        }
    }

    private static ReadOnlyMemory<byte> JsonBytes(ScanInventory scan, ScanFile file)
    {
        ReadOnlyMemory<byte> bytes = scan.Read(file, 0, (int)file.Length, wholeFile: true);
        return bytes.Span.StartsWith(new byte[] { 0xef, 0xbb, 0xbf }) ? bytes[3..] : bytes;
    }

    private static bool HasUniqueProperties(JsonElement record)
    {
        var names = new HashSet<string>(StringComparer.Ordinal);
        return record.EnumerateObject().All(property => names.Add(property.Name));
    }

    private static bool HasProperty(JsonElement record, string name, JsonValueKind kind) =>
        record.TryGetProperty(name, out var value) && value.ValueKind == kind;
}
