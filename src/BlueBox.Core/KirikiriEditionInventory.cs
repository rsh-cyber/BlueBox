using System.Buffers.Binary;
using System.Reflection.PortableExecutable;
using System.Security.Cryptography;
using System.Text;

namespace BlueBox.Core;

public sealed record KirikiriEditionReport(string SelectedRoot, string ResolvedRoot, string EditionId, string MainArchitecture,
    KirikiriProgram[] Programs, KirikiriPackage[] Packages, KirikiriPeripheral[] Peripheral, string[] Clues,
    CompatibilityEntry[] CompatibilityLeads, bool CompatibilitySkipped, string RecommendedRoute, string[] BlockedPackages, string[] Warnings)
{
    // Static findings are neither an authorization nor evidence that the member was decoded.
    public string[] DeferredPackages { get; init; } = [];
    public string? SampleManifestSha256 { get; init; }
    public int StaticCandidateCount => BlockedPackages.Length + DeferredPackages.Length;
    public string[] ApprovablePackages { get; init; } = [];
    public int ApprovableCount => ApprovablePackages.Length;
    public string? SandboxDiagnostic { get; init; }
    public string TrustedRoute => ApprovableCount > 0 ? "sandbox-eligible" :
        RecommendedRoute == "normal-readonly" ? "normal-readonly" : "review-required";
    public string Guidance => TrustedRoute switch
    {
        "sandbox-eligible" => "存在可申请的沙箱范围，请先核对包和来源，尚未授权。",
        "normal-readonly" when DeferredPackages.Length > 0 => "文件较大，提取时核验。请先常规提取并检查逐项结果，无需为此申请沙箱。",
        "normal-readonly" => "请先使用常规提取。",
        _ => "未找到可申请的沙箱范围。请核对发行版、文件完整性和静态检查结果。"
    };
    internal string AgentHint()
    {
        var stages = Packages.Where(p => BlockedPackages.Contains(p.RelativePath))
            .GroupBy(p => p.Stage).Select(g => $"{g.Key} × {g.Count()}（{g.First().RelativePath}）");
        string blocked = BlockedPackages.Length == 0 ? "" : " · 受阻 " + string.Join("、", stages);
        string deferred = DeferredPackages.Length == 0 ? "" : " · 待提取核验 " + string.Join("、", DeferredPackages);
        return $"Kirikiri 发行版 editionId {EditionId} · {MainArchitecture} · 静态待核 {StaticCandidateCount} 包" +
            $" · 可申请沙箱 {ApprovableCount} 包{blocked}{deferred} · {Guidance}";
    }
}
public sealed record KirikiriProgram(string RelativePath, string Role, string Architecture, long Bytes, string? Sha256,
    bool HasSignature, string? FileVersion, string? ProductVersion, string? ProductName, string? CompanyName);
public sealed record KirikiriPackage(string RelativePath, string Role, long Bytes, string QuickFingerprint, string? Sha256,
    bool HasSignature, string Family, int Entries, int ProtectedEntries, bool DirectoryReadable, string? OfficialProfile,
    string Stage, string Evidence)
{
    public bool DeferredByBudget { get; init; }
}
public sealed record KirikiriPeripheral(string RelativePath, string Role);

/// <summary>Static, official-only evidence. Neither prior scans nor title matches participate in routing.</summary>
public static class KirikiriEditionInventory
{
    private const int MaxEntries = 16384;
    private const int MaxPrograms = 512;
    private const int MaxPackages = 256;
    private const long MaxProgramBytes = 64L << 20;

    public static KirikiriEditionReport Inspect(string sourceRoot, bool hash = false, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        string selected = AgentPaths.Input(sourceRoot, directory: true);
        BlindRoundPaths.Current?.CheckInput(selected);
        string root = selected;
        var warnings = new List<string>();
        var programs = new List<KirikiriProgram>();
        var packages = new List<KirikiriPackage>();
        var peripheral = new List<KirikiriPeripheral>();
        var clues = new List<string>();
        long remaining = 256L << 20;
        int entriesLeft = MaxEntries;
        bool incomplete = false;

        FileSystemInfo[] ListDirectory(string path)
        {
            AgentPaths.Input(path, directory: true);
            BlindRoundPaths.Current?.CheckInput(path);
            var items = new List<FileSystemInfo>();
            foreach (var entry in new DirectoryInfo(path).EnumerateFileSystemInfos())
            {
                token.ThrowIfCancellationRequested();
                if (--entriesLeft < 0) throw new InvalidDataException($"目录超过 {MaxEntries} 项，请缩小盘点范围。");
                if (entry.Attributes.HasFlag(FileAttributes.ReparsePoint))
                {
                    warnings.Add($"跳过重解析点 {Path.GetRelativePath(selected, entry.FullName)}。");
                    incomplete = true;
                    continue;
                }
                items.Add(entry);
            }
            return items.OrderBy(e => e.Name, StringComparer.OrdinalIgnoreCase).ThenBy(e => e.Name, StringComparer.Ordinal).ToArray();
        }

        // Only promote a unique direct child. Never visit backup, save, redistribution or plugin folders as games.
        string selectedRole = DirectoryRole(Path.GetFileName(root));
        bool excluded = selectedRole is "backup" or "save" or "plugin";
        if (excluded)
        {
            peripheral.Add(new(Path.GetFileName(root), selectedRole));
            warnings.Add("所选目录为备份、存档或插件目录，未当作游戏运行目录。");
        }
        var items = excluded ? [] : ListDirectory(root);
        if (!items.OfType<FileInfo>().Any(f => IsXp3(f) || ProgramRole(f, false) is "main-executable" or "crack-or-loader"))
        {
            var children = items.OfType<DirectoryInfo>().Where(d => DirectoryRole(d.Name) == "directory").ToArray();
            if (children.Length == 1)
            {
                var childItems = ListDirectory(children[0].FullName);
                if (childItems.OfType<FileInfo>().Any(IsXp3))
                {
                    root = children[0].FullName;
                    items = childItems;
                }
            }
            else if (children.Length > 1) warnings.Add("存在多个子目录，请直接选择游戏运行目录。");
        }

        using var identity = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        void Record(string name, string role, long length, string kind, string digest)
        {
            // The separator cannot occur in a path. Length is invariant and paths are relative to the resolved install.
            string normalized = name.Normalize(NormalizationForm.FormC).ToUpperInvariant();
            identity.AppendData(Encoding.UTF8.GetBytes(FormattableString.Invariant($"{normalized}\0{role}\0{length}\0{kind}\0{digest}\0")));
        }

        void Visit(FileSystemInfo[] members, bool plugin)
        {
            var files = members.OfType<FileInfo>().Select(f => f.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var member in members)
            {
                token.ThrowIfCancellationRequested();
                string name = Path.GetRelativePath(root, member.FullName).Replace('\\', '/');
                string lower = member.Name.ToLowerInvariant();
                if (!plugin && IsClue(lower)) clues.Add(name);
                if (member is DirectoryInfo directory)
                {
                    string role = DirectoryRole(lower);
                    if (!plugin && role == "plugin") Visit(ListDirectory(directory.FullName), true);
                    else peripheral.Add(new(name, role));
                    continue;
                }
                var file = (FileInfo)member;
                bool signed = files.Contains(file.Name + ".sig");
                string? programRole = ProgramRole(file, plugin);
                bool xp3 = !plugin && IsXp3(file);
                string packageRole = lower.StartsWith("patch", StringComparison.Ordinal) ? "patch" :
                    lower is "startup.xp3" or "system.xp3" ? "auxiliary" : "primary";
                bool companion = !plugin && lower.EndsWith(".pck", StringComparison.Ordinal) && IsClue(lower);
                if (!xp3 && programRole == null && !companion)
                {
                    peripheral.Add(new(name, FileRole(file)));
                    continue;
                }
                if (xp3 && packages.Count >= MaxPackages || programRole != null && programs.Count >= MaxPrograms)
                    throw new InvalidDataException("XP3 或程序数量超过盘点上限，请选择单个游戏目录。");
                string path = AgentPaths.SourceMember(root, name, allowAbsolute: false);
                try
                {
                    using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
                    if (xp3)
                    {
                        var probe = Xp3Archive.InspectEdition(path, token);
                        if (probe is not { Family: "malformed", Stage: "directory-unreadable" } || !IsPeImage(input))
                        {
                            string quick = Fingerprint(input);
                            string? full = hash ? Digest(input, token) : null;
                            packages.Add(new(name, packageRole, input.Length, quick, full, signed, probe.Family, probe.Entries,
                                probe.ProtectedEntries, probe.DirectoryReadable, probe.OfficialProfile, probe.Stage, probe.Evidence)
                                { DeferredByBudget = probe.DeferredByBudget });
                            Record(name, packageRole, input.Length, probe.Family, quick);
                            continue;
                        }
                        if (programs.Count >= MaxPrograms)
                            throw new InvalidDataException("程序数量超过盘点上限，请选择单个游戏目录。");
                        xp3 = false;
                        programRole = "patch-companion";
                        warnings.Add($"{name} 实为 PE 程序模块，已从 XP3 封包清单排除。");
                    }
                    if (programRole != null)
                    {
                        string? digest = null;
                        if (input.Length <= Math.Min(remaining, MaxProgramBytes))
                        {
                            remaining -= input.Length;
                            digest = Digest(input, token);
                        }
                        else warnings.Add($"{name} 超过程序摘要预算，仅使用快速指纹。");
                        var program = InspectProgram(input, name, programRole, digest, signed, warnings, token);
                        programs.Add(program);
                        Record(name, programRole, input.Length, program.Architecture, digest ?? Fingerprint(input));
                    }
                    else
                    {
                        peripheral.Add(new(name, "patch-companion"));
                        Record(name, "patch-companion", input.Length, "pck", Fingerprint(input));
                    }
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                {
                    incomplete = true;
                    warnings.Add($"{name} 读取失败，发行版证据不完整。");
                    if (xp3)
                        packages.Add(new(name, packageRole,
                            file.Length, "", null, signed, "malformed", 0, 0, false, null,
                            error is FileNotFoundException ? "missing-or-empty" : "directory-unreadable", "无法打开或完整读取文件"));
                }
            }
        }
        Visit(items, false);
        string id = Convert.ToHexString(identity.GetHashAndReset().AsSpan(0, 16));
        var deferred = packages.Where(p => p is { Family: "yuz:", Stage: "profile-unverified", DirectoryReadable: true,
            DeferredByBudget: true, OfficialProfile: null } && packages.Any(peer =>
                peer.Family == p.Family && peer.Stage == "official-profile-matched")).ToArray();
        var blocked = packages.Where(p => p.Stage is not ("plain-readable" or "official-profile-matched") &&
            !deferred.Contains(p)).ToArray();
        if (!packages.Any(p => p.Role == "primary"))
        {
            incomplete = true;
            warnings.Add("未找到主体 XP3，请核对所选运行目录。");
        }
        string route = incomplete || blocked.Any(p => p.Stage is "directory-unreadable" or "missing-or-empty")
            ? "incomplete-or-ambiguous" : blocked.Length > 0 ? "co-extract-candidate" : "normal-readonly";
        bool blind = BlindTestMode.IsActive;
        string? manifest = blind || incomplete ? null : ManifestDigest(packages);
        var report = new KirikiriEditionReport(selected, root, id, MainArchitecture(programs), [.. programs], [.. packages], [.. peripheral], [.. clues],
            blind ? [] : Leads(root, programs, manifest), blind, route, blocked.Select(p => p.RelativePath).ToArray(), [.. warnings])
            { DeferredPackages = deferred.Select(p => p.RelativePath).ToArray(), SampleManifestSha256 = manifest };
        if (blocked.Length == 0) return report;
        bool eligible = CoHxPlan.CanPreview(report, token, out string? diagnostic);
        return report with
        {
            SandboxDiagnostic = diagnostic,
            ApprovablePackages = eligible ? packages.Where(CoHxPlan.Eligible).Select(p => p.RelativePath).ToArray() : []
        };
    }

    private static string DirectoryRole(string name)
    {
        if (name.Equals("plugin", StringComparison.OrdinalIgnoreCase)) return "plugin";
        if (name.Equals("save", StringComparison.OrdinalIgnoreCase) || name.Equals("saves", StringComparison.OrdinalIgnoreCase) ||
            name.StartsWith("savedata", StringComparison.OrdinalIgnoreCase) || name.Contains("存档")) return "save";
        if (ScanInventory.IsBackupDirectory(name) || name.Contains("备份") || name.Contains("備份")) return "backup";
        if (name.Contains("补丁") || name.Contains("補丁") || ScanInventory.SkipDirectory(name)) return "distribution";
        return "directory";
    }

    private static bool IsXp3(FileInfo file) => file.Extension.Equals(".xp3", StringComparison.OrdinalIgnoreCase);

    // Ordinary scan and previously saved package lists must apply the same test as edition inventory.
    internal static bool IsXp3Program(string path, Func<int, bool>? reserveProbe = null)
    {
        if (!Path.GetExtension(path).Equals(".xp3", StringComparison.OrdinalIgnoreCase)) return false;
        try
        {
            using var input = File.OpenRead(path);
            return IsPeImage(input, reserveProbe);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return false; }
    }

    private static bool IsPeImage(FileStream input, Func<int, bool>? reserveProbe = null)
    {
        try
        {
            // A valid header alone can describe truncated sections. Require the complete raw layout.
            var layout = PeImageLayout.Inspect(input, reserveProbe);
            if (!layout.HasValidHeader || layout.RawSectionEnd <= 0 || input.Length > int.MaxValue) return false;
            input.Position = 0;
            using var reader = new PEReader(input, PEStreamOptions.LeaveOpen, (int)input.Length);
            var headers = reader.PEHeaders;
            var coff = headers.CoffHeader;
            if ((coff.Characteristics & Characteristics.ExecutableImage) == 0 || headers.PEHeader is not { } image ||
                image.SizeOfHeaders < (long)headers.PEHeaderStartOffset + coff.SizeOfOptionalHeader + 40L * coff.NumberOfSections ||
                image.SizeOfImage < image.SizeOfHeaders || image.FileAlignment <= 0 || image.SectionAlignment <= 0 ||
                (uint)image.AddressOfEntryPoint >= image.SizeOfImage ||
                (coff.Machine, image.Magic) is not ((Machine.I386 or Machine.ArmThumb2, PEMagic.PE32) or
                    (Machine.Amd64 or Machine.Arm64, PEMagic.PE32Plus))) return false;
            foreach (var section in headers.SectionHeaders)
                if ((uint)section.VirtualAddress + (long)(uint)section.VirtualSize > image.SizeOfImage) return false;

            // Keep mixed PE + XP3 sources visible, including alignment padding before the XP3 header.
            if (input.Length == layout.RawSectionEnd) return true;
            // An unexamined tail is not proof that this is a standalone module.
            long tail = input.Length - layout.RawSectionEnd;
            if (tail is < 0 or > 65536 || reserveProbe?.Invoke((int)tail) == false) return false;
            Span<byte> overlay = new byte[(int)tail];
            input.Position = layout.RawSectionEnd;
            input.ReadExactly(overlay);
            ReadOnlySpan<byte> xp3 = [0x58, 0x50, 0x33, 13, 10, 32, 10, 26, 0x8b, 0x67, 1];
            return overlay.IndexOf(xp3) < 0;
        }
        catch (Exception error) when (error is BadImageFormatException or EndOfStreamException or ArgumentOutOfRangeException or OverflowException)
        {
            return false;
        }
    }

    private static bool IsClue(string lower) => lower.StartsWith("patch", StringComparison.Ordinal) ||
        lower.StartsWith("chs", StringComparison.Ordinal) || lower.StartsWith("cht", StringComparison.Ordinal) ||
        lower.Contains("汉化") || lower.Contains("漢化") || lower.Contains("中文") || lower.Contains("补丁") ||
        lower.Contains("版本") || lower.Contains("version") || lower.Contains("日文") || lower.Contains("language");

    private static bool Uninstaller(string name) => name.StartsWith("unins", StringComparison.OrdinalIgnoreCase) ||
        name.Contains("卸载") || name.Contains("アンインストール");

    private static string FileRole(FileInfo file) => file.Extension.ToLowerInvariant() switch
    {
        ".sig" => "signature",
        ".txt" or ".htm" or ".html" or ".md" or ".pdf" => "documentation",
        ".exe" when Uninstaller(file.Name) => "uninstaller",
        _ when GameScanner.IsDiscImage(file.FullName) => "disc-image",
        _ => "other"
    };

    private static string? ProgramRole(FileInfo file, bool plugin)
    {
        string ext = file.Extension.ToLowerInvariant();
        if (ext is not (".exe" or ".dll" or ".tpm" or ".tjs2plugin") || Uninstaller(file.Name)) return null;
        if (plugin) return "plugin";
        string lower = file.Name.ToLowerInvariant();
        if (lower.Contains("crack") || lower.Contains("loader") || lower.Contains("launcher")) return "crack-or-loader";
        if (lower == "version.dll" || IsClue(lower)) return "patch-companion";
        return ext == ".exe" ? "main-executable" : "plugin";
    }

    private static KirikiriProgram InspectProgram(FileStream input, string name, string role, string? digest,
        bool signed, List<string> warnings, CancellationToken token)
    {
        string architecture = "unknown";
        Dictionary<string, string>? version = null;
        try
        {
            input.Position = 0;
            if (!PeImageLayout.Inspect(input).HasValidHeader) throw new BadImageFormatException();
            input.Position = 0;
            using var reader = new PEReader(input, PEStreamOptions.LeaveOpen, (int)Math.Min(input.Length, int.MaxValue));
            var headers = reader.PEHeaders;
            architecture = headers.CoffHeader.Machine switch { Machine.I386 => "x86", Machine.Amd64 => "x64", _ => "unknown" };
            var notes = new List<string>();
            if (headers.PEHeader is { } pe)
                version = AgentPeInspector.ReadVersionInfo(input, headers, input.Length, pe.ResourceTableDirectory, notes, token);
            warnings.AddRange(notes.Select(note => $"{name} {note}"));
        }
        catch (Exception error) when (error is BadImageFormatException or IOException or ArgumentOutOfRangeException or OverflowException)
        {
            warnings.Add($"{name} 未读到有效的 PE 头或版本资源。");
        }
        return new(name, role, architecture, input.Length, digest, signed, version?.GetValueOrDefault("fileVersion"),
            version?.GetValueOrDefault("productVersion"), version?.GetValueOrDefault("productName"), version?.GetValueOrDefault("companyName"));
    }

    private static string MainArchitecture(List<KirikiriProgram> programs)
    {
        var mains = programs.Where(p => p.Role == "main-executable").ToArray();
        var candidates = mains.Length == 0
            ? programs.Where(p => p.Role == "crack-or-loader" && p.RelativePath.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            : mains.Any(p => p.HasSignature) ? mains.Where(p => p.HasSignature) : mains;
        var architectures = candidates.Select(p => p.Architecture).Distinct().ToArray();
        return architectures.Length == 1 ? architectures[0] : "unknown";
    }

    // Stable across renamed install folders. This is the TASK-109 static inventory,
    // not a content hash and never an input to the scanner or the sandbox policy.
    internal static string ManifestDigest(IEnumerable<KirikiriPackage> packages)
    {
        var rows = packages.Select(p => FormattableString.Invariant(
            $"{p.RelativePath.ToUpperInvariant()}|{p.Bytes}|{p.Entries}|{p.ProtectedEntries}")).Order(StringComparer.Ordinal);
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join("\n", rows))));
    }

    internal static CompatibilityEntry[] Leads(string root, List<KirikiriProgram> programs, string? manifest)
    {
        static string TitleKey(string text) => new(text.Normalize(NormalizationForm.FormKC)
            .Where(char.IsLetterOrDigit).Select(char.ToUpperInvariant).ToArray());
        string[] titles = programs.Where(p => p.Role is "main-executable" or "crack-or-loader")
            .Select(p => p.ProductName).Append(Path.GetFileName(root)).OfType<string>()
            .Select(TitleKey).ToArray();
        // Permit full titles and known alternate titles only. Vendor, file, broad
        // franchise and format aliases remain available for manual search.
        bool MatchesTitle(CompatibilityEntry entry) => entry.Aliases
            .Where(a => a is "天使纷扰" or "天使嚣嚣" or "サノバウィッチ").Prepend(entry.Title)
            .Select(TitleKey).Any(key => key.Length >= 3 && titles.Any(t => t.Contains(key, StringComparison.Ordinal)));
        return CompatibilityLibrary.Search("Kirikiri", 100)
            .Select(e => e with { Match = manifest != null && manifest == e.SampleManifestSha256
                ? "manifest-match" : "title-lead" })
            .Where(e => e.Match == "manifest-match" || MatchesTitle(e))
            .OrderByDescending(e => e.Match == "manifest-match").ToArray();
    }

    private static string Fingerprint(FileStream input)
    {
        // For short files the head and tail deliberately overlap. The byte length is a signed LE Int64.
        int count = (int)Math.Min(input.Length, 65536);
        byte[] bytes = new byte[count * 2 + sizeof(long)];
        input.Position = 0;
        input.ReadExactly(bytes.AsSpan(0, count));
        input.Position = input.Length - count;
        input.ReadExactly(bytes.AsSpan(count, count));
        BinaryPrimitives.WriteInt64LittleEndian(bytes.AsSpan(count * 2), input.Length);
        return Convert.ToHexString(SHA256.HashData(bytes));
    }

    private static string Digest(FileStream input, CancellationToken token)
    {
        input.Position = 0;
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[65536];
        int read;
        while ((read = input.Read(buffer)) != 0)
        {
            token.ThrowIfCancellationRequested();
            sha.AppendData(buffer, 0, read);
        }
        return Convert.ToHexString(sha.GetHashAndReset());
    }
}
