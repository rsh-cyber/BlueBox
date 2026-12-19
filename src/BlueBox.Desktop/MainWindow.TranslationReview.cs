using System.Windows;
using System.Windows.Controls;
using BlueBox.Core;

namespace BlueBox.Desktop;

public partial class MainWindow
{
    internal sealed record FailedTranslation(DialogueLine Line, string Id, string OriginalHash, string Language,
        AuxiliaryTranslationEntry? AtFailure)
    {
        internal bool CanRetry(AuxiliaryTranslationSnapshot current, string language, BatchTranslationPolicy policy)
        {
            if (language != Language || Line.Id != Id ||
                AuxiliaryTranslationStore.HashOriginal(Line.Original) != OriginalHash) return false;
            current.TryGet(Line, language, out var now);
            // A newer hand edit or single-line translation is never the version that failed.
            return now == AtFailure && (now == null || policy == BatchTranslationPolicy.OverwriteExisting);
        }
    }

    internal static string TranslationDisclosure(TranslationSettings settings, IReadOnlyList<DialogueLine> pending)
    {
        bool machine = TextTranslationEngine.IsMachineTranslation(settings.PresetId);
        string endpoint = TextTranslationEngine.NormalizeEndpointUri(settings.BaseUrl, settings.PresetId).IdnHost;
        var groups = pending.GroupBy(line => line.SourceLayer switch
        {
            "patch" => "更新补丁",
            "external" => "外置语言",
            _ => line.IsMainStoryText ? "主剧本" : "其他文本"
        }).Select(group => $"{group.Key} {group.Count():N0} 条");
        string fields = machine
            ? "发送原文和目标语言。启用术语保护时，命中词可先替换为占位符。不发送上文、说话人和术语备注。"
            : "发送原文、目标语言和提示词。模板可能包含说话人、命中的术语原文和译名。" +
                (settings.ContextWindow <= 0 ? "已关闭上文。" :
                    $"每句还可能包含同脚本最多 {Math.Min(10, settings.ContextWindow)} 组已译上文及译文，含未勾选的上文。");
        return $"服务地址　{endpoint}\n目标语言　{EmbeddedMultilingualText.LanguageDisplayName(settings.TargetLanguage)}\n" +
            $"本次待发 {pending.Count:N0} 条　{string.Join("、", groups)}\n\n{fields}\n\n" +
            (machine ? "脱敏示例　原文「……」 → 目标语言" : "脱敏示例　角色甲「……」　术语 A → 译名 B") +
            "\n服务商可能按调用或用量收费。";
    }

    internal static IReadOnlyList<GlossaryEntry> TranslationTerms(IReadOnlyList<GlossaryEntry> glossary, bool includeNotes) =>
        includeNotes ? glossary : glossary.Select(term => term.Note is { Length: > 0 } ? term with { Note = "" } : term).ToArray();

    private async Task<IReadOnlyList<GlossaryEntry>> ReviewRequestAsync(AuxiliaryOperation operation,
        TranslationSettings settings, IReadOnlyList<GlossaryEntry> glossary, IReadOnlyList<DialogueLine> pending)
    {
        var token = operation.Cancellation.Token;
        token.ThrowIfCancellationRequested();
        if (pending.Count == 0 || TextTranslationEngine.NormalizeEndpointUri(settings.BaseUrl, settings.PresetId).IsLoopback)
            return TranslationTerms(glossary, false);
        string summary = TranslationDisclosure(settings, pending);
        bool allowNotes = !TextTranslationEngine.IsMachineTranslation(settings.PresetId) &&
            glossary.Any(term => !string.IsNullOrWhiteSpace(term.Note));
        bool? consent = await Dispatcher.InvokeAsync(() =>
        {
            if (_closeRequested || !ReferenceEquals(operation, _auxOperation)) return (bool?)null;
            var body = new StackPanel { Margin = new Thickness(22) };
            body.Children.Add(new TextBlock { Text = summary, TextWrapping = TextWrapping.Wrap });
            var notes = new CheckBox { Content = "本次允许发送命中术语的备注", IsChecked = false, Margin = new Thickness(0, 14, 0, 0) };
            if (allowNotes) body.Children.Add(notes);
            var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right,
                Margin = new Thickness(0, 16, 0, 0) };
            var cancel = new Button { Content = "取消", IsCancel = true, IsDefault = true, Padding = new Thickness(16, 5, 16, 5) };
            var send = new Button { Content = "确认发送", Padding = cancel.Padding, Margin = new Thickness(10, 0, 0, 0) };
            buttons.Children.Add(cancel);
            buttons.Children.Add(send);
            body.Children.Add(buttons);
            var dialog = new Window
            {
                Owner = this, Title = "确认发送到远程翻译服务", ShowInTaskbar = false,
                WindowStartupLocation = WindowStartupLocation.CenterOwner, ResizeMode = ResizeMode.NoResize,
                Width = 470, SizeToContent = SizeToContent.Height, Content = body
            };
            send.Click += (_, _) => dialog.DialogResult = true;
            return dialog.ShowDialog() == true ? allowNotes && notes.IsChecked == true : (bool?)null;
        }, System.Windows.Threading.DispatcherPriority.Normal, token);
        token.ThrowIfCancellationRequested();
        if (consent == null) throw new InvalidOperationException("已取消远程翻译，未发送文案。");
        return TranslationTerms(glossary, consent.Value);
    }
}
