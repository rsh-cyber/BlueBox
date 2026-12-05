using System.Windows.Media.Imaging;
using System.Windows.Threading;
using BlueBox.Core;
using BlueBox.Core.Workflows;

namespace BlueBox.Desktop;

public static class ProjectComposition
{
    private static readonly Lazy<Task<Dispatcher>> RenderDispatcher = new(StartRenderWorker);

    public static List<AssetRecord> Layers(ProjectSession project, bool allImages = false) =>
        ProjectCompositionService.Layers(project, allImages);

    public static string Availability(ProjectSession project) => ProjectCompositionService.Availability(project);

    internal static string Availability(ProjectSession project, int? layers, bool? unconvertedPgd) =>
        ProjectCompositionService.Availability(project, layers, unconvertedPgd);

    public static CompositionRecipe CreateRecipe(ProjectSession project, AssetRecord background, AssetRecord overlay, int x, int y, string name) =>
        ProjectCompositionService.CreateRecipe(project, background, overlay, x, y, name);

    public static (AssetRecord Background, AssetRecord Overlay) Resolve(ProjectSession project, CompositionRecipe recipe, bool checkHashes = true) =>
        ProjectCompositionService.Resolve(project, recipe, checkHashes);

    public static CompositionReport Run(ProjectSession project, bool requested, IProgress<WorkProgress>? progress = null,
        CancellationToken token = default) => ProjectCompositionService.Run(project, requested, progress, token, Render, RenderMulti);

    internal static CompositionOutput Save(ProjectSession project, CompositionRecipe recipe, CancellationToken token, bool refreshOrganized = false) =>
        ProjectCompositionService.SaveRecipe(project, recipe, token, Render, RenderMulti, refreshOrganized);

    internal static Task<CompositionReport> RegenerateAsync(ProjectSession project, IProgress<WorkProgress>? progress,
        CancellationToken token) =>
        RunOnStaAsync(cancel => ProjectCompositionService.Regenerate(project, progress, cancel, Render, RenderMulti), token);

    private static byte[] Render(string background, string overlay, int x, int y, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var image = ImageTools.Composite(ImageTools.Load(background), ImageTools.Load(overlay), x, y);
        return ImageTools.EncodePng(image);
    }

    internal static byte[] RenderMulti(IReadOnlyList<PortraitStackLayer> layers, CancellationToken token)
    {
        try
        {
            // Both entry points use the same renderer for common raster formats.
            return MultiLayerPortraitComposer.RenderPng(layers, token);
        }
        catch (NotSupportedException)
        {
            var sources = new Dictionary<string, BitmapSource>(StringComparer.Ordinal);
            var images = new (BitmapSource Image, int Left, int Top, int Opacity)[layers.Count];
            for (int index = 0; index < layers.Count; index++)
            {
                token.ThrowIfCancellationRequested();
                var layer = layers[index];
                if (!sources.TryGetValue(layer.ImagePath, out var image))
                {
                    image = ImageTools.LoadPortraitLayer(layer.ImagePath, token);
                    sources.Add(layer.ImagePath, image);
                }
                images[index] = (image, layer.Left, layer.Top, layer.Opacity);
            }
            return ImageTools.EncodePng(ImageTools.CompositeMultiLayer(images, token));
        }
    }

    public static Task<CompositionReport> RunAsync(ProjectSession project, bool requested, IProgress<WorkProgress>? progress = null,
        CancellationToken token = default) => RunOnStaAsync(cancel => Run(project, requested, progress, cancel), token);

    internal static async Task<T> RunOnStaAsync<T>(Func<CancellationToken, T> run, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        var dispatcher = await RenderDispatcher.Value.WaitAsync(token).ConfigureAwait(false);
        if (dispatcher.CheckAccess())
        {
            token.ThrowIfCancellationRequested();
            return run(token);
        }
        return await dispatcher.InvokeAsync(() =>
        {
            token.ThrowIfCancellationRequested();
            return run(token);
        }, DispatcherPriority.Normal, token).Task.ConfigureAwait(false);
    }

    private static Task<Dispatcher> StartRenderWorker()
    {
        var ready = new TaskCompletionSource<Dispatcher>(TaskCreationOptions.RunContinuationsAsynchronously);
        var worker = new Thread(() =>
        {
            try
            {
                ready.SetResult(Dispatcher.CurrentDispatcher);
                Dispatcher.Run();
            }
            catch (Exception error) when (!ready.Task.IsCompleted) { ready.SetException(error); }
        }) { IsBackground = true, Name = "BlueBox project composition" };
        worker.SetApartmentState(ApartmentState.STA);
        worker.Start();
        return ready.Task;
    }
}

public static class ProjectWorkflow
{
    public static async Task<ProjectSession> ExtractAsync(GameCandidate game, string output, bool autoCompose = true,
        IProgress<WorkProgress>? progress = null, CancellationToken token = default, bool organize = true) =>
        (await BlueBox.Core.Workflows.ProjectWorkflow.ExtractAsync(game, output, autoCompose, progress, token, organize,
            ProjectComposition.RunAsync)).Project;
}
