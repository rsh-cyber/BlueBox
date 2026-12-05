using System.Globalization;

namespace BlueBox.Core;

public static partial class BatchPortraitComposer
{
    private static readonly StringComparer ExecutionPathComparer = OperatingSystem.IsWindows()
        ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    /// <summary>Renders each job and publishes its PNG without replacing existing files.</summary>
    /// <remarks>Progress reports the processed job count. Its message contains the written filename on success.</remarks>
    public static Task<BatchPortraitResult> ExecuteAsync(BatchPortraitPlan plan, string outputDirectory,
        Func<IReadOnlyList<PortraitStackLayer>, CancellationToken, byte[]>? render = null,
        bool autoSortByOpaqueWeight = false, Func<PortraitStackLayer, CancellationToken, long>? opaqueWeight = null,
        Action<string>? validateOutputDirectory = null, IProgress<WorkProgress>? progress = null,
        CancellationToken token = default) => Task.Run(() => Run(plan, outputDirectory, render, autoSortByOpaqueWeight,
            opaqueWeight, validateOutputDirectory, progress, token));

    public static void ValidateProjectOutputDirectory(ProjectSession? project, string outputDirectory)
    {
        string destination = AgentPaths.Output(outputDirectory, directory: true);
        if (project == null) return;
        KeepOutside(project.Document.SourceRoot);
        if (project.Document.Imported) KeepOutside(project.Root);

        void KeepOutside(string root)
        {
            if (string.IsNullOrWhiteSpace(root)) return;
            string source = AgentPaths.Output(Path.GetFullPath(root));
            if (ExecutionPathComparer.Equals(Path.TrimEndingDirectorySeparator(source), Path.TrimEndingDirectorySeparator(destination)) ||
                SafeFiles.Within(destination, source))
                throw new ArgumentException("请选择源素材和只读导入项目之外的输出目录。", nameof(outputDirectory));
        }
    }

    private static BatchPortraitResult Run(BatchPortraitPlan plan, string outputDirectory,
        Func<IReadOnlyList<PortraitStackLayer>, CancellationToken, byte[]>? render,
        bool autoSortByOpaqueWeight, Func<PortraitStackLayer, CancellationToken, long>? opaqueWeight,
        Action<string>? validateOutputDirectory, IProgress<WorkProgress>? progress, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(plan);
        int total = plan.Jobs.Count;
        var files = new List<string>();
        var errors = new List<string>();
        string directory = outputDirectory;
        using var cache = new BatchPortraitRenderCache();
        bool validateRenderedPng = render != null;
        render ??= cache.RenderPng;
        opaqueWeight ??= cache.OpaqueWeight;
        try
        {
            token.ThrowIfCancellationRequested();
            int combinationLimit = Math.Min(plan.MaxCombinations, HardMaxCombinations);
            if (plan.ExceedsLimit || plan.TotalCombinations > combinationLimit || total > combinationLimit)
                throw new ArgumentException("批量组合数超过上限。", nameof(plan));
            directory = AgentPaths.Output(outputDirectory, directory: true);
            validateOutputDirectory?.Invoke(directory);
            var inputPaths = GetInputPaths(plan.Jobs, token);
            token.ThrowIfCancellationRequested();
            if (total > 0)
            {
                _ = AgentPaths.Output(directory, directory: true);
                Directory.CreateDirectory(directory);
            }

            int completed = 0;
            foreach (var job in plan.Jobs)
            {
                token.ThrowIfCancellationRequested();
                string message = "";
                if (job.Layers.Count > 0)
                {
                    try
                    {
                        string target = GetPngPath(directory, job.FileName);
                        if (inputPaths.Contains(target)) throw new IOException("输出文件与输入图层重叠。");
                        IReadOnlyList<PortraitStackLayer> layers = autoSortByOpaqueWeight
                            ? MultiLayerPortraitComposer.AutoSortLayers(job.Layers, layer => opaqueWeight(layer, token))
                            : job.Layers;
                        byte[] png = render(layers, token);
                        if (validateRenderedPng) MultiLayerPortraitComposer.ValidateRenderedPng(png);
                        string written = WritePng(directory, target, png, inputPaths, token);
                        files.Add(written);
                        message = Path.GetFileName(written);
                    }
                    catch (Exception error) when (IsJobError(error))
                    {
                        token.ThrowIfCancellationRequested();
                        errors.Add($"{job.FileName}：{error.Message}");
                    }
                }
                completed++;
                progress?.Report(new() { Stage = "批量拼接立绘", Message = message, Current = completed, Total = total });
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }

        return new(total, files.Count, total - files.Count - errors.Count, errors.Count, token.IsCancellationRequested,
            directory, files.AsReadOnly(), errors.AsReadOnly());
    }

    private static HashSet<string> GetInputPaths(IReadOnlyList<BatchPortraitJob> jobs, CancellationToken token)
    {
        var paths = new HashSet<string>(ExecutionPathComparer);
        foreach (var job in jobs)
        foreach (var layer in job.Layers)
        {
            token.ThrowIfCancellationRequested();
            try { paths.Add(Path.GetFullPath(layer.ImagePath)); }
            catch (Exception error) when (error is ArgumentException or NotSupportedException or PathTooLongException)
            {
                // The decoder reports an invalid input as a failure of its own job.
            }
        }
        return paths;
    }

    private static string GetPngPath(string directory, string name)
    {
        if (name.IndexOfAny(['/', '\\']) >= 0 || !string.Equals(Path.GetExtension(name), ".png", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("批量输出名称必须是 .png 文件名。");
        return SafeFiles.Child(directory, name);
    }

    private static string WritePng(string directory, string preferred, byte[] png, HashSet<string> inputPaths, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        _ = AgentPaths.Output(directory, directory: true);
        string temporary = SafeFiles.Child(directory, $".bluebox-batch-{Guid.NewGuid():N}.tmp");
        bool owned = false;
        try
        {
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                owned = true;
                const int blockBytes = 1024 * 1024;
                var remaining = png.AsSpan();
                while (!remaining.IsEmpty)
                {
                    token.ThrowIfCancellationRequested();
                    var block = remaining[..Math.Min(remaining.Length, blockBytes)];
                    stream.Write(block);
                    remaining = remaining[block.Length..];
                }
            }

            string stem = Path.GetFileNameWithoutExtension(preferred);
            string extension = Path.GetExtension(preferred);
            for (long suffix = 1; ; suffix++)
            {
                token.ThrowIfCancellationRequested();
                string target = suffix == 1 ? preferred : SafeFiles.Child(directory,
                    $"{stem}_{suffix.ToString(CultureInfo.InvariantCulture)}{extension}");
                if (inputPaths.Contains(target) || Path.Exists(target)) continue;
                _ = AgentPaths.Output(target);
                try
                {
                    File.Move(temporary, target, overwrite: false);
                    owned = false;
                    return target;
                }
                catch (Exception error) when ((error is IOException or UnauthorizedAccessException) && Path.Exists(target)) { }
            }
        }
        finally { if (owned) File.Delete(temporary); }
    }

    private static bool IsJobError(Exception error) => error is IOException or UnauthorizedAccessException or InvalidDataException or
        ArgumentException or NotSupportedException or FormatException or InvalidOperationException;
}
