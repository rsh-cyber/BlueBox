using System.Text.Json.Serialization;

namespace BlueBox.Core;

internal static partial class AgentFormatDb
{
    private sealed record EngineInfo(string Id, string Name, string[] FormatIds, string[] Operations);
    private sealed record SignaturePart(int Offset, string Hex)
    {
        [JsonIgnore]
        internal byte[] Bytes { get; } = Convert.FromHexString(Hex);
    }
    private sealed record PublicSignature(SignaturePart[] Parts);
    private sealed record FormatInfo(string Id, string Name, string Kind, string[] EngineIds, string[] Extensions,
        PublicSignature[] Signatures, string[] Operations, string? Notes);

    private static readonly string[] Discover = ["inspect", "scan"];
    private static readonly string[] Extract = ["inspect", "scan", "extract"];
    private static readonly string[] Parse = ["inspect", "scan", "extract", "parse-text"];
    private static readonly Lazy<FormatInfo[]> Formats = new(BuildFormats);
    private static readonly Lazy<EngineInfo[]> Engines = new(BuildEngines);
    private static readonly string[] DecoderIds = ["png", "tlg", "pgd", "g00", "psb", "nwa", "fsb5", "webp"];
    private static readonly string[] CliOperations =
        ["capabilities", "db query", "inspect", "scan", "extract", "decode", "diagnose", "organize", "rules export", "ingest", "patch", "rollback", "workspace"];

    internal static AgentResult Capabilities(string portableRoot)
    {
        var formats = Formats.Value;
        var profiles = Xp3CxCatalog.PublicCounts(portableRoot);
        string modelFolder = SafeFiles.Child(portableRoot, "models/e5");
        return WithProfileWarnings(new
        {
            Version = new ProjectDocument().AppVersion,
            InferenceMode = "rules",
            StrategyModel = new { Id = "qwen3.5-2b", Status = "removed" },
            Embedding = new
            {
                Id = "multilingual-e5-small-int8", Kind = "embedding", Role = "patch-original-candidates",
                FilesPresent = File.Exists(Path.Combine(modelFolder, "model_int8.onnx")) &&
                    File.Exists(Path.Combine(modelFolder, "tokenizer.json")),
                VerifyFingerprintsOnUse = true, DefaultEnabled = true, OptOut = "--no-semantic",
            },
            Engines = Engines.Value,
            Formats = formats,
            Archives = formats.Where(row => row.Kind == "archive").Select(row => row.Id).ToArray(),
            Decoders = DecoderIds.Select(id => new { Id = id, Format = formats.Single(row => row.Id == id).Name }).ToArray(),
            ScriptParsers = formats.Where(row => row.Kind == "script" && row.Operations.Contains("parse-text"))
                .Select(row => row.Id).ToArray(),
            Meta = new
            {
                Categories = new[] { MetaAssets.Image, MetaAssets.Document, MetaAssets.Audio },
                Evidence = new[] { "disguised-media", "polyglot-tail", "embedded-hex", "embedded-base64", "data-uri", "script-drop", "unity-virtual-path", "engine-effect" }
            },
            DynamicPortraits = new
            {
                Category = DynamicPortraitModels.Category,
                Formats = new[] { "psb", "live2d-cubism2", "live2d-cubism3" },
                Psb = new
                {
                    Versions = new[] { 2, 3, 4 },
                    Wrappers = new[] { "direct", "lz4" },
                    Outputs = new[] { "atlas PNG", PsbResources.ModelMetadataFileName, PsbResources.ViewerModelFileName, PsbResources.PreviewImageFileName }
                },
                Levels = new[] { "L1", "L2", "L2+" }
            },
            Classification = AgentRulesExport.Categories(),
            Profiles = profiles,
            Operations = CliOperations,
            Mcp = AgentMcpCatalog.Describe(),
            OrganizeRules = new
            {
                SchemaVersion = BlueBox.Core.OrganizeRules.SchemaVersion,
                DefaultPath = "Data/" + BlueBox.Core.OrganizeRules.FileName,
                ProjectPath = BlueBox.Core.OrganizeRules.FileName,
                Precedence = new[] { "--rules", "project", "portable", "built-in" },
                Export = "rules export"
            },
            ReaderPlanIds = new[] { "advdx", "bgi1", "bgi20", "nwk", "ovk", "skip", "xp3" }
        }, profiles);
    }

    internal static AgentResult Query(string portableRoot, string? engine, string? ext, string? magic, bool stats)
    {
        var formats = Formats.Value;
        string? selectedEngine = engine == null ? null :
            Engines.Value.FirstOrDefault(row => row.Id.Equals(engine.Trim(), StringComparison.OrdinalIgnoreCase))?.Id
            ?? throw new ArgumentException("--engine 需要已登记的引擎 ID，可通过 capabilities 查询。");
        string? extension = ext == null ? null : NormalizeExtension(ext);
        byte[]? prefix = magic == null ? null : ParseMagic(magic);
        var matching = formats.Where(row =>
            (selectedEngine == null || row.EngineIds.Contains(selectedEngine, StringComparer.Ordinal)) &&
            (extension == null || row.Extensions.Contains(extension, StringComparer.Ordinal)) &&
            (prefix == null || row.Signatures.Any(signature => Matches(prefix, signature, complete: false)))).ToArray();
        bool summarize = stats || (selectedEngine == null && extension == null && prefix == null);
        Xp3CxCatalog.Counts? profiles = summarize ? Xp3CxCatalog.PublicCounts(portableRoot) : null;
        return WithProfileWarnings(new
        {
            Filters = new { Engine = selectedEngine, Ext = extension, Magic = prefix == null ? null : Convert.ToHexString(prefix) },
            Formats = matching,
            Classification = AgentRulesExport.Categories(),
            Stats = !summarize ? null : new
            {
                TotalFormats = formats.Length,
                MatchedFormats = matching.Length,
                TotalEngines = Engines.Value.Length,
                TotalExtensions = formats.SelectMany(format => format.Extensions).Distinct(StringComparer.Ordinal).Count(),
                CategoryCount = AgentRulesExport.Categories().Length,
                ByKind = matching.GroupBy(format => format.Kind).OrderBy(group => group.Key, StringComparer.Ordinal)
                    .ToDictionary(group => group.Key, group => group.Count(), StringComparer.Ordinal),
                Profiles = profiles
            }
        }, profiles);
    }

    internal static string[] MatchPublicSignatures(ReadOnlySpan<byte> header)
    {
        var found = new List<string>();
        foreach (var format in Formats.Value)
        {
            foreach (var signature in format.Signatures)
            {
                if (!Matches(header, signature, complete: true)) continue;
                found.Add(format.Id);
                break;
            }
        }
        return found.ToArray();
    }

    private static AgentResult WithProfileWarnings(object data, Xp3CxCatalog.Counts? profiles) => profiles is { Diagnostics: > 0 }
        ? new(data, 2, ["部分 XP3 外置配置未加载。请核对 Data/profiles 中配置文件的结构、读取权限和目录。"])
        : new(data);

    private static string NormalizeExtension(string value)
    {
        var extension = value.AsSpan().Trim();
        if (!extension.IsEmpty && extension[0] == '.') extension = extension[1..];
        if (extension.Length is < 1 or > 32 ||
            !extension.ToString().All(character => char.IsAsciiLetterOrDigit(character) || character is '_' or '-'))
            throw new ArgumentException("--ext 需要单个扩展名，例如 .xp3。");
        return "." + extension.ToString().ToLowerInvariant();
    }

    private static byte[] ParseMagic(string value)
    {
        var input = value.AsSpan().Trim();
        if (input.StartsWith("0x", StringComparison.OrdinalIgnoreCase)) input = input[2..].TrimStart();
        Span<char> hex = stackalloc char[32];
        int digits = 0;
        foreach (char character in input)
        {
            if (character is ' ' or '\t' or '\r' or '\n')
            {
                if (digits > 0 && digits % 2 == 0) continue;
                throw InvalidMagic();
            }
            if (digits == hex.Length || !char.IsAsciiHexDigit(character)) throw InvalidMagic();
            hex[digits++] = character;
        }
        if (digits == 0 || digits % 2 != 0) throw InvalidMagic();
        return Convert.FromHexString(hex[..digits]);
    }

    private static ArgumentException InvalidMagic() =>
        new("--magic 需要 1–16 字节的十六进制文件头，例如 89 50 4E 47。");

    private static bool Matches(ReadOnlySpan<byte> header, PublicSignature signature, bool complete)
    {
        foreach (var part in signature.Parts)
        {
            int available = header.Length - part.Offset;
            if (complete && available < part.Bytes.Length) return false;
            if (available <= 0) continue;
            int count = Math.Min(available, part.Bytes.Length);
            if (!header.Slice(part.Offset, count).SequenceEqual(part.Bytes.AsSpan(0, count))) return false;
        }
        return !header.IsEmpty;
    }

    private static string[] Tokens(string values) => values.Split(' ', StringSplitOptions.RemoveEmptyEntries);
    private static string[] Sorted(IEnumerable<string> values) => values.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
    private static PublicSignature Header(ReadOnlySpan<byte> marker) => new([new(0, Convert.ToHexString(marker))]);
    private static PublicSignature Hex(string marker) => new([new(0, marker)]);
    private static PublicSignature WithSubtype(ReadOnlySpan<byte> marker, ReadOnlySpan<byte> subtype) =>
        new([new(0, Convert.ToHexString(marker)), new(8, Convert.ToHexString(subtype))]);

    private static FormatInfo Format(string id, string name, string kind, string engines, string extensions,
        string[] operations, PublicSignature[]? signatures = null, string? notes = null) =>
        new(id, name, kind, Tokens(engines), Tokens(extensions), signatures ?? [], operations, notes);

    private static EngineInfo[] BuildEngines() => EngineProfiles.RegisteredNames
        .Concat(new Dictionary<string, string>
        {
            ["artemis"] = StaticScenarioFiles.Artemis, ["nitroplus"] = StaticScenarioFiles.Nitroplus,
            ["qlie"] = StaticScenarioFiles.Qlie, ["entis"] = StaticScenarioFiles.Entis
        })
        .Select(pair =>
        {
            var formats = Formats.Value.Where(format => format.EngineIds.Contains(pair.Key)).ToArray();
            return new EngineInfo(pair.Key, pair.Value, formats.Select(format => format.Id).ToArray(),
                Sorted(formats.SelectMany(format => format.Operations)));
        })
        .OrderBy(engine => engine.Id, StringComparer.Ordinal).ToArray();

    private static FormatInfo[] BuildFormats()
    {
        // Independently initialized CLI processes can query the registry before a scanner has registered CP932.
        _ = DataJson.Japanese;
        var formats = PrimaryFormats().ToDictionary(row => row.Id, StringComparer.Ordinal);
        foreach (var reader in CatalogArchives.RegisteredFormats)
        {
            string id = reader.Id switch
            {
                "PSB/EMOTE" => "psb",
                "UNITY/FS" => "unityfs",
                "ASSETS/UNITY" => "unity-serialized",
                "DAT/vf" => "vff",
                _ => reader.Id.ToLowerInvariant()
            };
            string engine = StaticScenarioFiles.CatalogArchiveProfile(reader.Id) switch
            {
                StaticScenarioFiles.Artemis => "artemis",
                StaticScenarioFiles.Nitroplus => "nitroplus",
                StaticScenarioFiles.Qlie => "qlie",
                StaticScenarioFiles.Entis => "entis",
                _ when reader.Owner.Contains(".Artemis.", StringComparison.Ordinal) => "artemis",
                _ when reader.Owner.Contains(".Qlie.", StringComparison.Ordinal) => "qlie",
                _ when reader.Owner.Contains(".Entis.", StringComparison.Ordinal) => "entis",
                _ => ""
            };
            if (formats.TryGetValue(id, out var primary))
            {
                formats[id] = primary with
                {
                    EngineIds = Sorted(primary.EngineIds.Concat(Tokens("catalog-archives " + engine))),
                    Operations = Sorted(primary.Operations.Concat(Extract))
                };
                continue;
            }

            var declared = LegacyArchives.FormatHints(reader.Id);
            var layout = FixedDirectoryFormats.Find(reader.Id);
            var hints = AdditionalHints(reader.Id);
            string extensions = string.Join(' ', declared.Extensions, layout?.Extension, hints.Extensions).Replace('|', ' ');
            if (Tokens(extensions).Length == 0)
            {
                string tag = reader.Id.Split('/')[0];
                if (tag.Length is >= 2 and <= 8 && tag.All(char.IsAsciiLetterOrDigit))
                    extensions = "." + tag.ToLowerInvariant();
            }
            string? marker = declared.Magic.Length > 0 ? declared.Magic : layout?.Magic ?? OtherCatalogIndexes.FormatMagic(reader.Id);
            // A numeric layout field alone yields false file-header matches. The reader still appears by extension.
            var signatures = (marker is { Length: > 0 } && Convert.FromHexString(marker).Count(value => value >= 0x20) >= 2
                ? new[] { Hex(marker) } : []).Concat(hints.Signatures).ToArray();
            string[] operations = reader.Kind switch
            {
                "image" or "audio" or "video" => [.. Extract, "convert"],
                "script" => [.. Extract, "restore-script"],
                _ => Extract
            };
            formats.Add(id, Format(id, reader.Name, reader.Kind, "catalog-archives " + engine, extensions, operations, signatures));
        }
        return formats.Values.Select(row => row with
        {
            EngineIds = Sorted(row.EngineIds), Extensions = Sorted(row.Extensions.Select(extension => extension.ToLowerInvariant())),
            Operations = Sorted(row.Operations)
        }).OrderBy(row => row.Id, StringComparer.Ordinal).ToArray();
    }
}
