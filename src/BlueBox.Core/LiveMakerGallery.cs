using System.Security.Cryptography;
using System.Text;

namespace BlueBox.Core;

internal static partial class LiveMakerGallery
{
    private const int MaxListBytes = 1024 * 1024;

    internal static Dictionary<string, string> Read(ProjectSession project, IReadOnlySet<string> packages, CancellationToken token)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var package in project.Assets.Where(a => a.ArchiveIndex.HasValue && packages.Contains(Slash(a.Package)))
                     .GroupBy(a => Slash(a.Package), StringComparer.OrdinalIgnoreCase))
        {
            token.ThrowIfCancellationRequested();
            var lists = package.Where(a => IsList(Member(a))).Take(2).ToArray();
            if (lists.Length != 1) continue;
            var list = lists[0];
            var images = package.Where(a => a.Kind == "image" && a.Error.Length == 0 && a.CanPreview)
                .ToLookup(Member, StringComparer.OrdinalIgnoreCase);
            foreach (var image in ReadList(project.Root, list, images, token))
                result[image.Id] = $"VFF CG 鉴赏索引 {Member(list)} · 同包完整图像路径";
        }
        return result;
    }

    private static bool IsList(string path)
    {
        string[] parts = path.Split('/');
        return parts.Length >= 2 && parts[^2] == "CGモード" && parts[^1].Equals("CGモード.txt", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsRecallList(string path)
    {
        string[] parts = path.Split('/');
        return parts.Length >= 2 && parts[^2] == "シーン回想" && parts[^1].Equals("シーン回想.txt", StringComparison.OrdinalIgnoreCase);
    }

    private static AssetRecord[] ReadList(string root, AssetRecord list, ILookup<string, AssetRecord> images, CancellationToken token,
        bool recall = false)
    {
        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var sceneIds = new HashSet<int>();
        var result = new List<AssetRecord>();
        foreach (string row in ReadRows(root, list, token))
        {
            string path = row;
            if (recall)
            {
                string[] fields = row.Split('/');
                if (fields is not [var image, var scene] || scene.Length == 0 || !scene.All(char.IsAsciiDigit) ||
                    !int.TryParse(scene, out int id) || !sceneIds.Add(id)) return [];
                path = image;
            }
            // Every row in this index is a complete archive member path.
            if (!path.Contains('/') && !path.Contains('\\')) return [];
            var matches = images[Slash(path)].Take(2).ToArray();
            if (matches.Length != 1 || !ids.Add(matches[0].Id)) return [];
            result.Add(matches[0]);
        }
        return result.ToArray();
    }

    private static string[] ReadRows(string root, AssetRecord list, CancellationToken token)
    {
        if (list.Error.Length > 0 || list.DecodedSize is <= 0 or > MaxListBytes) return [];
        try
        {
            ProjectOrganizer.CheckPath(root, list.RawPath);
            using var input = File.OpenRead(list.RawPath);
            if (input.Length != list.DecodedSize) return [];
            byte[] body = new byte[(int)input.Length];
            input.ReadExactly(body);
            if (!Convert.ToHexString(SHA256.HashData(body)).Equals(list.Sha256, StringComparison.OrdinalIgnoreCase)) return [];

            var encoding = Encoding.GetEncoding(932, EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback);
            using var lines = new StringReader(encoding.GetString(body));
            var result = new List<string>();
            while (lines.ReadLine() is { } row)
            {
                token.ThrowIfCancellationRequested();
                if (row.Length == 0 || row.Length > 1024 || row != row.Trim()) return [];
                result.Add(row);
            }
            return result.ToArray();
        }
        catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException or DecoderFallbackException or ArgumentException)
        {
            return [];
        }
    }

    private static string Slash(string path) => path.Replace('\\', '/');
    private static string Member(AssetRecord asset) => Slash(asset.OriginalName ?? asset.Name);
}
