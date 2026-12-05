using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace BlueBox.Core;

public sealed record MetaEvidence(string Category, string Group, string Source, string Format, string Rule,
    long ByteOffset = 0, int? Line = null)
{
    internal string Describe() => $"{Rule} · {Source} · {Format} · 字节偏移 {ByteOffset}" +
        (Line is int line ? $" · 第 {line} 行" : "");
}

public static class MetaAssets
{
    internal const string Image = "Meta图像", Document = "Meta文档", Audio = "Meta音频";
    internal const int Revision = 2;
    private const int TextLimit = 2 * 1024 * 1024;
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);
    private static readonly UnicodeEncoding StrictUtf16 = new(false, true, true), StrictUtf16Be = new(true, true, true);
    private const RegexOptions ExpressionOptions = RegexOptions.CultureInvariant | RegexOptions.NonBacktracking | RegexOptions.IgnoreCase;
    private static readonly Regex Base64 = new(@"[a-z0-9+/]{32,}={0,2}", ExpressionOptions);
    private static readonly Regex Hex = new(@"[a-f0-9]{48,}", ExpressionOptions);
    private static readonly Regex LocaleSuffix = new(@"_[a-z]{2,3}(?:[-_][a-z0-9]{2,8})*$", ExpressionOptions);
    private static readonly HashSet<string> Isolation = new(StringComparer.OrdinalIgnoreCase)
        { "meta", "glitch", "corrupt", "bsod", "censor", "hack" };
    private static readonly HashSet<(string, string)> IsolationPairs =
        [("file", "drop"), ("virtual", "desktop"), ("easter", "egg"), ("poem", "special")];
    private static readonly HashSet<string> OrdinaryResources = new(StringComparer.OrdinalIgnoreCase)
    {
        "atlas", "spriteatlas", "font", "fonts", "materials", "tmp", "sdf", "linebreaking", "license", "licenses",
        "attributions", "copyright", "readme", "ui", "gui", "uisprite", "menu", "icon", "icons", "logo", "splash",
        "loading", "background", "bg", "cg", "plus_cg", "gallery_images", "gallery_thumbnails", "settings", "config"
    };
    private static readonly HashSet<string> SystemDocuments = new(StringComparer.OrdinalIgnoreCase)
        { "traceback", "bootlog", "bios", "reset" };

    internal sealed record Payload(byte[] Bytes, string Extension, string Rule, long Offset, int? Line = null, byte[]? Preview = null);
    internal static bool EligibleLength(long length) => length is >= 16 and <= MetaMedia.CarrierLimit;

    public static bool IsCategory(string? category) => category is Image or Document or Audio;

    internal static bool CouldBeTextName(string name) => Path.GetExtension(name).ToLowerInvariant() is
        "" or ".txt" or ".log" or ".md" or ".csv" or ".ini" or ".cfg" or ".json" or ".xml" or ".yaml" or ".yml";

    internal static void AttachLooseSources(ScanInventory scan)
    {
        var games = scan.Report.TrialFolder is { } trial ? [trial] : scan.Report.Candidates;
        var archives = scan.Findings.Where(f => f.NativeReadable && f.Role == "archive")
            .Select(f => f.File.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var game in games.Where(game => game.CanStart))
        {
            var seen = new HashSet<string>(archives, StringComparer.OrdinalIgnoreCase);
            foreach (var entrance in new[] { game }.Concat(game.AdditionalEntrances))
            {
                seen.UnionWith(entrance.Packages);
                seen.UnionWith(entrance.IndependentSources.Keys);
                seen.UnionWith(entrance.ProtectedFiles.Select(path => Path.GetFullPath(path, entrance.Root)));
            }
            var separateGames = games.Where(other => other != game && SafeFiles.Within(other.Root, game.Root)).Select(other => other.Root).ToArray();
            game.MetaLooseSources = scan.Files.Where(file => EligibleLength(file.Length) && SafeFiles.Within(file.Path, game.Root) &&
                !seen.Contains(file.Path) && file.Extension is not (".exe" or ".dll" or ".sys" or ".so" or ".lnk") &&
                !separateGames.Any(root => SafeFiles.Within(file.Path, root))).Select(file => file.Path).ToList();
        }
    }

    internal static bool Discover(ProjectSession project, IEnumerable<string> looseSources, CancellationToken token)
    {
        var loose = looseSources as IReadOnlyList<string> ?? looseSources.ToArray();
        var assets = project.Assets.Select(a => a.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var represented = project.Assets.Select(a => a.Package).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var packages = project.Document.PackageCoverage.Where(p => p.DirectoryReadable && !p.Temporary)
            .Select(p => p.Source).ToHashSet(StringComparer.OrdinalIgnoreCase);
        bool changed = false;
        foreach (var asset in project.Assets.ToArray())
        {
            token.ThrowIfCancellationRequested();
            if (asset.Meta != null || asset.RawPath.Length == 0 || !SafeFiles.Within(asset.RawPath, project.Root)) continue;
            string name = asset.OriginalName ?? asset.Name;
            string source = asset.Package == name ? name : $"{asset.Package} / {name}";
            if ((ResourceManagerEvidence(asset, project.Root, token) ?? IsolationEvidence(asset, packages)) is { } evidence)
            {
                asset.Meta = evidence;
                changed = true;
            }
            if (asset.UnityClassId is 28 or 83 || asset.ParentResource != null) continue;
            try
            {
                ProjectOrganizer.CheckPath(project.Root, asset.RawPath);
                using var input = File.OpenRead(asset.RawPath);
                // The standalone WebP reader has already identified the media and recorded its preview.
                // Its discovery path remains stable for projects that use extensionless or generically named WebP files.
                string mediaName = asset.PayloadReader == WebpImages.Owner && asset.Kind == "image" &&
                    asset.Package.Equals(name, StringComparison.OrdinalIgnoreCase) ?
                    Path.ChangeExtension(asset.Name, ".webp") : asset.Name;
                foreach (var payload in ReadCarrier(input, mediaName, token))
                    changed |= Add(project, assets, payload, asset.Id, asset.Package, name, source, token);
            }
            catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException)
            {
                if (error is not FileNotFoundException and not DirectoryNotFoundException)
                    project.Document.Notes.Add($"Meta 检查 {source}：{error.Message}");
            }
        }
        foreach (string file in loose)
        {
            token.ThrowIfCancellationRequested();
            if (!SafeFiles.Within(file, project.Document.SourceRoot)) continue;
            string relative = Path.GetRelativePath(project.Document.SourceRoot, file);
            if (!represented.Add(relative)) continue;
            try
            {
                ProjectOrganizer.CheckPath(project.Document.SourceRoot, file);
                using var input = File.OpenRead(file);
                foreach (var payload in ReadCarrier(input, relative, token))
                    changed |= Add(project, assets, payload, relative, relative, relative, relative, token);
            }
            catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException)
            {
                project.Document.Notes.Add($"Meta 检查 {relative}：{error.Message}");
            }
        }
        changed |= MetaScriptDrops.Discover(project, loose, assets, token);
        project.Document.MetaRevision = Revision;
        return changed;
    }

    internal static bool Add(ProjectSession project, HashSet<string> assets, Payload payload,
        string parent, string package, string name, string source, CancellationToken token, MetaScriptDropEvidence? drop = null)
    {
        token.ThrowIfCancellationRequested();
        string hash = Convert.ToHexString(SHA256.HashData(payload.Bytes));
        string identity = drop == null ? $"{parent}\n{payload.Offset}\n{hash}" :
            $"drop\n{drop.Target.ToLowerInvariant()}\n{hash}";
        string key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(identity)));
        string id = "meta/" + key;
        if (assets.Contains(id))
            return drop != null && project.Assets.FirstOrDefault(a => a.Id == id) is { } existing &&
                MetaScriptDrops.Attach(existing, drop);
        string category = MetaScriptDrops.Category(payload.Extension);
        string kind = payload.Extension == ".pdf" ? "other" : category == Audio ? "audio" : category == Document ? "script" : "image";
        string label = Path.GetFileNameWithoutExtension(name.Replace('\\', '/')).TrimEnd(' ', '.');
        if (label.Length > 70) label = label[..70].TrimEnd(' ', '.');
        if (label.Length == 0) label = "payload";
        string file = "还原-" + label + payload.Extension;
        string raw = SafeFiles.Child(project.Root, Path.Combine("资源", "Meta", key, file));
        ProjectOrganizer.CheckPath(project.Root, raw);
        SafeFiles.WriteNew(raw, payload.Bytes);
        var asset = new AssetRecord
        {
            Id = id, Name = file, OriginalName = name, ParentResource = parent, Package = package, RawPath = raw,
            PreviewPath = category == Document || payload.Preview != null ? "" : raw, Kind = kind, Category = category,
            Offset = payload.Offset, StoredSize = payload.Bytes.Length, DecodedSize = payload.Bytes.Length, Sha256 = hash,
            MediaExtension = payload.Extension, MediaInspected = true, State = "已按载荷还原",
            Meta = drop == null ? new(category, payload.Rule == "伪装媒体" ? "伪装还原" : "内嵌还原", source,
                payload.Extension[1..].ToUpperInvariant(), payload.Rule, payload.Offset, payload.Line) : null,
            MetaScriptDrops = drop == null ? null : [drop]
        };
        if (payload.Preview != null)
        {
            string preview = SafeFiles.Child(project.Root, Path.Combine("PNG", "Meta", key, Path.ChangeExtension(file, ".png")));
            ProjectOrganizer.CheckPath(project.Root, preview);
            asset.PreviewSha256 = SafeFiles.WriteNew(preview, payload.Preview);
            asset.PreviewPath = preview;
            asset.PreviewByteLength = payload.Preview.Length;
        }
        assets.Add(id);
        project.Assets.Add(asset);
        return true;
    }

    internal static IReadOnlyList<Payload> ReadCarrier(Stream input, string name, CancellationToken token)
    {
        if (!EligibleLength(input.Length)) return [];
        input.Position = 0;
        Span<byte> prefix = stackalloc byte[64];
        prefix = prefix[..(int)Math.Min(prefix.Length, input.Length)];
        input.ReadExactly(prefix);
        string format = MetaMedia.Format(prefix);
        var result = new List<Payload>();
        if (format.Length != 0)
        {
            bool disguised = AssetKinds.Classify(name).Kind is not ("image" or "audio" or "video") &&
                Path.GetExtension(name).ToLowerInvariant() is not (".jpe" or ".jfif");
            int end = MetaMedia.End(input, format, prefix, token);
            byte[]? data = null;
            if (format is ".jpg" or ".gif")
            {
                data = ReadBytes(input);
                end = MetaMedia.BufferedEnd(data, format, token);
            }
            if (end == 0 || end == input.Length && !disguised) return [];
            data ??= ReadBytes(input);
            byte[] original = end == data.Length ? data : data[..end];
            if (!MetaMedia.Verify(original, format, token, out var preview)) return [];
            if (disguised) result.Add(new(original, format, "伪装媒体", 0, Preview: preview));
            if (end != data.Length && HasNonPadding(data.AsSpan(end)))
            {
                byte[] tail = data[end..];
                string tailFormat = MetaMedia.Format(tail);
                if (tailFormat.Length != 0 && MetaMedia.Verify(tail, tailFormat, token, out var tailPreview))
                    result.Add(new(tail, tailFormat, "Polyglot 媒体尾载荷", end, Preview: tailPreview));
                else if (tail.Length <= TextLimit && DecodeText(tail, out _, out _) is { } text && StrongDocument(text))
                    result.Add(new(tail, ".txt", "Polyglot 文本尾载荷", end));
            }
        }
        else if (input.Length <= TextLimit && IsTextPrefix(prefix))
        {
            byte[] data = ReadBytes(input);
            if (DecodeText(data, out var encoding, out int bom) is { } text)
                FindEmbedded(text, encoding, bom, token, result);
        }
        return result;
    }

    private static bool HasNonPadding(ReadOnlySpan<byte> bytes)
    {
        foreach (byte b in bytes)
            if (b is not (0 or 9 or 10 or 13 or 32 or 255)) return true;
        return false;
    }

    private static byte[] ReadBytes(Stream input)
    {
        input.Position = 0;
        var data = new byte[checked((int)input.Length)];
        input.ReadExactly(data);
        return data;
    }

    private static bool IsTextPrefix(ReadOnlySpan<byte> bytes)
    {
        if (bytes.StartsWith(new byte[] { 0xff, 0xfe }) || bytes.StartsWith(new byte[] { 0xfe, 0xff })) return true;
        foreach (byte b in bytes)
            if (b < 32 && b is not (9 or 10 or 13)) return false;
        return true;
    }

    internal static string? DecodeText(ReadOnlySpan<byte> bytes, out Encoding encoding, out int bom)
    {
        (encoding, bom) = bytes.StartsWith(new byte[] { 0xef, 0xbb, 0xbf }) ? ((Encoding)StrictUtf8, 3) :
            bytes.StartsWith(new byte[] { 0xff, 0xfe }) ? ((Encoding)StrictUtf16, 2) :
            bytes.StartsWith(new byte[] { 0xfe, 0xff }) ? ((Encoding)StrictUtf16Be, 2) : (StrictUtf8, 0);
        try
        {
            string text = encoding.GetString(bytes[bom..]);
            return text.All(c => c != '\ufffd' && (!char.IsControl(c) || c is '\t' or '\r' or '\n')) ? text : null;
        }
        catch (DecoderFallbackException) { return null; }
    }

    internal static bool StrongDocument(string text)
    {
        string readable = text.Trim();
        if (readable.Length < 24 || readable[0] is '{' or '[' or '<' ||
            readable.Count(char.IsLetter) < 14 || readable.Distinct().Take(12).Count() < 12) return false;
        return readable.Contains(' ') || readable.Contains('\n') ||
            readable.Count(c => c is >= '\u3040' and <= '\u30ff' or >= '\u3400' and <= '\u9fff' or >= '\uac00' and <= '\ud7af') >= 14;
    }

    private static void FindEmbedded(string text, Encoding originalEncoding, int bom, CancellationToken token, List<Payload> result)
    {
        const int maxCandidates = 128;
        var candidateRanges = new HashSet<(int, int)>();
        foreach (var (pattern, label) in new[] { (Base64, "Base64"), (Hex, "Hex") })
        {
            foreach (Match match in pattern.Matches(text).Take(maxCandidates))
            {
                token.ThrowIfCancellationRequested();
                if (match.Length > TextLimit || match.Length % (label == "Hex" ? 2 : 4) != 0) continue;
                byte[] payload;
                try
                {
                    payload = label == "Hex" ? Convert.FromHexString(match.ValueSpan) : Convert.FromBase64String(match.Value);
                }
                catch (FormatException) { continue; }
                if (label == "Base64" && !Convert.ToBase64String(payload).AsSpan().SequenceEqual(match.ValueSpan)) continue;
                string format = MetaMedia.Format(payload);
                ReadOnlySpan<char> context = text.AsSpan(Math.Max(0, match.Index - 128), Math.Min(128, match.Index));
                bool dataUri = label == "Base64" && context.EndsWith(";base64,", StringComparison.OrdinalIgnoreCase) &&
                    context.Contains("data:", StringComparison.OrdinalIgnoreCase);
                byte[]? preview = null;
                if (format.Length != 0)
                {
                    if (!MetaMedia.Verify(payload, format, token, out preview)) continue;
                }
                else if (dataUri && context.Contains("data:text/plain", StringComparison.OrdinalIgnoreCase) &&
                    DecodeText(payload, out _, out _) is { } decoded && StrongDocument(decoded)) format = ".txt";
                else continue;
                if (!candidateRanges.Add((match.Index, match.Length))) continue;
                int line = 1;
                foreach (char c in text.AsSpan(0, match.Index))
                    if (c == '\n') line++;
                int offset = bom + originalEncoding.GetByteCount(text.AsSpan(0, match.Index));
                result.Add(new(payload, format, (dataUri ? "Data-URI" : label) + " 内嵌载荷", offset, line, preview));
            }
        }
    }

    internal static MetaEvidence? ResourceManagerEvidence(AssetRecord asset, string projectRoot, CancellationToken token)
    {
        if (asset.UnityPathSource != "ResourceManager (147)" || asset.UnityVirtualPath is not { } path ||
            asset.UnityClassId is not (28 or 49)) return null;
        var parts = Parts(path);
        if (parts.Length == 0 || parts.SelectMany(Words).Any(OrdinaryResources.Contains) ||
            parts.Any(p => OrdinaryResources.Contains(Path.GetFileNameWithoutExtension(p)))) return null;
        string stem = Path.GetFileNameWithoutExtension(parts[^1]);
        string baseName = LocaleSuffix.Replace(stem, "");
        bool internalFolder = parts.SkipLast(1).Any(s => s.ToLowerInvariant() is "internal" or "virtual_files" or "virtual-files");
        bool namedDocument = baseName.Any(char.IsWhiteSpace) ||
            baseName.Length >= 6 && baseName.All(c => c == baseName[0]) ||
            Words(baseName).Any(SystemDocuments.Contains);
        string source = $"{asset.Package} / {path}";

        if (asset.UnityClassId == 28 && asset.IsImage &&
            (internalFolder || parts.Length == 1 && baseName.Any(char.IsWhiteSpace)))
            return new(Image, "虚拟文件", source, "Texture2D", "ResourceManager (147) 虚拟路径");
        if (asset.UnityClassId != 49 || !CouldBeTextName(path) ||
            !(internalFolder || parts.Length == 1 && namedDocument)) return null;
        try
        {
            token.ThrowIfCancellationRequested();
            ProjectOrganizer.CheckPath(projectRoot, asset.RawPath);
            using var input = File.OpenRead(asset.RawPath);
            if (input.Length is < 24 or > TextLimit || DecodeText(ReadBytes(input), out _, out _) is not { } text || !StrongDocument(text))
                return null;
            return new(Document, "虚拟文件", source, "TextAsset", "ResourceManager (147) 虚拟系统文档");
        }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException)
        {
            return null;
        }
    }

    internal static MetaEvidence? IsolationEvidence(AssetRecord asset, IReadOnlySet<string> packages)
    {
        if (!asset.IsImage) return null;
        string member = asset.UnityVirtualPath ?? asset.OriginalName ?? asset.Name;
        string? segment = Parts(member).SkipLast(1).FirstOrDefault(IsIsolation);
        if (segment == null && packages.Contains(asset.Package))
            segment = Parts(asset.Package).Select(Path.GetFileNameWithoutExtension).FirstOrDefault(p => p != null && IsIsolation(p));
        return segment == null ? null : new(Image, "特殊演出", $"{asset.Package} / {member}", "图像",
            $"Meta 隔离路径精确词段「{segment}」");
    }

    private static bool IsIsolation(string segment)
    {
        string[] words = Words(segment);
        for (int i = 0; i < words.Length; i++)
            if (Isolation.Contains(words[i]) || i > 0 && IsolationPairs.Contains((words[i - 1], words[i])))
                return true;
        return false;
    }

    internal static string[] Parts(string path) => Path.IsPathRooted(path) ? [] :
        path.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries);

    internal static string[] Words(string segment) =>
        segment.ToLowerInvariant().Split(['_', '-', ' ', '&', '.', '/'], StringSplitOptions.RemoveEmptyEntries);
}
