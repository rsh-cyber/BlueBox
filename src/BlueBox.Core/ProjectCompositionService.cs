using System.Text.Json;
using System.Text.Json.Nodes;

namespace BlueBox.Core.Workflows;

/// <summary>Manual and verified PBD layer recipes, with a managed PNG renderer for headless tools.</summary>
public static class ProjectCompositionService
{
    private const string MultiAlpha = "multi-alpha";

    public static List<AssetRecord> Layers(ProjectSession project, bool allImages = false) =>
        project.Assets.Where(a => a.Kind == "image" && a.CanPreview &&
            (allImages || (a.BrowseCategory.Length > 0 ? a.BrowseCategory : a.Category) == "立绘") &&
            SafeFiles.Within(a.RawPath, project.Root) && SafeFiles.Within(a.PreviewPath, project.Root))
        .OrderBy(a => a.Package).ThenBy(a => a.Name).ToList();

    public static string Availability(ProjectSession project, int? layers = null, bool? unconvertedPgd = null)
    {
        if (project.Document.Imported) return "当前为只读导入结果。本版仅在蓝匣原生项目内保存配方和合成立绘。";
        var count = project.Document.CompositionRecipes.Count;
        int automatic = project.Document.CompositionRecipes.Count(r => r.Source == KirikiriStandRecipes.Source);
        if (automatic != 0) return $"已登记 PBD 立绘配方 {automatic} 个，用户确认配方 {count - automatic} 个。合成时将重新核对原件和图层。";
        if (count > 0) return "本游戏已保存 " + count + " 个确认配方，可在解包整理后自动生成。";
        if ((layers ?? Layers(project).Count) >= 2) return "本游戏有可用立绘图层；尚无自动配方。可在下方选择本游戏图层并保存组合。";
        if (unconvertedPgd ?? project.Assets.Any(a => a.Name.EndsWith(".pgd", StringComparison.OrdinalIgnoreCase) && !a.CanPreview))
            return "本游戏有 PGD 图片未完成转换，尚不能使用这些图层。请查看 PGD 转换报告，或在资源页继续转换。";
        return "尚未找到可用的立绘图层和配方，暂不支持自动合成。可在高级选项中查看本游戏已解码图片。";
    }

    public static CompositionRecipe CreateRecipe(ProjectSession project, AssetRecord background, AssetRecord overlay, int x, int y, string name)
    {
        var pair = ResolvePreviewLayers(project, background, overlay, x, y);
        var recipe = new CompositionRecipe { ProjectId = project.Document.ProjectId, Name = SafeFiles.Slug(name),
            BaseAssetId = background.Id, OverlayAssetId = overlay.Id, X = x, Y = y };
        recipe.BaseSha256 = SafeFiles.HashFile(pair.Background.PreviewPath);
        recipe.OverlaySha256 = SafeFiles.HashFile(pair.Overlay.PreviewPath);
        return recipe;
    }

    public static (AssetRecord Background, AssetRecord Overlay) ResolvePreviewLayers(ProjectSession project,
        AssetRecord background, AssetRecord overlay, int x, int y)
    {
        if (project.Document.Imported) throw new InvalidOperationException("已有结果为只读，请使用蓝匣原生解包项目。");
        if (background.Id == overlay.Id) throw new InvalidDataException("请选择不同的基底和上层图像。");
        return ResolveLayers(project, background.Id, overlay.Id, x, y);
    }

    public static (AssetRecord Background, AssetRecord Overlay) Resolve(ProjectSession project, CompositionRecipe recipe, bool checkHashes = true)
    {
        if (recipe.ProjectId != project.Document.ProjectId) throw new InvalidDataException("该配方属于另一个游戏项目。");
        if (recipe.Method != "alpha" || recipe.Source != "user-confirmed")
            throw new NotSupportedException("此版仅支持用户确认的普通图层 alpha 配方；引擎原生差分不能代用。");
        if (!Guid.TryParseExact(recipe.Id, "N", out _)) throw new InvalidDataException("配方标识无效。");
        var pair = ResolveLayers(project, recipe.BaseAssetId, recipe.OverlayAssetId, recipe.X, recipe.Y);
        if (checkHashes && (SafeFiles.HashFile(pair.Background.PreviewPath) != recipe.BaseSha256 ||
            SafeFiles.HashFile(pair.Overlay.PreviewPath) != recipe.OverlaySha256))
            throw new IOException("配方对应的图层已变化，请重新确认本游戏的组合。");
        return pair;
    }

    private static (AssetRecord Background, AssetRecord Overlay) ResolveLayers(ProjectSession project,
        string backgroundId, string overlayId, int x, int y)
    {
        if (Math.Abs((long)x) > 32768 || Math.Abs((long)y) > 32768)
            throw new InvalidDataException("偏移超出当前支持范围。");
        return (Find(backgroundId), Find(overlayId));

        AssetRecord Find(string id)
        {
            var asset = project.Assets.SingleOrDefault(a => a.Id == id) ??
                throw new InvalidDataException("配方引用的图层不在本游戏项目中。");
            if (asset.Kind != "image" || !asset.CanPreview || !SafeFiles.Within(asset.RawPath, project.Root))
                throw new InvalidDataException("图层未解码或超出当前项目。");
            ProjectOrganizer.CheckPath(project.Root, asset.PreviewPath);
            return asset;
        }
    }

    public static CompositionRecipe CreateMultiRecipe(ProjectSession project, IReadOnlyList<PortraitStackLayer> layers, string name)
    {
        if (project.Document.Imported) throw new InvalidOperationException("已有结果为只读，请使用蓝匣原生解包项目。");
        if (layers.Count == 0) throw new InvalidDataException("请至少添加一个图层。");
        var assets = IndexAssets(project, layers.Select(layer => layer.AssetId));
        var hashes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var specs = new List<CompositionLayerSpec>(layers.Count);
        foreach (var layer in layers)
        {
            MultiLayerPortraitComposer.ValidateLayer(layer.Left, layer.Top, layer.Opacity);
            string path = RequireProjectPath(project.Root, layer.ImagePath);
            string? assetId = string.IsNullOrWhiteSpace(layer.AssetId) ? null : layer.AssetId;
            string? relativePath = null;
            if (assetId != null)
            {
                if (!path.Equals(RequireAssetPreview(project.Root, assets, assetId), StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("图层路径与当前项目中的素材索引不匹配。");
            }
            else
            {
                RequireLooseImage(path);
                relativePath = Path.GetRelativePath(project.Root, path);
            }
            specs.Add(new()
            {
                Name = layer.Name, AssetId = assetId, RelativePath = relativePath, LayerId = layer.LayerId,
                Left = layer.Left, Top = layer.Top, Opacity = layer.Opacity, Sha256 = HashLayer(path, hashes)
            });
        }
        return new() { ProjectId = project.Document.ProjectId, Name = SafeFiles.Slug(name), Method = MultiAlpha, Layers = specs };
    }

    public static IReadOnlyList<PortraitStackLayer> ResolveMulti(ProjectSession project, CompositionRecipe recipe, bool checkHashes = true) =>
        ResolveMulti(project, recipe, checkHashes, default);

    private static IReadOnlyList<PortraitStackLayer> ResolveMulti(ProjectSession project, CompositionRecipe recipe, bool checkHashes,
        CancellationToken token)
    {
        if (project.Document.Imported) throw new InvalidOperationException("已有结果为只读，请使用蓝匣原生解包项目。");
        if (recipe.ProjectId != project.Document.ProjectId) throw new InvalidDataException("该配方属于另一个游戏项目。");
        if (recipe.Method != MultiAlpha || recipe.Source is not ("user-confirmed" or KirikiriStandRecipes.Source))
            throw new NotSupportedException("此处仅支持用户确认或已经核验的 PBD 多层 alpha 配方。");
        if (recipe.Source == KirikiriStandRecipes.Source && !KirikiriStandRecipes.Matches(project, recipe, token))
            throw new InvalidDataException("PBD 立绘表、图层或对应关系未通过复核。");
        if (!Guid.TryParseExact(recipe.Id, "N", out _)) throw new InvalidDataException("配方标识无效。");
        if (recipe.Layers is not { Count: > 0 } specs) throw new InvalidDataException("多层配方没有图层。");

        var assets = IndexAssets(project, specs.Select(spec => spec?.AssetId));
        var hashes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var resolved = new PortraitStackLayer[specs.Count];
        for (int i = 0; i < specs.Count; i++)
        {
            var spec = specs[i] ?? throw new InvalidDataException("多层配方含空图层。");
            MultiLayerPortraitComposer.ValidateLayer(spec.Left, spec.Top, spec.Opacity);
            string? assetId = string.IsNullOrWhiteSpace(spec.AssetId) ? null : spec.AssetId;
            string? relativePath = string.IsNullOrWhiteSpace(spec.RelativePath) ? null : spec.RelativePath;
            bool hasAsset = assetId != null;
            bool hasPath = relativePath != null;
            if (hasAsset == hasPath) throw new InvalidDataException("配方的每个图层应引用一个项目素材或项目相对路径。");
            string path;
            if (assetId != null) path = RequireAssetPreview(project.Root, assets, assetId);
            else
            {
                path = SafeFiles.Child(project.Root, relativePath!);
                ProjectOrganizer.CheckPath(project.Root, path);
                RequireLooseImage(path);
            }
            if (checkHashes && !string.Equals(HashLayer(path, hashes), spec.Sha256, StringComparison.OrdinalIgnoreCase))
                throw new IOException("配方对应的图层已变化，请重新确认本游戏的组合。");
            string name = string.IsNullOrWhiteSpace(spec.Name) ? Path.GetFileName(path) : spec.Name;
            resolved[i] = new(recipe.Id + "-" + i, name, path, spec.Left, spec.Top, spec.Opacity, assetId, spec.LayerId);
        }
        return resolved;
    }

    public static CompositionOutput SaveMultiRecipe(ProjectSession project, CompositionRecipe recipe,
        Func<IReadOnlyList<PortraitStackLayer>, CancellationToken, byte[]>? render = null, CancellationToken token = default)
    {
        if (recipe.Method != MultiAlpha) throw new NotSupportedException("此处仅支持用户确认的多层 alpha 配方。");
        return SaveRecipe(project, recipe, token, render: null, renderMulti: render, includeLocalRecipes: true);
    }

    public static CompositionOutput SaveRecipe(ProjectSession project, CompositionRecipe recipe, CancellationToken token = default,
        Func<string, string, int, int, CancellationToken, byte[]>? render = null,
        Func<IReadOnlyList<PortraitStackLayer>, CancellationToken, byte[]>? renderMulti = null, bool refreshOrganized = false) =>
        SaveRecipe(project, recipe, token, render, renderMulti, includeLocalRecipes: false, refreshOrganized);

    private static CompositionOutput SaveRecipe(ProjectSession project, CompositionRecipe recipe, CancellationToken token,
        Func<string, string, int, int, CancellationToken, byte[]>? render,
        Func<IReadOnlyList<PortraitStackLayer>, CancellationToken, byte[]>? renderMulti, bool includeLocalRecipes,
        bool refreshOrganized = false) =>
        Commit(project, token, includeLocalRecipes, (current, created) =>
        {
            var document = current.Document;
            if (document.CompositionRecipes.Count >= 1000) throw new InvalidDataException("本项目已达到 1000 项配方上限。");
            if (document.CompositionRecipes.Any(existing => RecipeIds.Equals(existing.Id, recipe.Id)) ||
                document.CompositionOutputs.Any(existing => RecipeIds.Equals(existing.RecipeId, recipe.Id)))
                throw new InvalidDataException("配方标识已存在，请重新创建配方。");

            var output = Generate(current, recipe, render, renderMulti, created, token);
            document.CompositionRecipes.Add(recipe);
            document.CompositionOutputs.Add(output);
            document.CompositionStatus = "已保存立绘配方并生成合成立绘。";
            return output;
        }, (current, output) =>
        {
            if (refreshOrganized) ProjectOrganizer.CopyCompositionOutputs(current, [output], token);
        });

    public static CompositionReport Run(ProjectSession project, bool requested, IProgress<WorkProgress>? progress,
        CancellationToken token, Func<string, string, int, int, CancellationToken, byte[]>? render) =>
        Run(project, requested, progress, token, render, renderMulti: null);

    public static CompositionReport Run(ProjectSession project, bool requested, IProgress<WorkProgress>? progress = null,
        CancellationToken token = default, Func<string, string, int, int, CancellationToken, byte[]>? render = null,
        Func<IReadOnlyList<PortraitStackLayer>, CancellationToken, byte[]>? renderMulti = null) =>
        Run(project, requested, progress, token, render, renderMulti, includeLocalRecipes: true, refreshOrganized: false);

    public static CompositionReport Regenerate(ProjectSession project, IProgress<WorkProgress>? progress = null,
        CancellationToken token = default, Func<string, string, int, int, CancellationToken, byte[]>? render = null,
        Func<IReadOnlyList<PortraitStackLayer>, CancellationToken, byte[]>? renderMulti = null) =>
        Run(project, requested: true, progress, token, render, renderMulti, includeLocalRecipes: false, refreshOrganized: true);

    private static CompositionReport Run(ProjectSession project, bool requested, IProgress<WorkProgress>? progress,
        CancellationToken token, Func<string, string, int, int, CancellationToken, byte[]>? render,
        Func<IReadOnlyList<PortraitStackLayer>, CancellationToken, byte[]>? renderMulti, bool includeLocalRecipes, bool refreshOrganized)
    {
        string reportPath = SafeFiles.Child(project.Root, Path.Combine("合成立绘", "合成报告.json"));
        return Commit(project, token, includeLocalRecipes, (current, created) =>
        {
            ProjectOrganizer.CheckPath(current.Root, reportPath);
            return RunLocked(current, requested, progress, token, render, renderMulti, created);
        }, (current, report) =>
        {
            if (refreshOrganized && report.Generated > 0)
                ProjectOrganizer.CopyCompositionOutputs(current, current.Document.CompositionOutputs, token, report.Notes);
            ProjectOrganizer.CheckPath(current.Root, reportPath);
            DataJson.Save(reportPath, report);
        });
    }

    private static CompositionReport RunLocked(ProjectSession project, bool requested, IProgress<WorkProgress>? progress,
        CancellationToken token, Func<string, string, int, int, CancellationToken, byte[]>? render,
        Func<IReadOnlyList<PortraitStackLayer>, CancellationToken, byte[]>? renderMulti, List<CompositionOutput> created)
    {
        var report = new CompositionReport { ProjectId = project.Document.ProjectId, ProjectTitle = project.Document.Title, Requested = requested };
        if (!requested) report.Status = "本次未开启自动合成";
        else if (project.Document.CompositionRecipes.Count == 0) report.Status = Availability(project);
        else
        {
            var recipes = project.Document.CompositionRecipes;
            if (recipes.Count > 1000) throw new InvalidDataException("配方超过 1000 项上限。");
            for (int i = 0; i < recipes.Count; i++)
            {
                token.ThrowIfCancellationRequested();
                var recipe = recipes[i];
                try
                {
                    var output = Generate(project, recipe, render, renderMulti, created, token);
                    project.Document.CompositionOutputs.RemoveAll(o => RecipeIds.Equals(o.RecipeId, recipe.Id));
                    project.Document.CompositionOutputs.Add(output);
                    report.Generated++;
                }
                catch (Exception error) when (error is IOException or InvalidDataException or NotSupportedException or InvalidOperationException or ArgumentException ||
                    recipe.Method == MultiAlpha && error is UnauthorizedAccessException)
                { report.Failed++; report.Notes.Add(recipe.Name + "：" + error.Message); }
                progress?.Report(new() { Stage = "本游戏立绘合成", Message = recipe.Name, Current = i + 1, Total = recipes.Count });
            }
            report.Status = "本游戏立绘：生成 " + report.Generated + " 项" + (report.Failed > 0 ? "，" + report.Failed + " 项未完成" : "");
        }
        project.Document.CompositionStatus = report.Status;
        return report;
    }

    private static readonly StringComparer RecipeIds = StringComparer.OrdinalIgnoreCase;

    private static T Commit<T>(ProjectSession project, CancellationToken token, bool includeLocalRecipes,
        Func<ProjectSession, List<CompositionOutput>, T> update, Action<ProjectSession, T>? afterCommit = null)
    {
        lock (project)
        {
            if (project.Document.Imported) throw new InvalidOperationException("只读导入结果不能写入合成文件。");
            string root = Path.GetFullPath(project.Root);
            using var mutation = ProjectMutationGate.Enter(root, token);
            ProjectMutationGate.VerifyNoPendingTransaction(root);
            string original = ProjectMutationGate.ReadCurrentJson(root)
                ?? throw new InvalidDataException("项目清单已删除，请重新打开项目后重试。");
            var manifest = JsonNode.Parse(original, new JsonNodeOptions { PropertyNameCaseInsensitive = true }) as JsonObject
                ?? throw new InvalidDataException("项目清单无效。");
            var document = manifest.Deserialize<ProjectDocument>(DataJson.Options)
                ?? throw new InvalidDataException("项目清单为空。");
            if (document.SchemaVersion != 1 || document.Imported || document.ProjectId != project.Document.ProjectId)
                throw new InvalidDataException("项目清单已变化，请重新打开项目后重试。");

            bool useLocalRecipes = includeLocalRecipes && ProjectMutationGate.SamePatchHistory(document, project.Document);
            var assets = ProjectMutationGate.ReadAssetIndex(root, token);
            if (assets == null)
            {
                bool useLocalAssets = useLocalRecipes && project.Document.AssetCount == 0;
                if (document.AssetCount > 0 || CoExtractionProject.HasInstalledCoExtraction(document) ||
                    !useLocalAssets && project.Assets.Count > 0)
                    throw new InvalidDataException("项目资源索引已删除，请重新打开项目后重试。");
                assets = useLocalAssets ? project.Assets : [];
            }
            var current = new ProjectSession { Root = root, Document = document, Assets = assets };
            if (useLocalRecipes)
            {
                // Older in-process callers can pass newly added recipes. Persisted recipes always take precedence.
                var committed = document.CompositionRecipes.Select(recipe => recipe.Id).ToHashSet(RecipeIds);
                document.CompositionRecipes.AddRange(project.Document.CompositionRecipes.Where(recipe => committed.Add(recipe.Id)));
            }

            var created = new List<CompositionOutput>();
            T result;
            try
            {
                result = update(current, created);
                token.ThrowIfCancellationRequested();
                if (ProjectMutationGate.ReadCurrentJson(root) != original)
                    throw new InvalidDataException("合成期间项目清单已变化，请重新打开项目后重试。");
                manifest["compositionRecipes"] = JsonSerializer.SerializeToNode(document.CompositionRecipes, DataJson.Options);
                manifest["compositionOutputs"] = JsonSerializer.SerializeToNode(document.CompositionOutputs, DataJson.Options);
                manifest["compositionStatus"] = document.CompositionStatus;
                DataJson.Save(current.ProjectFile, manifest);
            }
            catch
            {
                foreach (var output in created)
                {
                    try
                    {
                        ProjectOrganizer.CheckPath(root, output.Path);
                        if (File.Exists(output.Path) && SafeFiles.HashFile(output.Path) == output.Sha256) File.Delete(output.Path);
                    }
                    catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException)
                    {
                        // Preserve output that can no longer be safely inspected.
                    }
                }
                throw;
            }

            project.Document.CompositionRecipes = document.CompositionRecipes;
            project.Document.CompositionOutputs = document.CompositionOutputs;
            project.Document.CompositionStatus = document.CompositionStatus;
            afterCommit?.Invoke(current, result);
            return result;
        }
    }

    private static CompositionOutput Generate(ProjectSession project, CompositionRecipe recipe,
        Func<string, string, int, int, CancellationToken, byte[]>? render,
        Func<IReadOnlyList<PortraitStackLayer>, CancellationToken, byte[]>? renderMulti, List<CompositionOutput> created,
        CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        byte[] image;
        if (recipe.Method == MultiAlpha) image = RenderMultiRecipe(project, recipe, renderMulti, token);
        else
        {
            var (background, overlay) = Resolve(project, recipe);
            image = (render ?? RenderPng)(background.PreviewPath, overlay.PreviewPath, recipe.X, recipe.Y, token);
        }
        token.ThrowIfCancellationRequested();
        string path = OutputPath(project, recipe);
        var (hash, written) = WriteNewOutput(path, image);
        var output = OutputRecord(recipe, path, hash);
        if (written) created.Add(output);
        return output;
    }

    private static ILookup<string, AssetRecord> IndexAssets(ProjectSession project, IEnumerable<string?> assetIds)
    {
        var used = assetIds.OfType<string>().ToHashSet(StringComparer.Ordinal);
        return project.Assets.Where(asset => used.Contains(asset.Id)).ToLookup(asset => asset.Id, StringComparer.Ordinal);
    }

    private static string RequireProjectPath(string root, string path)
    {
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path))
            throw new InvalidDataException("图层路径无效。");
        string fullPath = Path.GetFullPath(path);
        _ = SafeFiles.Child(root, Path.GetRelativePath(root, fullPath));
        ProjectOrganizer.CheckPath(root, fullPath);
        return fullPath;
    }

    private static string RequireAssetPreview(string root, ILookup<string, AssetRecord> assets, string id)
    {
        var asset = assets[id].SingleOrDefault();
        if (asset == null || !asset.IsImage) throw new InvalidDataException("配方引用的图层不在本游戏项目中。");
        _ = RequireProjectPath(root, asset.RawPath);
        string preview = RequireProjectPath(root, asset.PreviewPath);
        if (!File.Exists(preview)) throw new InvalidDataException("图层尚未解码或文件已丢失。");
        return preview;
    }

    private static void RequireLooseImage(string path)
    {
        if (Path.GetExtension(path).ToLowerInvariant() is not (".png" or ".bmp" or ".jpg" or ".jpeg" or ".webp") || !File.Exists(path))
            throw new InvalidDataException("配方引用的项目图像不可用。");
    }

    private static string HashLayer(string path, Dictionary<string, string> hashes)
    {
        if (!hashes.TryGetValue(path, out var hash)) hashes.Add(path, hash = SafeFiles.HashFile(path));
        return hash;
    }

    private static byte[] RenderMultiRecipe(ProjectSession project, CompositionRecipe recipe,
        Func<IReadOnlyList<PortraitStackLayer>, CancellationToken, byte[]>? render, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var image = (render ?? MultiLayerPortraitComposer.RenderPng)(ResolveMulti(project, recipe, true, token), token);
        token.ThrowIfCancellationRequested();
        return image;
    }

    private static string OutputPath(ProjectSession project, CompositionRecipe recipe)
    {
        string output = SafeFiles.Child(project.Root, Path.Combine("合成立绘", recipe.Id + "_" + SafeFiles.Slug(recipe.Name) + ".png"));
        ProjectOrganizer.CheckPath(project.Root, output);
        return output;
    }

    private static CompositionOutput OutputRecord(CompositionRecipe recipe, string path, string hash) =>
        new() { RecipeId = recipe.Id, Name = recipe.Name, Path = path, Sha256 = hash };

    private static (string Hash, bool Created) WriteNewOutput(string path, byte[] image)
    {
        if (File.Exists(path)) return (SafeFiles.WriteNew(path, image), false);
        string pending = path + "." + Guid.NewGuid().ToString("N") + ".pending";
        try
        {
            string hash = SafeFiles.WriteNew(pending, image);
            try { File.Move(pending, path); }
            catch (IOException) when (File.Exists(path) && SafeFiles.HashFile(path) == hash) { return (hash, false); }
            return (hash, true);
        }
        finally { if (File.Exists(pending)) File.Delete(pending); }
    }

    private static byte[] RenderPng(string backgroundPath, string overlayPath, int x, int y, CancellationToken token)
    {
        var background = MultiLayerPortraitComposer.ReadPng(backgroundPath, token);
        var overlay = MultiLayerPortraitComposer.ReadPng(overlayPath, token);
        if ((long)background.Width * background.Height > 32_000_000)
            throw new InvalidDataException("画布超过 3200 万像素。");
        int left = Math.Max(0, x), top = Math.Max(0, y);
        int right = Math.Min(background.Width, x + overlay.Width), bottom = Math.Min(background.Height, y + overlay.Height);
        for (int row = top; row < bottom; row++)
        {
            token.ThrowIfCancellationRequested();
            for (int column = left; column < right; column++)
            {
                int at = (row * background.Width + column) * 4;
                int src = ((row - y) * overlay.Width + column - x) * 4;
                int sourceAlpha = overlay.Bgra[src + 3];
                if (sourceAlpha > 0) MultiLayerPortraitComposer.BlendPixel(background.Bgra, at, overlay.Bgra, src, sourceAlpha);
            }
        }
        return PgdPng.Encode(background, token);
    }
}
