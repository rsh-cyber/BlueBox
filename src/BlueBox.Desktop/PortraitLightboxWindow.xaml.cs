using System.Globalization;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Microsoft.Win32;

namespace BlueBox.Desktop;

public partial class PortraitLightboxWindow : Window
{
    private const double MinimumWheelZoom = 0.25;
    private const double MaximumZoom = 5;
    private readonly string _suggestedFileName;
    private readonly Action<string>? _validateDestination;
    private readonly int _pixelWidth;
    private readonly int _pixelHeight;
    private readonly MatrixTransform _imageTransform = new();
    private DpiScale _dpi = new(1, 1);
    private double _zoom = 1;
    private Point _offset;
    private Point? _dragPosition;
    private bool _fitToWindow = true;

    public PortraitLightboxWindow(BitmapSource image, string suggestedFileName)
        : this(image, suggestedFileName, null)
    {
    }

    internal PortraitLightboxWindow(BitmapSource image, string suggestedFileName, Action<string>? validateDestination)
    {
        var source = ImageTools.FrozenSnapshot(image);
        _pixelWidth = source.PixelWidth;
        _pixelHeight = source.PixelHeight;
        string name = Path.GetFileName(suggestedFileName);
        if (string.IsNullOrWhiteSpace(name)) name = "立绘";
        _suggestedFileName = name.EndsWith(".png", StringComparison.OrdinalIgnoreCase) ? name : name + ".png";
        _validateDestination = validateDestination;

        InitializeComponent();
        LightboxImage.Source = source;
        LightboxImage.Width = _pixelWidth;
        LightboxImage.Height = _pixelHeight;
        LightboxImage.RenderTransform = _imageTransform;
    }

    private Point ViewportCenter => new(LightboxViewport.ActualWidth / 2, LightboxViewport.ActualHeight / 2);

    private void WindowLoaded(object sender, RoutedEventArgs e)
    {
        _dpi = VisualTreeHelper.GetDpi(LightboxViewport);
        FitImage();
    }

    private void WindowDpiChanged(object sender, DpiChangedEventArgs e)
    {
        var center = ViewportCenter;
        _offset = new(center.X - (center.X - _offset.X) * _dpi.DpiScaleX / e.NewDpi.DpiScaleX,
            center.Y - (center.Y - _offset.Y) * _dpi.DpiScaleY / e.NewDpi.DpiScaleY);
        _dpi = e.NewDpi;
        if (_fitToWindow) FitImage();
        else ApplyTransform();
    }

    private void ViewportResized(object sender, SizeChangedEventArgs e)
    {
        if (_fitToWindow) FitImage();
        else
        {
            _offset += new Vector((e.NewSize.Width - e.PreviousSize.Width) / 2,
                (e.NewSize.Height - e.PreviousSize.Height) / 2);
            ApplyTransform();
        }
    }

    private void FitImage()
    {
        _fitToWindow = true;
        if (LightboxViewport.ActualWidth <= 0 || LightboxViewport.ActualHeight <= 0) return;
        _zoom = Math.Min(MaximumZoom, Math.Min(
            LightboxViewport.ActualWidth * _dpi.DpiScaleX / _pixelWidth,
            LightboxViewport.ActualHeight * _dpi.DpiScaleY / _pixelHeight));
        CenterImage();
    }

    private void CenterImage()
    {
        _offset = ViewportCenter - new Vector(_pixelWidth * _zoom / _dpi.DpiScaleX / 2,
            _pixelHeight * _zoom / _dpi.DpiScaleY / 2);
        ApplyTransform();
    }

    private void ApplyTransform()
    {
        _imageTransform.Matrix = new Matrix(_zoom / _dpi.DpiScaleX, 0, 0, _zoom / _dpi.DpiScaleY,
            _offset.X, _offset.Y);
        LightboxZoomLabel.Text = (_zoom * 100).ToString("0.##", CultureInfo.CurrentCulture) + "%";
        AutomationProperties.SetName(LightboxZoomLabel, "缩放 " + LightboxZoomLabel.Text);
    }

    private void ViewportMouseWheel(object sender, MouseWheelEventArgs e)
    {
        e.Handled = true;
        if (e.Delta == 0 || (e.Delta < 0 && _zoom < MinimumWheelZoom)) return;
        double next = Math.Clamp(_zoom * Math.Pow(1.2, e.Delta / 120.0), MinimumWheelZoom, MaximumZoom);
        if (next == _zoom) return;
        var pointer = e.GetPosition(LightboxViewport);
        _offset = pointer - (pointer - _offset) * (next / _zoom);
        _zoom = next;
        _fitToWindow = false;
        ApplyTransform();
    }

    private void ViewportMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (!LightboxViewport.CaptureMouse()) return;
        _dragPosition = e.GetPosition(LightboxViewport);
        e.Handled = true;
    }

    private void ViewportMouseMove(object sender, MouseEventArgs e)
    {
        if (_dragPosition is not Point previous) return;
        Point position = e.GetPosition(LightboxViewport);
        if (position == previous) return;
        _dragPosition = position;
        _fitToWindow = false;
        _offset += position - previous;
        ApplyTransform();
    }

    private void ViewportMouseUp(object sender, MouseButtonEventArgs e)
    {
        if (_dragPosition == null) return;
        LightboxViewport.ReleaseMouseCapture();
        e.Handled = true;
    }

    private void ViewportLostCapture(object sender, MouseEventArgs e) => _dragPosition = null;

    private void FitClicked(object sender, RoutedEventArgs e) => FitImage();

    private void ActualSizeClicked(object sender, RoutedEventArgs e)
    {
        _fitToWindow = false;
        _zoom = 1;
        CenterImage();
    }

    private void CloseClicked(object sender, RoutedEventArgs e) => Close();

    private void WindowKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape) return;
        e.Handled = true;
        Close();
    }

    private async void SaveClicked(object sender, RoutedEventArgs e)
    {
        if (LightboxImage.Source is not BitmapSource image) return;
        var dialog = new SaveFileDialog
        {
            Title = "另存为 PNG",
            FileName = _suggestedFileName,
            Filter = "PNG 图像 (*.png)|*.png",
            DefaultExt = ".png",
            AddExtension = true
        };
        if (dialog.ShowDialog(this) != true) return;
        LightboxSaveButton.IsEnabled = false;
        try
        {
            string destination = Path.GetFullPath(dialog.FileName);
            _validateDestination?.Invoke(destination);
            await ProjectComposition.RunOnStaAsync(_ =>
            {
                ImageTools.SavePng(image, destination);
                return true;
            });
        }
        catch (Exception error)
        {
            if (IsVisible)
                MessageBox.Show(this, error.Message, "保存 PNG 失败", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally { LightboxSaveButton.IsEnabled = true; }
    }

    protected override void OnClosed(EventArgs e)
    {
        LightboxImage.Source = null;
        base.OnClosed(e);
    }
}
