using System.Reflection.PortableExecutable;
using System.Text;
using System.Text.RegularExpressions;

namespace BlueBox.Core;

public static partial class TelemetrySanitizer
{
    internal const int MaxSampleReads = 64;
    private const int MagicHeadBytes = 64;
    private const int MagicTailBytes = 32;
    private const string MzMarker = "4d5a";
    private static readonly StringComparer PathComparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
    private static readonly HashSet<string> PackageExtensions = new(StringComparer.Ordinal)
    {
        ".arc", ".bin", ".dat", ".data", ".int", ".nsa", ".sar", ".ns2", ".pck", ".pack", ".pak", ".pkg", ".pkd",
        ".rpa", ".xp3", ".ypf", ".cpz", ".pac", ".gpk", ".ab", ".assets", ".bundle", ".res", ".zip", ".7z"
    };
    private static readonly HashSet<string> NonPackageExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".wav", ".ogg", ".mp3", ".aac", ".flac", ".m4a", ".wma", ".opus", ".vaw", ".nwk", ".ovk", ".fsb",
        ".png", ".jpg", ".jpeg", ".bmp", ".gif", ".webp", ".tif", ".tiff", ".dds", ".tga", ".tlg", ".gal", ".psd", ".svg", ".ico",
        ".mp4", ".webm", ".mov", ".avi", ".mpg", ".mpeg", ".wmv", ".mkv", ".bik", ".ogv", ".swf",
        ".js", ".py", ".pyc", ".rpy", ".rpyc", ".ks", ".scn", ".ybn", ".lsb", ".bsc", ".lua", ".luac", ".bat", ".ps1",
        ".txt", ".md", ".pdf", ".ini", ".json", ".xml", ".yaml", ".yml", ".csv", ".html", ".rtf", ".doc", ".docx", ".log",
        ".dll", ".sys", ".com", ".scr", ".msi", ".ocx", ".so", ".dylib", ".class", ".dex"
    };
    private static readonly Lazy<HashSet<string>> KnownArchiveFormats = new(() => CatalogArchives.RegisteredFormats
        .Where(format => format.Kind == "archive" && !LegacyArchives.IsWindowsResourceArchive(format.Id))
        .SelectMany(format => new[] { format.Id, format.Name })
        .Concat(["CRI CPK", "XP3", "XP3 (Enigma Virtual Box 外置)", "YPF", "RPA", "RGSSAD", "SAR", "NSA", "NS2", "PAC", "PACL", "KIF", "OVK", "NWK",
            "PKD/AdvDX", "BIN/FVP", "Kinetic PAK v10", "GPK", "VPK", "SEEN 场景表", SiglusGame.SceneFormat,
            BurikoArchive.Format, BurikoArchive.LegacyFormat]).ToHashSet(StringComparer.OrdinalIgnoreCase));
    private static readonly HashSet<string> SizeBuckets = new(StringComparer.Ordinal)
    {
        "<64KB", "64KB-1MB", "1MB-16MB", "16MB-64MB", "64MB-256MB", "256MB-1GB", ">1GB"
    };
    private static readonly Dictionary<string, string> RuntimeFiles = new(StringComparer.OrdinalIgnoreCase)
    {
        ["live.dll"] = "live.dll", ["UnityPlayer.dll"] = "UnityPlayer.dll", ["GameAssembly.dll"] = "Unity",
        ["nw.dll"] = "nw.dll", ["libcef.dll"] = "libcef.dll", ["electron.exe"] = "Electron",
        ["krkr.exe"] = "krkr", ["krkrz.exe"] = "krkr", ["SiglusEngine.exe"] = "SiglusEngine", ["BGI.exe"] = "BGI",
        ["python27.dll"] = "Python", ["python39.dll"] = "Python", ["python310.dll"] = "Python", ["python311.dll"] = "Python",
        ["vcruntime140.dll"] = "MSVC", ["msvcp140.dll"] = "MSVC", ["bplrtl70.bpl"] = "Delphi"
    };
    private static readonly Dictionary<string, string> RuntimeProducts = new(StringComparer.OrdinalIgnoreCase)
    {
        ["kirikiri"] = "krkr", ["siglus"] = "SiglusEngine", ["bgi"] = "BGI", ["renpy"] = "Ren'Py", ["unity"] = "Unity",
        ["rpg maker"] = "RPG Maker", ["livemaker"] = "LiveMaker", ["catsystem2"] = "CatSystem2", ["nscripter"] = "NScripter",
        ["onscripter"] = "NScripter", ["avg32"] = "AVG32", ["ethornell"] = "BGI", ["buriko general interpreter"] = "BGI",
        ["unity player"] = "Unity", ["ren'py"] = "Ren'Py", ["electron"] = "Electron", ["delphi"] = "Delphi",
        ["msvc"] = "MSVC", ["nsis"] = "NSIS", ["inno setup"] = "Inno", ["python"] = "Python"
    };
    private static readonly Regex RgssLibraryPattern = new(@"\Argss[1-3][0-9]{2}[a-z]?\.dll\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly HashSet<string> RuntimeHints = RuntimeFiles.Values.Concat(RuntimeProducts.Values).Append("RPG Maker").ToHashSet(StringComparer.Ordinal);
    private static readonly HashSet<string> TrialResults = new(StringComparer.Ordinal)
    {
        "directory-read", "payload-sampled", "header-read", "directory-only", "candidate", "skipped"
    };
    private static readonly HashSet<string> TrialReasons = new(StringComparer.Ordinal)
    {
        "accepted", "budget", "directory-invalid", "directory-unverified", "payload-signature", "payload-unverified",
        "plan-skipped", "single-image", "eri-frame-directory", "same-dsm-payload", "engine-container-preferred", "typed-bin-directory",
        "same-container-payload", "covered-by-companion-index", "ambiguous-directory"
    };
    private static readonly Lazy<HashSet<string>> TrialReaders = new(() => EngineProfiles.RegisteredNames.Select(pair => pair.Key)
        .Concat(CatalogArchives.Readers.Select(pair => pair.Value))
        .Concat(["bgi1", "bgi20", "xp3", "advdx", "ovk", "nwk", "skip"]).ToHashSet(StringComparer.OrdinalIgnoreCase));

    private sealed record MagicSample(string Extension, string SizeBucket, string HeadHex, string? TailHex = null,
        string? OverlayOffsetBucket = null, string? OverlaySizeBucket = null, string? OverlayHeadHex = null);
    private sealed record TrialClue(string Reader, string Result, string Reason);
    private sealed record ScanClues(MagicSample[] Samples, string[] RuntimeHints, TrialClue[] Trials, int PackageCount, bool HasPeOverlay);
    private sealed record ProbeSource(string Path, string Extension, long Length, bool ArchiveEvidence);

    public static bool IsKnownArchiveFormat(string format) => KnownArchiveFormats.Value.Contains(format);

    internal static bool IsNonPackageExtension(string extension) => NonPackageExtensions.Contains(extension);

    internal static bool IsSampleExtension(string extension) => IsExtension(extension) && !IsNonPackageExtension(extension);

    private static ScanClues CollectScanClues(ScanResult scan, CancellationToken token)
    {
        var candidates = scan.Candidates.Where(candidate => candidate.EngineId is "unknown" or "" or LocalEngineFallback.EngineId ||
            !candidate.CanExtract || candidate.ResolutionTier == LocalEngineResolution.Mechanical).ToList();
        if (scan.TrialFolder != null) candidates.Add(scan.TrialFolder);
        var trials = scan.ReaderTrials.Concat(candidates.SelectMany(candidate => candidate.ReaderTrials))
            .Select(trial => new TrialClue(TrialReaders.Value.Contains(trial.Reader) ? trial.Reader.ToLowerInvariant() : "other-reader",
                TrialResults.Contains(trial.Result) ? trial.Result : "other-result", TrialReasons.Contains(trial.Reason) ? trial.Reason : "other-reason"))
            .Distinct().OrderBy(trial => trial.Reader, StringComparer.Ordinal).ThenBy(trial => trial.Result, StringComparer.Ordinal)
            .ThenBy(trial => trial.Reason, StringComparer.Ordinal).Take(20).ToArray();

        if (TrySourcePath(scan.SelectedFolder, directory: true) is not { } root)
            return new([], [], trials, 0, false);

        var paths = new Dictionary<string, bool>(PathComparer);
        var hints = new HashSet<string>(StringComparer.Ordinal);
        bool hasScanInventory = scan.TelemetryScannedFiles != null;
        if (scan.TelemetryScannedFiles is { Count: <= ScanResult.TelemetryFileLimit } inventory)
            foreach (string file in inventory)
                AddSource(root, file, paths, declared: false, allowNew: true);
        foreach (var candidate in candidates)
        {
            foreach (string file in candidate.Packages)
                AddSource(root, file, paths, declared: true, allowNew: !hasScanInventory);
            string candidateRoot = TrySourcePath(candidate.Root, directory: true) is { } safeRoot &&
                (PathComparer.Equals(safeRoot, root) || SafeFiles.Within(safeRoot, root)) ? safeRoot : root;
            foreach (string file in candidate.ResourceFileExamples.Concat(candidate.PackageCoverage.Select(coverage => coverage.Source)))
                AddSource(root, file, paths, declared: true, allowNew: !hasScanInventory, relativeTo: candidateRoot);
            foreach (ExecutableHint program in candidate.ProgramCandidates)
            {
                if (!AddSource(root, program.Path, paths, declared: false, allowNew: !hasScanInventory)) continue;
                foreach (string marker in new[] { program.EngineHint, program.Product, program.Description })
                    if (RuntimeProducts.TryGetValue(marker.Trim(), out string? hint)) hints.Add(hint);
                AddRuntimeName(program.OriginalName, hints);
            }
        }

        var evidencePaths = scan.TelemetryArchiveEvidence.ToHashSet(PathComparer);
        var sources = new List<ProbeSource>();
        foreach (var (path, declared) in paths)
        {
            token.ThrowIfCancellationRequested();
            AddRuntimeName(Path.GetFileName(path), hints);
            string extension = Path.GetExtension(path).ToLowerInvariant();
            if (!IsSampleExtension(extension) || TrySourcePath(path, directory: false) is not { } safe) continue;
            var file = new FileInfo(safe);
            long length;
            try { length = file.Length; }
            catch (Exception error) when (IsFileUnavailable(error)) { continue; }
            bool evidence = evidencePaths.Contains(path);
            if (length > 0 && (evidence || extension == ".exe" || PackageExtensions.Contains(extension) ||
                (declared || hasScanInventory) && length >= 64 * 1024))
                sources.Add(new(safe, extension, length, evidence));
        }

        var samples = new List<MagicSample>();
        var evidenceSamples = new HashSet<MagicSample>();
        int remaining = MaxSampleReads;
        bool hasOverlay = false;
        // Equal-size sources within one extension have no path-independent order. Skip groups outside the read budget.
        foreach (var group in sources.GroupBy(source => (source.ArchiveEvidence, source.Extension, source.Length))
            .OrderByDescending(group => group.Key.ArchiveEvidence).ThenByDescending(group => group.Key.Extension == ".exe")
            .ThenByDescending(group => group.Key.Length)
            .ThenBy(group => group.Key.Extension, StringComparer.Ordinal))
        {
            if (group.Count() > remaining) continue;
            foreach (ProbeSource source in group)
            {
                token.ThrowIfCancellationRequested();
                remaining--;
                if (SampleFile(source.Path, source.Extension, includeTail: true) is not { } sample) continue;
                hasOverlay |= sample.OverlaySizeBucket != null;
                samples.Add(sample);
                if (source.ArchiveEvidence) evidenceSamples.Add(sample);
            }
            if (remaining == 0) break;
        }
        return new(samples.Distinct().OrderByDescending(evidenceSamples.Contains).ThenByDescending(sample => sample.OverlaySizeBucket != null)
            .ThenBy(sample => sample.Extension, StringComparer.Ordinal).ThenBy(sample => sample.SizeBucket, StringComparer.Ordinal)
            .ThenBy(sample => sample.HeadHex, StringComparer.Ordinal).ThenBy(sample => sample.TailHex, StringComparer.Ordinal)
            .ThenBy(sample => sample.OverlayOffsetBucket, StringComparer.Ordinal).ThenBy(sample => sample.OverlaySizeBucket, StringComparer.Ordinal)
            .ThenBy(sample => sample.OverlayHeadHex, StringComparer.Ordinal).Take(8).ToArray(),
            hints.Order(StringComparer.Ordinal).ToArray(), trials, sources.Count, hasOverlay);
    }

    private static bool AddSource(string root, string path, Dictionary<string, bool> paths, bool declared, bool allowNew, string? relativeTo = null)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        try
        {
            path = Path.GetFullPath(path, relativeTo ?? root);
            if (!SafeFiles.Within(path, root) || !allowNew && !paths.ContainsKey(path)) return false;
            paths[path] = declared || paths.GetValueOrDefault(path);
            return true;
        }
        catch (Exception error) when (IsFileUnavailable(error)) { return false; }
    }

    private static void AddRuntimeName(string name, HashSet<string> hints)
    {
        if (RuntimeFiles.TryGetValue(name, out string? hint)) hints.Add(hint);
        else if (RgssLibraryPattern.IsMatch(name)) hints.Add("RPG Maker");
    }

    private static MagicSample? SampleFailureSource(string? path)
    {
        if (TrySourcePath(path, directory: false) is not { } source) return null;
        string extension = Path.GetExtension(source).ToLowerInvariant();
        return IsSampleExtension(extension) ? SampleFile(source, extension, includeTail: false) : null;
    }

    private static string? TrySourcePath(string? path, bool directory)
    {
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path)) return null;
        try { return AgentPaths.Input(path, directory); }
        catch (Exception error) when (IsFileUnavailable(error)) { return null; }
    }

    private static bool IsFileUnavailable(Exception error) => error is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException;

    private static MagicSample? SampleFile(string path, string extension, bool includeTail)
    {
        try
        {
            using var source = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            long length = source.Length;
            if (length == 0) return null;
            string sizeBucket = GetSizeBucket(length);
            byte[] head = ReadClue(source, 0, MagicHeadBytes);
            if (head.AsSpan().StartsWith("MZ"u8))
            {
                if (!includeTail) return new(extension, sizeBucket, MzMarker);
                PeImageLayout layout = PeImageLayout.Inspect(source);
                if (!layout.HasValidHeader || layout.RawSectionEnd is <= 0 || layout.RawSectionEnd >= length)
                    return new(extension, sizeBucket, MzMarker);
                byte[] overlay = ReadPeOverlayClue(source, layout.RawSectionEnd);
                return new(extension, sizeBucket, MzMarker, OverlayOffsetBucket: GetSizeBucket(layout.RawSectionEnd),
                    OverlaySizeBucket: GetSizeBucket(length - layout.RawSectionEnd), OverlayHeadHex: TechnicalHex(overlay));
            }
            if (extension == ".exe" || TechnicalHex(head) is not { } header) return null;
            string? tail = includeTail && length >= MagicTailBytes
                ? TechnicalHex(ReadClue(source, length - MagicTailBytes, MagicTailBytes)) : null;
            return new(extension, sizeBucket, header, tail);
        }
        catch (Exception error) when (IsFileUnavailable(error)) { return null; }
    }

    private static byte[] ReadClue(Stream source, long offset, int maxBytes)
    {
        source.Position = offset;
        byte[] bytes = new byte[(int)Math.Min(maxBytes, source.Length - offset)];
        source.ReadExactly(bytes);
        return bytes;
    }

    private static byte[] ReadPeOverlayClue(Stream source, long sectionEnd)
    {
        source.Position = 0;
        using var pe = new PEReader(source, PEStreamOptions.LeaveOpen, (int)Math.Min(source.Length, int.MaxValue));
        var certificate = pe.PEHeaders.PEHeader?.CertificateTableDirectory;
        // In PE files the certificate directory address is a file offset. It is not part of an archive overlay sample.
        if (certificate is { Size: > 0, RelativeVirtualAddress: > 0 } signature &&
            signature.RelativeVirtualAddress < sectionEnd + MagicHeadBytes &&
            (long)signature.RelativeVirtualAddress + signature.Size > sectionEnd) return [];
        return ReadClue(source, sectionEnd, MagicHeadBytes);
    }

    private static string GetSizeBucket(long bytes) => bytes switch
    {
        < 64 * 1024 => "<64KB", < 1024 * 1024 => "64KB-1MB", < 16 * 1024 * 1024 => "1MB-16MB",
        < 64 * 1024 * 1024 => "16MB-64MB", < 256 * 1024 * 1024 => "64MB-256MB", <= 1024 * 1024 * 1024 => "256MB-1GB", _ => ">1GB"
    };

    private static string? TechnicalHex(ReadOnlySpan<byte> bytes) => bytes.Length >= 4 && IsTechnicalBytes(bytes, rejectShortText: true)
        ? Convert.ToHexStringLower(bytes) : null;

    private static bool IsTechnicalBytes(ReadOnlySpan<byte> bytes, bool rejectShortText)
    {
        if (IsMediaOrScript(bytes) || ContainsEncodedPrivateText(Encoding.Latin1.GetString(bytes))) return false;
        // Known format identifiers can be longer than the text-run limit. The remainder still has to pass screening.
        foreach (byte[] magic in PublicArchiveMagic)
            if (bytes.StartsWith(magic)) { bytes = bytes[magic.Length..]; break; }

        if (HasTextRun(Encoding.Latin1.GetString(bytes), multibyte: false, asciiLimit: rejectShortText ? 3 : 8) ||
            HasTextRun(Encoding.UTF8.GetString(bytes), multibyte: true))
            return false;
        for (int start = 0; start < Math.Min(2, bytes.Length); start++)
        {
            foreach (Encoding encoding in new[] { Encoding.Unicode, Encoding.BigEndianUnicode })
            {
                string text = encoding.GetString(bytes[start..]);
                if (ContainsEncodedPrivateText(text) || HasTextRun(text, multibyte: true, wide: true)) return false;
            }
        }
        return !HasTextRun(TelemetryJapanese.GetString(bytes), multibyte: true, japanese: true);
    }

    private static bool ContainsEncodedPrivateText(string value) => ContainsPrivateText(value) ||
        RelativePathPattern.IsMatch(value) || FilenamePattern.IsMatch(value);

    private static readonly Encoding TelemetryJapanese = Encoding.GetEncoding(DataJson.Japanese.CodePage, EncoderFallback.ReplacementFallback,
        new DecoderReplacementFallback("\ufffd"));
    private static readonly byte[][] PublicArchiveMagic =
    [
        "BURIKO ARC20"u8.ToArray(), "PackFile    "u8.ToArray(), "UnityFS"u8.ToArray(), "UnityWeb"u8.ToArray(),
        "UnityRaw"u8.ToArray(), "RPA-3.0"u8.ToArray(), "RPA-2.0"u8.ToArray(), "NEKOPACK"u8.ToArray()
    ];

    private static bool HasTextRun(string text, bool multibyte, bool japanese = false, bool wide = false, int asciiLimit = 8)
    {
        int ascii = 0, letters = 0, syllabic = 0, nonAscii = 0, previousAlphabet = 0;
        foreach (char value in text)
        {
            ascii = value is >= ' ' and <= '~' ? ascii + 1 : 0;
            if (ascii >= asciiLimit) return true;
            if (!multibyte) continue;
            if (char.IsLetterOrDigit(value) || value is ' ' or '\u3000' or '\u3001' or '\u3002')
            {
                if (wide)
                {
                    int alphabet = value is >= '\u3000' and <= '\u30ff' or >= '\u3400' and <= '\u9fff' ? 1 : (value >> 8) + 2;
                    if (alphabet != previousAlphabet) letters = syllabic = nonAscii = 0;
                    previousAlphabet = alphabet;
                }
                letters++;
                if (value >= 0x80) nonAscii++;
                if (value is >= '\u3041' and <= '\u30ff') syllabic++;
                if (japanese ? letters >= 6 && syllabic >= 2 : letters >= 6 && nonAscii >= 4) return true;
            }
            else letters = syllabic = nonAscii = 0;
        }
        return false;
    }

    private static bool IsMediaOrScript(ReadOnlySpan<byte> bytes) =>
        bytes.StartsWith(new byte[] { 0x89, 0x50, 0x4e, 0x47 }) ||
        bytes.StartsWith(new byte[] { 0xff, 0xd8, 0xff }) || bytes.StartsWith("GIF8"u8) || bytes.StartsWith("BM"u8) ||
        bytes.StartsWith("DDS "u8) || bytes.StartsWith("TLG"u8) || bytes.StartsWith("8BPS"u8) || bytes.StartsWith("RIFF"u8) ||
        bytes.StartsWith("OggS"u8) || bytes.StartsWith("fLaC"u8) || bytes.StartsWith("ID3"u8) || bytes.StartsWith("FSB"u8) ||
        bytes.StartsWith("FORM"u8) || bytes.StartsWith("BIK"u8) || bytes.StartsWith(new byte[] { 0x1a, 0x45, 0xdf, 0xa3 }) ||
        (bytes.Length >= 8 && bytes.Slice(4, 4).SequenceEqual("ftyp"u8)) || bytes.StartsWith("YSTB"u8) || bytes.StartsWith("YSTL"u8) ||
        bytes.StartsWith("BurikoCompiledScript"u8) || bytes.StartsWith("RENPY RPC2"u8) || bytes.StartsWith("\u001bLua"u8) ||
        bytes.StartsWith("%PDF"u8) || bytes.StartsWith("#!"u8) || bytes.StartsWith("<?xml"u8) ||
        bytes.StartsWith(new byte[] { 0xef, 0xbb, 0xbf }) || bytes.StartsWith(new byte[] { 0xff, 0xfe }) ||
        bytes.StartsWith(new byte[] { 0xfe, 0xff });
}
