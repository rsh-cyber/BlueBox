using System.Windows;
using System.Windows.Media.Imaging;
using BlueBox.Core;
using BlueBox.Core.Workflows;

namespace BlueBox.Desktop;

public partial class MainWindow
{
    private static readonly TimeSpan LegacyComposeDelay = TimeSpan.FromMilliseconds(150);
    private CancellationTokenSource? _legacyComposePreviewRequest;
    private CancellationTokenSource? _portraitPreviewRequest;

    private void CancelLegacyComposePreview()
    {
        var previous = _legacyComposePreviewRequest;
        _legacyComposePreviewRequest = null;
        previous?.Cancel();
    }

    private void UpdateComposePreview()
    {
        if (_bindingComposition || _session is not { } project || _closeRequested ||
            (!_renderMode && CurrentPage != WorkspacePage.Composition)) return;
        ShowLegacyPortrait();
        UpdatePortraitActions();
        if (BaseLayerBox.SelectedItem is not AssetRecord background || OverlayLayerBox.SelectedItem is not AssetRecord overlay)
            return;
        if (!int.TryParse(OffsetXBox.Text, out var x) || !int.TryParse(OffsetYBox.Text, out var y))
        {
            ComposeInfo.Text = "图层偏移需要填写整数。";
            return;
        }

        _ = RenderLegacyComposePreviewAsync(project, background, overlay, x, y);
    }

    private async Task RenderLegacyComposePreviewAsync(ProjectSession project, AssetRecord background, AssetRecord overlay, int x, int y)
    {
        using var request = new CancellationTokenSource();
        _legacyComposePreviewRequest = request;
        var token = request.Token;
        bool Current() => !token.IsCancellationRequested && ReferenceEquals(request, _legacyComposePreviewRequest) &&
            !_closeRequested && _portraitLegacyPreview && ReferenceEquals(project, _session) &&
            ReferenceEquals(background, BaseLayerBox.SelectedItem) && ReferenceEquals(overlay, OverlayLayerBox.SelectedItem);

        BitmapSource Render(CancellationToken cancel)
        {
            var pair = ProjectCompositionService.ResolvePreviewLayers(project, background, overlay, x, y);
            cancel.ThrowIfCancellationRequested();
            var baseImage = ImageTools.Load(pair.Background.PreviewPath);
            cancel.ThrowIfCancellationRequested();
            var topImage = ImageTools.Load(pair.Overlay.PreviewPath);
            cancel.ThrowIfCancellationRequested();
            return ImageTools.Composite(baseImage, topImage, x, y);
        }

        try
        {
            BitmapSource image;
            if (_renderMode) image = Render(token);
            else
            {
                await Task.Delay(LegacyComposeDelay, token);
                image = await ProjectComposition.RunOnStaAsync(Render, token);
            }
            if (!Current()) return;
            ComposeImage.Source = image;
            ComposeInfo.Text = "本游戏基底：" + background.Name + "    上层：" + overlay.Name + "；结果保存在本项目的“合成立绘”中。";
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception error)
        {
            if (Current()) ComposeInfo.Text = error.Message;
        }
        finally
        {
            if (ReferenceEquals(request, _legacyComposePreviewRequest))
            {
                _legacyComposePreviewRequest = null;
                UpdatePortraitActions();
            }
        }
    }

    private void CancelPortraitPreview()
    {
        var prior=_portraitPreviewRequest;
        _portraitPreviewRequest=null;
        prior?.Cancel();
    }

    private async Task LoadPortraitPreviewAsync(ProjectSession project,AssetRecord selected,AssetRecord image,AssetRecord source,DynamicPortraitSummary? model)
    {
        using var request=new CancellationTokenSource();
        _portraitPreviewRequest=request;
        var token=request.Token;
        bool Current() => !token.IsCancellationRequested && ReferenceEquals(request,_portraitPreviewRequest) &&
            !_closeRequested && CurrentPage == WorkspacePage.Results &&
            ReferenceEquals(project,_session) && ReferenceEquals(selected,_previewAsset);
        try
        {
            var bitmap=await Task.Run(() =>
            {
                using var file=DynamicPortraitModels.OpenVerifiedPreview(project.Root,image,source,token);
                token.ThrowIfCancellationRequested();
                return ImageTools.Load(file,image.Width>0?Math.Min(1200,image.Width):1200);
            },token);
            if(!Current())return;
            PreviewImage.Source=bitmap;
            ImageFrame.Visibility=Visibility.Visible;
            EmptyPreview.Visibility=TextPreview.Visibility=Visibility.Collapsed;
            if(model is { PreviewWidth: int width, PreviewHeight: int height })
                PreviewMeta.Text+=$"\n默认姿态预览 {width} × {height}";
        }
        catch(OperationCanceledException) when(token.IsCancellationRequested) { }
        catch(Exception ex) when(ex is System.IO.IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException or NotSupportedException or FileFormatException)
        {
            if(Current())
            {
                const string reason="静态预览或其源模型无法读取或未通过完整性核验。";
                if(model==null)PreviewHint.Text=reason;
                else PreviewMeta.Text+="\n"+reason;
            }
        }
        finally
        {
            if(ReferenceEquals(request,_portraitPreviewRequest))_portraitPreviewRequest=null;
        }
    }
}
