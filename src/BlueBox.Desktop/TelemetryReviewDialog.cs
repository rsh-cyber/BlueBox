using System.Text.Json;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using BlueBox.Core;

namespace BlueBox.Desktop;

internal static class TelemetryReviewDialog
{
    internal static string Format(TelemetryEventEnvelope envelope)
    {
        using var document = JsonDocument.Parse(TelemetrySanitizer.ValidateAndSerialize(envelope));
        return JsonSerializer.Serialize(document.RootElement, DataJson.Options);
    }

    internal static bool ReviewTool(FrameworkElement host, string json, string explanation, string confirmText)
    {
        using var document = JsonDocument.Parse(json);
        if (!document.RootElement.TryGetProperty("kind", out var kind) || !kind.ValueEquals(CommunityToolSubmission.Kind))
            throw new InvalidDataException("投稿记录已改变，请刷新发件箱。");
        var payload = document.RootElement.GetProperty("payload");
        string script = payload.GetProperty("script").GetString()!;
        string caption = $"{payload.GetProperty("name").GetString()?.ReplaceLineEndings(" ")} · 修订 {payload.GetProperty("revision")}";
        return Show(Window.GetWindow(host), "工具投稿", caption + "\n" + explanation, json, confirmText,
            "仅提交你有权分享的内容。蓝匣不会执行投稿脚本。", script).Confirmed;
    }

    internal static (bool Confirmed, string? UserNote) Show(Window? owner, string title, string explanation, string json,
        string confirmButtonText = "确认发送", string? footerHint = null, string? toolScript = null)
    {
        var dialog = new Window
        {
            Owner = owner,
            Title = title,
            Width = 720,
            Height = 580,
            MinWidth = 480,
            MinHeight = 410,
            ShowInTaskbar = false,
            WindowStartupLocation = owner == null ? WindowStartupLocation.CenterScreen : WindowStartupLocation.CenterOwner
        };
        var content = new Grid { Margin = new(20) };
        content.RowDefinitions.Add(new() { Height = GridLength.Auto });
        content.RowDefinitions.Add(new() { Height = new GridLength(1, GridUnitType.Star) });
        content.RowDefinitions.Add(new() { Height = GridLength.Auto });
        content.RowDefinitions.Add(new() { Height = GridLength.Auto });
        content.Children.Add(new TextBlock { Text = explanation, TextWrapping = TextWrapping.Wrap, Margin = new(0, 0, 0, 10) });

        var preview = new TextBox
        {
            Text = json,
            IsReadOnly = true,
            IsUndoEnabled = false,
            FontFamily = new FontFamily("Consolas, Microsoft YaHei UI"),
            TextWrapping = TextWrapping.NoWrap,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto
        };
        AutomationProperties.SetName(preview, "脱敏 JSON");
        FrameworkElement body = preview;
        if (toolScript != null)
        {
            var tabs = new TabControl();
            var source = new TextBox
            {
                Text = toolScript, IsReadOnly = true, IsUndoEnabled = false,
                FontFamily = preview.FontFamily, VerticalContentAlignment = VerticalAlignment.Top,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Auto, VerticalScrollBarVisibility = ScrollBarVisibility.Auto
            };
            AutomationProperties.SetName(source, "投稿源码");
            var details = new TextBox
            {
                Text = FormatTool(json), IsReadOnly = true, IsUndoEnabled = false,
                VerticalContentAlignment = VerticalAlignment.Top, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                TextWrapping = TextWrapping.Wrap
            };
            AutomationProperties.SetName(details, "投稿说明");
            tabs.Items.Add(new TabItem { Header = "工具说明", Content = details });
            tabs.Items.Add(new TabItem { Header = "完整源码", Content = source });
            tabs.Items.Add(new TabItem { Header = "原始 JSON", Content = preview });
            body = tabs;
        }
        Grid.SetRow(body, 1);
        content.Children.Add(body);

        var note = new TextBox { MaxLength = 500, AcceptsReturn = true, MinHeight = 46,
            TextWrapping = TextWrapping.Wrap, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        AutomationProperties.SetName(note, "可选附言");
        var noteBox = new StackPanel { Margin = new(0, 12, 0, 12) };
        noteBox.Children.Add(new TextBlock { Text = "可选附言（最多 500 字）", Margin = new(0, 0, 0, 4) });
        noteBox.Children.Add(note);
        Grid.SetRow(noteBox, 2);
        if (toolScript == null) content.Children.Add(noteBox);

        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right,
            Margin = toolScript == null ? new Thickness() : new Thickness(0, 10, 0, 0) };
        buttons.Children.Add(new Button { Content = "取消", IsCancel = true, IsDefault = toolScript != null, Margin = new(0, 0, 8, 0) });
        var consent = new Button { Content = confirmButtonText };
        consent.SetResourceReference(FrameworkElement.StyleProperty, "Primary");
        consent.Click += (_, _) => dialog.DialogResult = true;
        buttons.Children.Add(consent);
        FrameworkElement footer = buttons;
        if (!string.IsNullOrEmpty(footerHint))
        {
            var columns = new Grid();
            columns.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) });
            columns.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
            var hint = new TextBlock
            {
                Text = footerHint, TextWrapping = TextWrapping.Wrap, TextTrimming = TextTrimming.None,
                VerticalAlignment = VerticalAlignment.Center, FontSize = 11, Margin = new(0, 0, 12, 0)
            };
            hint.SetResourceReference(TextBlock.ForegroundProperty, "Muted");
            Grid.SetColumn(buttons, 1);
            columns.Children.Add(hint);
            columns.Children.Add(buttons);
            footer = columns;
        }
        Grid.SetRow(footer, 3);
        content.Children.Add(footer);
        dialog.Content = content;
        return dialog.ShowDialog() == true ? (true, note.Text) : (false, null);
    }

    private static string FormatTool(string json)
    {
        using var document = JsonDocument.Parse(json);
        var payload = document.RootElement.GetProperty("payload");
        string dependencies = string.Join("、", payload.GetProperty("dependencies").EnumerateArray().Select(item => item.GetString()));
        return $"工具　{payload.GetProperty("name")} · {payload.GetProperty("id")}\n" +
            $"分类　{payload.GetProperty("category")}\n" +
            $"运行环境　{payload.GetProperty("runtime")}\n" +
            $"依赖　{(dependencies.Length == 0 ? "无额外依赖" : dependencies)}\n\n" +
            $"用途\n{payload.GetProperty("summary")}\n\n用法\n{payload.GetProperty("usage")}\n\n" +
            $"验证说明\n{payload.GetProperty("lastVerifiedNote")}";
    }
}
