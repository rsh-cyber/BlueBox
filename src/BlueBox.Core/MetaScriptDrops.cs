using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Serialization;

namespace BlueBox.Core;

public sealed record MetaScriptDropEvidence(string Script, string ScriptSha256, string Target, string Operation,
    string Extension, long ByteOffset, string OffsetBasis, int? Line, int CharacterOffset,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Reference = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? TextEncoding = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? PayloadVerification = null)
{
    internal string Describe()
    {
        string line = Line is int number ? $" · 第 {number} 行" : "";
        string reference = Reference != null ? $" · 源文件「{Reference}」" : "";
        string verification = PayloadVerification != null ? $" · {PayloadVerification}" : "";
        return $"静态脚本落盘 · {Script}{line} · {OffsetBasis}字节偏移 {ByteOffset} · 字符位置 {CharacterOffset}" +
            $" · {Operation}{reference} · 目标「{Target}」 · {Extension.TrimStart('.').ToUpperInvariant()}{verification}";
    }
}

internal static class MetaScriptDrops
{
    internal const string Group = "脚本投放";
    private const int TextLimit = 4 * 1024 * 1024;
    private const int CompiledLimit = 32 * 1024 * 1024;
    private const int MaxWrites = 8192;
    private static readonly UnicodeEncoding Utf16LittleEndian = new(false, false, true);
    private static readonly StringComparer Paths = StringComparer.OrdinalIgnoreCase;
    private static readonly HashSet<string> RoutineDirectories = new(Paths)
        { "save", "saves", "savedata", "cache", "caches", "__pycache__", "logs", "log", "logs_backup", "config", "settings", "preferences" };
    private static readonly HashSet<string> RoutineNames = new(Paths)
        { "firstrun", "persistent", "preferences", "settings", "options", "config", "configuration", "license", "readme", "copyright" };
    private static readonly HashSet<string> RoutineExtensions = new(Paths)
        { ".save", ".sav", ".persistent", ".bak", ".log", ".tmp", ".cache", ".cfg", ".conf", ".cf", ".ini", ".json", ".xml",
            ".yaml", ".yml", ".toml", ".ksd", ".kdt", ".exe", ".dll", ".bat", ".cmd", ".ps1", ".lnk", ".reg" };
    private sealed record Source(string File, string Locator, string LogicalName, string Root, AssetRecord? Asset, bool Archived);
    private sealed record ReadSource(byte[] Bytes, string Hash);
    private sealed record LocatedWrite(Source Source, string Hash, MetaDrop Call, long ByteOffset, string OffsetBasis, int? Line);
    private sealed record DropReport(int Found, int Resolved, int Unresolved, bool Limited);

    internal static string Category(string extension) => extension switch
    {
        ".txt" or ".pdf" => MetaAssets.Document,
        ".ogg" or ".wav" => MetaAssets.Audio,
        ".png" or ".jpg" or ".bmp" or ".gif" or ".webp" => MetaAssets.Image,
        _ => ""
    };

    private static string ScriptType(string path) => StaticScenarioFiles.IsRenpyCompiled(path) ? ".rpyc" : Path.GetExtension(path).ToLowerInvariant() switch
    {
        ".rpy" => ".rpy", ".py" => ".py", ".ks" => ".ks", ".tjs" => ".tjs",
        ".cs" => ".cs", ".js" => ".js", ".lua" => ".lua", _ => ""
    };

    internal static bool Discover(ProjectSession project, IReadOnlyList<string> loose, HashSet<string> assetIds, CancellationToken token)
    {
        var archives = project.Document.PackageCoverage.Where(package => package.DirectoryReadable && !package.Temporary)
            .Select(package => package.Source.Replace('\\', '/')).ToHashSet(Paths);
        var assetSources = project.Assets.Where(a => a.ParentResource == null && a.RawPath.Length > 0)
            .Select(a =>
            {
                string logical = a.OriginalName is {Length:>0} original ? original : a.Name;
                string package = a.Package.Replace('\\', '/');
                bool archived = !Paths.Equals(Path.GetFileName(package), logical.Replace('\\', '/')) &&
                    (a.ArchiveIndex.HasValue || archives.Contains(package) &&
                        a.Id.Replace('\\', '/').StartsWith(package + "/", StringComparison.OrdinalIgnoreCase));
                return new Source(a.RawPath, a.Id, logical, project.Root, a, archived);
            });
        var alreadyExported = project.Assets.Select(a => a.Package.Replace('\\', '/')).ToHashSet(Paths);
        var looseSources = loose.Where(p => SafeFiles.Within(p, project.Document.SourceRoot))
            .Select(p => (File:p, Name:Path.GetRelativePath(project.Document.SourceRoot, p).Replace('\\', '/')))
            .Where(p => !alreadyExported.Contains(p.Name))
            .Select(p => new Source(p.File, p.Name, p.Name, project.Document.SourceRoot, null, false));
        var sources = assetSources.Concat(looseSources).ToArray();
        var scripts = sources.Select(source => (source, type:ScriptType(source.LogicalName)))
            .Where(row => row.type.Length != 0).OrderBy(row => Depth(row.source.Locator))
            .ThenBy(row => row.source.Locator, Paths);
        var seenScripts = new HashSet<(string, string)>();
        Dictionary<string, List<Source>>? lookup = null;
        ILookup<string, AssetRecord>? restored = null;
        var lookupHashes = new Dictionary<string, string>(Paths);
        int found = 0, resolved = 0, unresolved = 0;
        bool changed = false, limited = false;

        foreach (var (source, type) in scripts)
        {
            token.ThrowIfCancellationRequested();
            var parsed = Read(source, type == ".rpyc" ? CompiledLimit : TextLimit, token);
            if (parsed == null || !seenScripts.Add((source.LogicalName.Replace('\\', '/').ToLowerInvariant(), parsed.Hash))) continue;
            foreach (var write in Writes(source, parsed, type, token))
            {
                string? target = Canonical(project.Root, write.Call.Target);
                if (target == null || IsRoutine(target)) continue;
                if (found == MaxWrites)
                {
                    limited = true;
                    break;
                }
                found++;
                string? reference = null;
                Source? referenced = null;
                ReadSource? contents = null;
                if (write.Call.SourcePath is { } sourcePath)
                {
                    reference = CanonicalReference(project.Root, sourcePath, write.Call.Operation);
                    if (reference == null)
                    {
                        unresolved++;
                        continue;
                    }
                    lookup ??= BuildIndex(project.Root, sources, token);
                    if (!lookup.TryGetValue(reference, out var options) ||
                        (referenced = Resolve(options, source, reference, write.Call.PhysicalSource, lookupHashes, token)) == null ||
                        !referenced.Archived && Paths.Equals((referenced.Asset?.Package ?? referenced.LogicalName).Replace('\\', '/'), target) ||
                        (contents = Read(referenced, MetaMedia.CarrierLimit, token)) == null)
                    {
                        unresolved++;
                        continue;
                    }
                }
                byte[]? bytes = contents?.Bytes ?? write.Call.Literal;
                if (bytes == null || Verify(bytes, target, write.Call.Utf16Text, write.Call.Literal != null, token) is not { } payload)
                {
                    unresolved++;
                    continue;
                }
                var proof = new MetaScriptDropEvidence(write.Source.Locator, write.Hash, target, write.Call.Operation,
                    payload.Extension, write.ByteOffset, write.OffsetBasis, write.Line, write.Call.Offset, reference,
                    write.Call.Utf16Text && payload.Extension == ".txt" ? "utf-16le" : null,
                    payload.Rule == "静态脚本落盘" ? null : payload.Rule);
                var sourceAsset = referenced?.Asset;
                if (sourceAsset != null && contents != null &&
                    (sourceAsset.Kind != Kind(payload.Extension) || !ReferenceEquals(payload.Bytes, contents.Bytes)))
                {
                    restored ??= project.Assets.Where(a => a.ParentResource != null).ToLookup(a => a.ParentResource!, Paths);
                    string hash = ReferenceEquals(payload.Bytes, contents.Bytes) ? contents.Hash : Convert.ToHexString(SHA256.HashData(payload.Bytes));
                    sourceAsset = restored[sourceAsset.Id].FirstOrDefault(a =>
                        a.Kind == Kind(payload.Extension) && Paths.Equals(a.Sha256, hash));
                }
                if (sourceAsset != null && sourceAsset.Kind == Kind(payload.Extension))
                    changed |= Attach(sourceAsset, proof);
                else changed |= MetaAssets.Add(project, assetIds, payload with { Offset = write.ByteOffset, Line = write.Line },
                    write.Source.Locator, write.Source.Asset?.Package ?? write.Source.LogicalName, target,
                    write.Source.Locator, token, proof);
                resolved++;
            }
            if (limited) break;
        }

        string diagnostic = Path.Combine(project.Root, "诊断", "脚本落盘证据.json");
        if (found > 0 || File.Exists(diagnostic))
        {
            ProjectOrganizer.CheckPath(project.Root, diagnostic);
            DataJson.Save(diagnostic, new
            {
                summary = new DropReport(found, resolved, unresolved, limited),
                assets = project.Assets.Where(a => a.MetaScriptDrops is { Count: > 0 }).Select(a => new
                {
                    a.Id, a.Name, a.Package, evidence = a.MetaScriptDrops
                }).ToArray()
            });
        }
        return changed;
    }

    private static int Depth(string path) => path.Count(c => c is '/' or '\\');

    private static string Kind(string extension) => Category(extension) switch
    {
        MetaAssets.Audio => "audio", MetaAssets.Image => "image", MetaAssets.Document when extension == ".txt" => "script", _ => "other"
    };

    internal static bool Attach(AssetRecord asset, MetaScriptDropEvidence evidence)
    {
        var proofs = asset.MetaScriptDrops ??= [];
        if (proofs.Contains(evidence) || proofs.Count >= 128) return false;
        proofs.Add(evidence);
        return true;
    }

    private static bool IsRoutine(string target)
    {
        string[] parts = target.Split('/');
        return parts.Take(parts.Length - 1).Any(RoutineDirectories.Contains) ||
            RoutineNames.Contains(Path.GetFileNameWithoutExtension(parts[^1])) ||
            RoutineExtensions.Contains(Path.GetExtension(parts[^1]));
    }

    private static string? Canonical(string root, string name)
    {
        if (name.Length is < 1 or > 512 || name != name.Trim()) return null;
        try { return Path.GetRelativePath(root, SafeFiles.Child(root, name)).Replace('\\', '/'); }
        catch (Exception error) when (error is IOException or InvalidDataException or ArgumentException or NotSupportedException) { return null; }
    }

    private static string? CanonicalReference(string root, string name, string operation)
    {
        int split = name.IndexOf('>');
        if (split < 0) return Canonical(root, name);
        return operation.StartsWith("Storages.", StringComparison.Ordinal) &&
            Canonical(root, name[..split]) is { } archive && Canonical(root, name[(split+1)..]) is { } member ?
            archive + ">" + member : null;
    }

    private static Dictionary<string, List<Source>> BuildIndex(string root, IEnumerable<Source> sources, CancellationToken token)
    {
        var index = new Dictionary<string, List<Source>>(Paths);
        foreach (var source in sources)
        {
            token.ThrowIfCancellationRequested();
            if (source.Archived && source.Asset is { } asset)
            {
                AddMember(source.LogicalName, source, asset.Package);
                if (asset.ArchiveMember != null && !Paths.Equals(asset.ArchiveMember, source.LogicalName))
                    AddMember(asset.ArchiveMember, source, asset.Package);
                continue;
            }
            string path = source.Asset?.Package ?? source.LogicalName;
            Add(path, source);
            var normal = path.Replace('\\', '/');
            // Ren'Py's game directory is a virtual lookup root as well as a physical subdirectory.
            if (normal.StartsWith("game/", StringComparison.OrdinalIgnoreCase)) Add(normal[5..], source);
        }
        return index;

        void Add(string path, Source source)
        {
            if (Canonical(root, path) is { } key) AddKey(key, source);
        }

        void AddMember(string path, Source source, string package)
        {
            if (Canonical(root, path) is not { } member) return;
            AddKey(member, source);
            if (Canonical(root, package) is { } archive) AddKey(archive + ">" + member, source);
        }

        void AddKey(string key, Source source)
        {
            if (!index.TryGetValue(key, out var matches)) index.Add(key, matches = []);
            if (!matches.Contains(source)) matches.Add(source);
        }
    }

    private static Source? Resolve(List<Source> options, Source script, string reference, bool physical,
        Dictionary<string, string> looseHashes, CancellationToken token)
    {
        if (physical) options = options.Where(source => !source.Archived &&
            Paths.Equals((source.Asset?.Package ?? source.LogicalName).Replace('\\', '/'), reference)).ToList();
        if (options.Count < 1 || options.Count > 64) return null;
        string? content = null;
        foreach (var candidate in options)
        {
            token.ThrowIfCancellationRequested();
            string? hash = candidate.Asset?.Sha256;
            if (candidate.Asset == null && !looseHashes.TryGetValue(candidate.File, out hash))
            {
                hash = Read(candidate, MetaMedia.CarrierLimit, token)?.Hash;
                if (hash != null) looseHashes[candidate.File] = hash;
            }
            if (string.IsNullOrEmpty(hash) || content != null && !Paths.Equals(content, hash)) return null;
            content = hash;
        }
        return options.OrderBy(candidate => !Paths.Equals(candidate.Asset?.Package, script.Asset?.Package))
            .ThenBy(candidate => Depth(candidate.Locator)).ThenBy(candidate => candidate.Locator, Paths).First();
    }

    private static ReadSource? Read(Source source, int limit, CancellationToken token)
    {
        try
        {
            token.ThrowIfCancellationRequested();
            if (!SafeFiles.Within(source.File, source.Root)) return null;
            ProjectOrganizer.CheckPath(source.Root, source.File);
            using var stream = File.OpenRead(source.File);
            if (stream.Length <= 0 || stream.Length > limit ||
                source.Asset is { DecodedSize: > 0 } asset && stream.Length != asset.DecodedSize) return null;
            byte[] bytes = new byte[(int)stream.Length];
            stream.ReadExactly(bytes);
            string hash = Convert.ToHexString(SHA256.HashData(bytes));
            return source.Asset == null || Paths.Equals(hash, source.Asset.Sha256) ? new(bytes, hash) : null;
        }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException)
        {
            return null;
        }
    }

    private static IEnumerable<LocatedWrite> Writes(Source source, ReadSource data, string type, CancellationToken token)
    {
        if (type == ".rpyc")
        {
            bool rpc2 = data.Bytes.AsSpan().StartsWith("RENPY RPC2"u8);
            foreach (var block in RenpyCompiledScripts.Read(data.Bytes, token))
                foreach (var call in MetaDropSyntax.Find(block.Source, ".rpyc", token))
                    yield return new(source, data.Hash, call, block.Offset,
                        rpc2 ? "RPC2 槽 1 解压数据 " : "zlib 解压数据 ",
                        block.Line is int line && line > 0 && line <= int.MaxValue - call.Line ? line + call.Line - 1 : null);
            yield break;
        }

        string? text = MetaAssets.DecodeText(data.Bytes, out var encoding, out int bom);
        if (text == null && (type is ".ks" or ".tjs"))
        {
            try
            {
                _ = DataJson.Japanese;
                encoding = Encoding.GetEncoding(932, EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback);
                text = encoding.GetString(data.Bytes);
                if (text.Any(c => char.IsControl(c) && c is not ('\t' or '\r' or '\n'))) text = null;
                bom = 0;
            }
            catch (DecoderFallbackException) { text = null; }
        }
        if (text == null) yield break;
        int previous = 0, offset = bom;
        foreach (var call in MetaDropSyntax.Find(text, type, token).OrderBy(call => call.Offset))
        {
            offset += encoding.GetByteCount(text.AsSpan(previous, call.Offset - previous));
            previous = call.Offset;
            yield return new(source, data.Hash, call, offset, "", call.Line);
        }
    }

    private static MetaAssets.Payload? Verify(byte[] bytes, string target, bool utf16Text, bool literal, CancellationToken token)
    {
        if (bytes.Length > MetaMedia.CarrierLimit) return null;
        string media = MetaMedia.Format(bytes);
        if (media.Length > 0)
            return MetaMedia.Verify(bytes, media, token, out var preview) ? new(bytes, media, "静态脚本落盘", 0, Preview:preview) : null;
        if (Path.GetExtension(target).Equals(".pdf", StringComparison.OrdinalIgnoreCase) && LooksLikePdf(bytes))
            return new(bytes, ".pdf", "静态脚本落盘", 0);
        if (bytes.Length <= TextLimit)
        {
            using var stream = new MemoryStream(bytes, writable: false);
            var decoded = MetaAssets.ReadCarrier(stream, target, token);
            if (decoded.Count == 1 && (decoded[0].Rule.StartsWith("Data-URI", StringComparison.Ordinal) ||
                decoded[0].Rule.StartsWith("Base64", StringComparison.Ordinal) || decoded[0].Rule.StartsWith("Hex", StringComparison.Ordinal)))
                return decoded[0];
            if (Path.GetExtension(target).ToLowerInvariant() is ("" or ".txt" or ".md") &&
                DocumentText(bytes, utf16Text) is { } text)
            {
                if (MetaAssets.StrongDocument(text)) return new(bytes, ".txt", "静态脚本落盘", 0);
                // The script writes the encoded text verbatim. Its decoded contents have no implied media type.
                if (literal && IsCanonicalBase64Document(text)) return new(bytes, ".txt", "Base64 规范文本原样保留", 0);
            }
        }
        return null;
    }

    private static bool IsCanonicalBase64Document(string text)
    {
        if (text.Length < 64 || text.Length % 4 != 0 || text.Distinct().Take(12).Count() < 12 ||
            !text.All(c => char.IsAsciiLetterOrDigit(c) || c is '+' or '/' or '=')) return false;
        var decoded = new byte[text.Length / 4 * 3];
        return Convert.TryFromBase64String(text, decoded, out int length) &&
            text.AsSpan().SequenceEqual(Convert.ToBase64String(decoded, 0, length));
    }

    private static string? DocumentText(byte[] bytes, bool utf16)
    {
        if (!utf16) return MetaAssets.DecodeText(bytes, out _, out _);
        try
        {
            string text = Utf16LittleEndian.GetString(bytes);
            return text.Any(c => char.IsControl(c) && c is not ('\t' or '\r' or '\n')) ? null : text;
        }
        catch (DecoderFallbackException) { return null; }
    }

    private static bool LooksLikePdf(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length < 64 || !bytes.StartsWith("%PDF-"u8)) return false;
        while (!bytes.IsEmpty && bytes[^1] is (byte)' ' or 9 or 10 or 13) bytes = bytes[..^1];
        if (!bytes.EndsWith("%%EOF"u8)) return false;
        int pos = bytes.LastIndexOf("startxref"u8);
        if (pos < 0 || pos > bytes.Length - 16 || bytes.Length - pos > 48) return false;
        string offset = Encoding.ASCII.GetString(bytes[(pos + 9)..^5]).Trim();
        if (!int.TryParse(offset, NumberStyles.None, CultureInfo.InvariantCulture, out int xref) || xref < 9 || xref >= pos)
            return false;
        var prefix = bytes.Slice(xref, Math.Min(32, pos - xref));
        return prefix.StartsWith("xref"u8) || prefix[0] is >= (byte)'0' and <= (byte)'9' && prefix.IndexOf(" obj"u8) >= 0;
    }
}
