using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace BlueBox.Core;

public static class DynamicPortraitModels
{
    public const string Category = "动态立绘模型";
    internal const string LooseSourceFormat = "散装动态立绘";
    private const int Revision = 3;
    private const int MaxJsonBytes = 1024 * 1024;
    private const int MaxPreviewBytes = 32 * 1024 * 1024;
    private const string PreviewRole = "默认姿态预览";
    private const string ModernManifest = ".model3.json";
    private const string LegacyManifest = ".model.json";
    private const string BytesExtension = ".bytes";
    private static readonly StringComparer Paths = StringComparer.OrdinalIgnoreCase;
    private static readonly JsonDocumentOptions JsonLimits = new() { MaxDepth = 24, AllowDuplicateProperties = false };
    private static readonly Encoding StrictUtf8 = new UTF8Encoding(false, true);

    private sealed record Source(AssetRecord Asset, string Scope, string Path);
    private sealed record Member(AssetRecord Asset, string Relative, string Role);
    private sealed record Model(AssetRecord Primary, string Name, string Evidence, DynamicPortraitSummary Summary, IReadOnlyList<Member> Members);

    internal static bool Discover(ProjectSession project, CancellationToken token)
    {
        var models = FindCubism(project.Root, project.Assets, token).Concat(FindEmote(project, token))
            .OrderBy(model => model.Primary.Id, Paths).ThenBy(model => model.Primary.Id, StringComparer.Ordinal).ToArray();
        var memberships = new Dictionary<AssetRecord, List<DynamicPortraitMembership>>();
        var groups = AllocateGroups(project.Root, models);
        foreach (var model in models)
        {
            token.ThrowIfCancellationRequested();
            foreach (var member in model.Members)
            {
                if (!memberships.TryGetValue(member.Asset, out var current)) memberships.Add(member.Asset, current = []);
                bool primary = ReferenceEquals(model.Primary, member.Asset);
                current.Add(new(model.Primary.Id, groups[model], member.Role, member.Relative,
                    primary ? model.Evidence : $"{model.Summary.Format} · {member.Role} · {member.Relative}", primary ? model.Summary : null));
            }
        }

        bool changed = false;
        foreach (var asset in project.Assets)
        {
            token.ThrowIfCancellationRequested();
            memberships.TryGetValue(asset, out var current);
            if (SameMemberships(asset.DynamicPortraits, current)) continue;
            asset.DynamicPortraits = current;
            changed = true;
        }
        project.Document.DynamicPortraitRevision = Revision;
        return changed;
    }

    internal static void AttachLooseSources(ScanInventory scan)
    {
        if (!scan.Files.Any(file => MocType(file.Name) != null)) return;
        var loose = new List<AssetRecord>();
        foreach (var file in scan.Files)
        {
            scan.Token.ThrowIfCancellationRequested();
            if (!HasReferencedExtension(file.Name)) continue;
            string path = Path.GetRelativePath(scan.Selected, file.Path);
            loose.Add(new() { Id = path, Package = path, Name = file.Name, RawPath = file.Path, DecodedSize = file.Length });
        }

        var games = scan.Report.Candidates;
        var claims = new Dictionary<GameCandidate, HashSet<string>>();
        foreach (var model in FindCubism(scan.Selected, loose, scan.Token).OrderBy(model => model.Primary.Id, Paths))
        {
            scan.Token.ThrowIfCancellationRequested();
            // A texture subdirectory may already have its own generic-media candidate. Use the
            // smallest existing root that contains every member referenced by the model instead.
            var game = games.Where(candidate => model.Members.All(member => SafeFiles.Within(member.Asset.RawPath, candidate.Root)))
                .OrderByDescending(candidate => candidate.Root.Length).ThenByDescending(candidate => candidate.Score).FirstOrDefault();
            if (game == null)
            {
                string folder = Path.GetDirectoryName(model.Primary.RawPath)!;
                game = new()
                {
                    Root = folder, Title = Path.GetFileName(folder), Engine = LooseSourceFormat, EngineId = "catalog-archives",
                    Confidence = "confirmed", CanExtract = true, Score = 3050, TotalFiles = model.Members.Count,
                    Capability = "核验模型文件与它明确引用的散装资源。"
                };
                games.Insert(0, game);
            }
            if (!claims.TryGetValue(game, out var claimed))
            {
                var entrances = new[] { game }.Concat(game.AdditionalEntrances);
                claims.Add(game, claimed = entrances.SelectMany(entrance => entrance.Packages.Concat(entrance.IndependentSources.Keys)
                    .Concat(entrance.LooseVideos).Concat(entrance.LooseScenarios)
                    .Concat(entrance.ProtectedFiles.Select(path => Path.GetFullPath(path, entrance.Root)))).ToHashSet(Paths));
            }
            foreach (var member in model.Members)
                if (claimed.Add(member.Asset.RawPath) && game.IndependentSources.TryAdd(member.Asset.RawPath, LooseSourceFormat))
                    game.EstimatedEntries++;
        }
    }

    private static IEnumerable<Model> FindCubism(string root, IReadOnlyList<AssetRecord> assets, CancellationToken token)
    {
        if (!assets.Any(asset => MocType(MemberName(asset)) != null)) yield break;
        var index = new SourceIndex();
        var manifests = new List<Source>();
        var binaries = new List<Source>();
        foreach (var asset in assets)
        {
            token.ThrowIfCancellationRequested();
            if (asset.ParentResource != null || asset.Error.Length > 0 || asset.RawPath.Length == 0 || !HasReferencedExtension(MemberName(asset))) continue;
            var source = Locate(root, asset);
            if (source == null) continue;
            index.Add(source.Path, source);
            if (asset.UnityClassId == 49 && source.Path.EndsWith(BytesExtension, StringComparison.OrdinalIgnoreCase))
                index.Add(WithoutBytes(source.Path), source);
            if (ManifestType(source.Path) != null) manifests.Add(source);
            if (MocType(source.Path) != null) binaries.Add(source);
        }

        var paired = new HashSet<AssetRecord>();
        foreach (var manifest in manifests)
        {
            token.ThrowIfCancellationRequested();
            if (!index.Unique(manifest)) continue;
            Model model;
            try { model = ReadCubism(root, manifest, index, token); }
            catch (Exception ex) when (Unreadable(ex) || ex is InvalidOperationException) { continue; }
            foreach (var member in model.Members.Where(member => member.Role == Live2DModelManifest.BinaryRole)) paired.Add(member.Asset);
            yield return model;
        }

        foreach (var binary in binaries)
        {
            token.ThrowIfCancellationRequested();
            if (paired.Contains(binary.Asset) || !index.Unique(binary)) continue;
            int version;
            try { version = ReadMoc(root, binary.Asset, MocType(binary.Path) == true); }
            catch (Exception ex) when (Unreadable(ex)) { continue; }
            string format = CubismFormat(MocType(binary.Path) == true, version);
            string leaf = Leaf(WithoutBytes(binary.Path));
            yield return new(binary.Asset, Path.GetFileNameWithoutExtension(leaf), $"{format} · {binary.Path} · 模型二进制头部及版本",
                new(format, version, 0, 0, 0, [leaf]), [new(binary.Asset, leaf, Live2DModelManifest.BinaryRole)]);
        }
    }

    private static Model ReadCubism(string root, Source origin, SourceIndex index, CancellationToken token)
    {
        bool modern = ManifestType(origin.Path) == true;
        using var json = ReadJson(root, origin.Asset);
        var manifest = Live2DModelManifest.Read(json.RootElement, modern);
        string leaf = Leaf(WithoutBytes(origin.Path));
        string directory = origin.Path[..(origin.Path.LastIndexOf('/') + 1)];
        var members = new Dictionary<string, Member>(Paths) { [leaf] = new(origin.Asset, leaf, "模型清单") };
        int version = 0;
        foreach (var reference in manifest.References)
        {
            token.ThrowIfCancellationRequested();
            string relative = ModelReference(root, reference.Path);
            var target = index.Get(origin.Scope, directory + relative) ?? throw MissingReference();
            if (members.TryGetValue(relative, out var prior))
            {
                if (prior.Asset != target.Asset || prior.Relative != relative || prior.Role != reference.Role) throw MissingReference();
                continue;
            }
            if (reference.Role == Live2DModelManifest.BinaryRole) version = ReadMoc(root, target.Asset, modern);
            else if (reference.Role == Live2DModelManifest.AtlasRole) _ = ReadPngSize(root, target.Asset);
            else
            {
                using var file = Open(root, target.Asset);
            }
            members.Add(relative, new(target.Asset, relative, reference.Role));
        }
        RequireCompatibleLayout(members.Values);
        string suffix = modern ? ModernManifest : LegacyManifest;
        string name = leaf.Length > suffix.Length ? leaf[..^suffix.Length] : Path.GetFileNameWithoutExtension(Leaf(WithoutBytes(manifest.Moc)));
        string format = CubismFormat(modern, version);
        string evidence = $"{format} · {origin.Path} · 模型头及 {members.Count - 1} 个相对引用已核验";
        return new(origin.Asset, name, evidence,
            new(format, version, manifest.Textures, manifest.Motions, manifest.Expressions, members.Keys.ToArray()), [.. members.Values]);
    }

    private static IEnumerable<Model> FindEmote(ProjectSession project, CancellationToken token)
    {
        var parents = project.Assets.Where(asset => asset.ParentResource == null && asset.Error.Length == 0 &&
            (asset.ExternalMediaFormat is "psb" or "lz4" ? asset.Name : MemberName(asset))
                .EndsWith(".psb", StringComparison.OrdinalIgnoreCase))
            .ToLookup(EmoteOwner, Paths);
        var children = project.Assets.Where(asset => asset.ParentResource != null && asset.Error.Length == 0 &&
            (asset.State is PsbResources.ModelMetadataTag or PsbResources.ViewerModelTag or PsbResources.PreviewImageTag ||
             asset.Kind == "image" && asset.Category == "动画纹理"))
            .ToLookup(EmoteMemberOwner, Paths);
        foreach (var group in parents)
        {
            token.ThrowIfCancellationRequested();
            if (group.Count() != 1) continue;
            var descendants = children[group.Key].ToArray();
            if (descendants.Length < 2) continue;
            Model model;
            try { model = ReadEmote(project.Root, group.Single(), descendants, token); }
            catch (Exception ex) when (Unreadable(ex)) { continue; }
            yield return model;
        }
    }

    private static Model ReadEmote(string root, AssetRecord model, IReadOnlyList<AssetRecord> children, CancellationToken token)
    {
        string name = Normalize(root, model.Name);
        string leaf = Leaf(name);
        string childPrefix = name + ".layers/";
        var childrenByName = children.ToLookup(asset => Normalize(root, asset.Name), Paths);
        var sidecar = UniqueChild(childPrefix + PsbResources.ModelMetadataFileName);
        if (sidecar.State != PsbResources.ModelMetadataTag) throw MissingReference();
        using var json = ReadJson(root, sidecar);
        var meta = json.RootElement.Deserialize<PsbModelMetadata>(DataJson.LineOptions) ?? throw MissingReference();
        if (meta.Version is < 2 or > 4 || meta.Textures is not { Length: > 0 and <= 4096 } || meta.Motions == null || meta.Expressions == null)
            throw MissingReference();
        bool wrapped;
        using (var file = Open(root, model))
        {
            Span<byte> header = stackalloc byte[8];
            file.ReadExactly(header);
            wrapped=Lz4Frame.HasMarker(header);
            if (header.StartsWith("PSB\0"u8))
            {
                if (BinaryPrimitives.ReadUInt16LittleEndian(header[4..]) != meta.Version || file.Length < PsbResources.HeaderLength(meta.Version))
                    throw MissingReference();
            }
            else if (!PsbResources.Matches(header, ".psb")) throw MissingReference();
        }
        if (meta.Container != null && (meta.Container != "LZ4" || !wrapped)) throw MissingReference();

        string outputPrefix = leaf + ".layers/";
        var members = new List<Member> { new(model, leaf, "模型二进制"), new(sidecar, outputPrefix + PsbResources.ModelMetadataFileName, "模型元数据") };
        if (meta.ViewerModel != null)
        {
            if (meta.Version != 2 || meta.ViewerModel != PsbResources.ViewerModelFileName) throw MissingReference();
            var viewer = UniqueChild(childPrefix + meta.ViewerModel);
            if (viewer.State != PsbResources.ViewerModelTag) throw MissingReference();
            using var file = Open(root, viewer);
            Span<byte> header = stackalloc byte[8];
            file.ReadExactly(header);
            if (!header.SequenceEqual("PSB\0\u0002\0\0\0"u8) || file.Length < PsbResources.HeaderLength(2)) throw MissingReference();
            members.Add(new(viewer, outputPrefix + meta.ViewerModel, "查看器用 PSB"));
        }
        foreach (var texture in meta.Textures)
        {
            token.ThrowIfCancellationRequested();
            if (texture?.Name is not { } textureName || !textureName.EndsWith(".png", StringComparison.OrdinalIgnoreCase)) throw MissingReference();
            string relative = Normalize(root, textureName);
            var atlas = UniqueChild(childPrefix + relative);
            if (atlas.Kind != "image" || atlas.Category != "动画纹理" || ReadPngSize(root, atlas) != (texture.Width, texture.Height))
                throw MissingReference();
            members.Add(new(atlas, outputPrefix + relative, Live2DModelManifest.AtlasRole));
        }
        string? previewAssetId=null,previewFile=null;
        int? previewWidth=null,previewHeight=null;
        string? skipped=meta.PreviewSkipReason;
        if (meta.Preview is { } generated)
        {
            try
            {
                if (generated.PreviewFile != PsbResources.PreviewImageFileName) throw MissingReference();
                var asset=UniqueChild(childPrefix+generated.PreviewFile);
                if ((asset.Width,asset.Height)!=(generated.Width,generated.Height)) throw MissingReference();
                using var verified=OpenVerifiedPreview(root,asset,null,token);
                previewAssetId=asset.Id;previewFile=outputPrefix+generated.PreviewFile;
                previewWidth=generated.Width;previewHeight=generated.Height;
                members.Add(new(asset,previewFile,PreviewRole));
            }
            catch(Exception ex) when(Unreadable(ex)) { skipped="静态预览文件缺失或未通过完整性核验。"; }
        }
        RequireCompatibleLayout(members);
        string evidence = $"E-mote · {(meta.Container=="LZ4"?"已验证 LZ4 · ":"")}PSB v{meta.Version} 模型索引 · {meta.Textures.Length} 张已展开纹理图集";
        var summary = new DynamicPortraitSummary("E-mote", meta.Version, meta.Textures.Length, meta.Motions.Length, meta.Expressions.Length,
            members.Select(member => member.Relative).ToArray())
        {
            CanvasWidth=meta.CanvasWidth,CanvasHeight=meta.CanvasHeight,PreviewAssetId=previewAssetId,PreviewFile=previewFile,
            PreviewWidth=previewWidth,PreviewHeight=previewHeight,PreviewSkipReason=skipped
        };
        return new(model, Path.GetFileNameWithoutExtension(leaf), evidence, summary, members);

        AssetRecord UniqueChild(string path)
        {
            var candidates = childrenByName[path];
            if (candidates.Count() != 1) throw MissingReference();
            return candidates.Single();
        }
    }

    public static bool IsGeneratedPreview(AssetRecord asset) => asset.Kind=="image" && asset.State==PsbResources.PreviewImageTag;

    public static bool IsPreviewFor(AssetRecord primary,DynamicPortraitMembership membership,AssetRecord preview) =>
        membership.Summary is { Format:"E-mote",PreviewFile: { } file,PreviewWidth: int width,PreviewHeight: int height } summary &&
        IsGeneratedPreview(preview) && Paths.Equals(membership.ModelId,primary.Id) && Paths.Equals(summary.PreviewAssetId,preview.Id) &&
        preview.ParentResource != null && Paths.Equals(EmoteMemberOwner(preview),EmoteOwner(primary)) &&
        (preview.Width,preview.Height)==(width,height) && preview.DynamicPortraits?.Any(member=>member.Role==PreviewRole &&
            Paths.Equals(member.ModelId,primary.Id) && Paths.Equals(member.Group,membership.Group) && Paths.Equals(member.RelativePath,file))==true;

    private static string EmoteOwner(AssetRecord primary) => primary.ExternalMediaFormat is "psb" or "lz4"
        ? "external|" + primary.Id : PsbKey(primary.Package, primary.Name);

    private static string EmoteMemberOwner(AssetRecord child) => child.ExternalParentAssetId is {} owner
        ? "external|" + owner : PsbKey(child.Package, child.ParentResource!);

    public static FileStream OpenVerifiedPreview(string root,AssetRecord asset,AssetRecord? source=null) =>
        OpenVerifiedPreview(root,asset,source,CancellationToken.None);

    public static FileStream OpenVerifiedPreview(string root,AssetRecord asset,AssetRecord? source,CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!IsGeneratedPreview(asset) || asset.Sha256.Length!=64) throw MissingReference();
        if(source!=null)
        {
            using var model=Open(root,source);
            if(source.Sha256.Length!=64 || !Paths.Equals(SafeFiles.HashStream(model,token),source.Sha256))
                throw MissingReference();
        }
        token.ThrowIfCancellationRequested();
        var file=Open(root,asset);
        try
        {
            if(file.Length>MaxPreviewBytes || !Paths.Equals(SafeFiles.HashStream(file,token),asset.Sha256))
                throw MissingReference();
            file.Position=0;
            if(asset.Width is <=0 or >8192 || asset.Height is <=0 or >8192 || (long)asset.Width*asset.Height>8_388_608 ||
                ReadPngSize(file)!=(asset.Width,asset.Height))throw MissingReference();
            token.ThrowIfCancellationRequested();
            file.Position=0;
            return file;
        }
        catch { file.Dispose(); throw; }
    }

    public static string? OrganizedPrimaryPath(string root,DynamicPortraitMembership member)
    {
        try
        {
            string folder=Path.Combine(root,ProjectOrganizer.Folder,Category);
            string file=SafeFiles.Child(folder,member.Group+'/'+member.RelativePath);
            ProjectOrganizer.CheckPath(root,file);
            return File.Exists(file)?file:null;
        }
        catch(Exception ex) when(Unreadable(ex)) { return null; }
    }

    private static string PsbKey(string package, string name) => package.Replace('\\', '/') + '\0' + name.Replace('\\', '/');

    private static Source? Locate(string root, AssetRecord asset)
    {
        try
        {
            string member = Normalize(root, MemberName(asset));
            string package = asset.Package.Replace('\\', '/');
            if (asset.ArchiveIndex is null or 0 && asset.Offset == 0 && asset.ArchiveMember == null && asset.UnityClassId == null &&
                Paths.Equals(Leaf(package), member)) return new(asset, "", Normalize(root, package));
            return new(asset, package, member);
        }
        catch (Exception ex) when (Unreadable(ex)) { return null; }
    }

    private static string MemberName(AssetRecord asset) => asset.UnityVirtualPath ?? asset.ArchiveMember ?? asset.OriginalName ?? asset.Name;

    private sealed class SourceIndex
    {
        private readonly Dictionary<string, Source?> members = new(Paths);

        internal void Add(string path, Source source)
        {
            string key = source.Scope + '\0' + path;
            if (!members.TryAdd(key, source) && members[key] != source) members[key] = null;
        }

        internal Source? Get(string scope, string path) => members.GetValueOrDefault(scope + '\0' + path);

        internal bool Unique(Source source) => Get(source.Scope, source.Path) == source &&
            (source.Asset.UnityClassId != 49 || Get(source.Scope, WithoutBytes(source.Path)) == source);
    }

    private static bool HasReferencedExtension(string name)
    {
        string path = WithoutBytes(name);
        return Path.GetExtension(path).ToLowerInvariant() is ".moc3" or ".moc" or ".png" or ".json" or ".mtn" ||
            AssetKinds.Classify(path).Kind == "audio";
    }

    private static bool? ManifestType(string name)
    {
        string path = WithoutBytes(name);
        if (path.EndsWith(ModernManifest, StringComparison.OrdinalIgnoreCase) || Paths.Equals(Leaf(path), "model3.json")) return true;
        if (path.EndsWith(LegacyManifest, StringComparison.OrdinalIgnoreCase) || Paths.Equals(Leaf(path), "model.json")) return false;
        return null;
    }

    private static bool? MocType(string name)
    {
        string path = WithoutBytes(name);
        if (path.EndsWith(".moc3", StringComparison.OrdinalIgnoreCase)) return true;
        if (path.EndsWith(".moc", StringComparison.OrdinalIgnoreCase)) return false;
        return null;
    }

    private static string WithoutBytes(string path) => path.EndsWith(BytesExtension, StringComparison.OrdinalIgnoreCase) ? path[..^BytesExtension.Length] : path;

    private static string Leaf(string path) => path[(Math.Max(path.LastIndexOf('/'), path.LastIndexOf('\\')) + 1)..];

    private static string Normalize(string root, string path)
    {
        if (path.Length is 0 or > 1024 || path.Any(char.IsControl)) throw MissingReference();
        string normalized = path.Replace('\\', '/');
        _ = SafeFiles.Child(root, normalized);
        return normalized;
    }

    private static string ModelReference(string root, string path)
    {
        if (path.Contains('%') || path.Contains('#')) throw MissingReference();
        string relative = path.Replace('\\', '/');
        if (relative.StartsWith("./", StringComparison.Ordinal)) relative = relative[2..];
        return Normalize(root, relative);
    }

    private static int ReadMoc(string root, AssetRecord asset, bool modern)
    {
        using var input = Open(root, asset);
        Span<byte> prefix = stackalloc byte[6];
        input.ReadExactly(prefix);
        if (modern && input.Length > 64 && prefix.StartsWith("MOC3"u8) && prefix[4] is >= 1 and <= 6 && prefix[5] is 0 or 1)
            return prefix[4];
        if (!modern && input.Length >= 16 && prefix.StartsWith("moc"u8) && prefix[3] is >= 8 and <= 11) return 2;
        throw MissingReference();
    }

    private static string CubismFormat(bool modern, int mocVersion) => modern ? mocVersion switch
    {
        1 => "Live2D Cubism 3.0", 2 => "Live2D Cubism 3.3", 3 => "Live2D Cubism 4.0",
        4 => "Live2D Cubism 4.2", 5 => "Live2D Cubism 5.0", 6 => "Live2D Cubism 5.3", _ => throw MissingReference()
    } : "Live2D Cubism 2";

    private static (int Width, int Height) ReadPngSize(string root, AssetRecord asset)
    {
        using var input = Open(root, asset);
        return ReadPngSize(input);
    }

    private static (int Width,int Height) ReadPngSize(Stream input)
    {
        Span<byte> head = stackalloc byte[33];
        input.ReadExactly(head);
        if (input.Length < 45 || !WrappedPictures.HasPngHeader(head, input.Length) ||
            CatalogArchives.Crc32(head[12..29], 0) != BinaryPrimitives.ReadUInt32BigEndian(head[29..]))
            throw MissingReference();
        Span<byte> end = stackalloc byte[12];
        input.Position = input.Length - end.Length;
        input.ReadExactly(end);
        if (BinaryPrimitives.ReadUInt32BigEndian(end) != 0 || !end[4..8].SequenceEqual("IEND"u8) ||
            BinaryPrimitives.ReadUInt32BigEndian(end[8..]) != 0xAE426082u) throw MissingReference();
        return (BinaryPrimitives.ReadInt32BigEndian(head[16..]), BinaryPrimitives.ReadInt32BigEndian(head[20..]));
    }

    private static FileStream Open(string root, AssetRecord asset)
    {
        ProjectOrganizer.CheckPath(root, asset.RawPath);
        var file = File.OpenRead(asset.RawPath);
        if (file.Length > 0 && (asset.DecodedSize <= 0 || file.Length == asset.DecodedSize)) return file;
        file.Dispose();
        throw MissingReference();
    }

    private static JsonDocument ReadJson(string root, AssetRecord asset)
    {
        using var file = Open(root, asset);
        if (file.Length > MaxJsonBytes) throw MissingReference();
        var bytes = new byte[(int)file.Length];
        file.ReadExactly(bytes);
        if (asset.Sha256.Length == 64 && !Paths.Equals(Convert.ToHexString(SHA256.HashData(bytes)), asset.Sha256)) throw MissingReference();
        int offset = bytes.AsSpan().StartsWith("\uFEFF"u8) ? 3 : 0;
        _ = StrictUtf8.GetCharCount(bytes.AsSpan(offset));
        return JsonDocument.Parse(bytes.AsMemory(offset), JsonLimits);
    }

    private static bool Unreadable(Exception ex) => ex is IOException or InvalidDataException or UnauthorizedAccessException or JsonException or ArgumentException;

    private static InvalidDataException MissingReference() => new("动态立绘资源缺失或引用无法验证。");

    private static void RequireCompatibleLayout(IEnumerable<Member> members)
    {
        var paths = new Dictionary<string, (string Path, bool IsDirectory)>(Paths);
        foreach (var member in members)
        {
            if (!paths.TryAdd(member.Relative, (member.Relative, false))) throw MissingReference();
            string directory = member.Relative;
            int slash;
            while ((slash = directory.LastIndexOf('/')) >= 0)
            {
                directory = directory[..slash];
                if (paths.TryAdd(directory, (directory, true))) continue;
                if (paths[directory] != (directory, true)) throw MissingReference();
            }
        }
    }

    private static Dictionary<Model, string> AllocateGroups(string root, IEnumerable<Model> models)
    {
        var used = new HashSet<string>(Paths);
        var allocated = new Dictionary<Model, string>();
        var pending = new List<(Model Model, string Base, string Alternate)>();
        foreach (var model in models)
        {
            string name = SafeFiles.Slug(model.Name);
            try { _ = SafeFiles.Child(root, name); }
            catch (InvalidDataException) { name = "_" + name; }
            string hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(model.Primary.Id)))[..12];
            string alternate = name + "_" + hash;
            string? prior = model.Primary.DynamicPortraits?.FirstOrDefault(item => item.ModelId == model.Primary.Id)?.Group;
            if (prior != null && (prior == name || prior == alternate) && used.Add(prior)) allocated.Add(model, prior);
            else pending.Add((model, name, alternate));
        }
        foreach (var (model, name, alternate) in pending)
        {
            string group = name;
            if (!used.Add(group))
            {
                group = alternate;
                for (int suffix = 2; !used.Add(group); suffix++) group = $"{alternate}_{suffix}";
            }
            allocated.Add(model, group);
        }
        return allocated;
    }

    private static bool SameMemberships(IReadOnlyList<DynamicPortraitMembership>? before, IReadOnlyList<DynamicPortraitMembership>? after)
    {
        if (before == null || after == null) return before == after;
        if (before.Count != after.Count) return false;
        for (int i = 0; i < before.Count; i++)
        {
            var x = before[i];
            var y = after[i];
            if (x with { Summary = null } != y with { Summary = null }) return false;
            if (x.Summary == null || y.Summary == null)
            {
                if (x.Summary != y.Summary) return false;
            }
            else if (x.Summary with { Files = Array.Empty<string>() } != y.Summary with { Files = Array.Empty<string>() } ||
                !x.Summary.Files.SequenceEqual(y.Summary.Files, StringComparer.Ordinal)) return false;
        }
        return true;
    }
}
