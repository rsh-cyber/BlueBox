using System.Globalization;
using System.Windows;
using System.Windows.Data;
using BlueBox.Core;

namespace BlueBox.Desktop;

public sealed class AuxTranslatedBadgeConverter : IMultiValueConverter
{
    public static readonly DependencyProperty ContextProperty = DependencyProperty.RegisterAttached(
        "Context", typeof(object), typeof(AuxTranslatedBadgeConverter),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.Inherits));

    public static readonly DependencyProperty BatchModeProperty = DependencyProperty.RegisterAttached(
        "BatchMode", typeof(Visibility), typeof(AuxTranslatedBadgeConverter),
        new FrameworkPropertyMetadata(Visibility.Collapsed, FrameworkPropertyMetadataOptions.Inherits));

    public static readonly DependencyProperty BatchSelectionProperty = DependencyProperty.RegisterAttached(
        "BatchSelection", typeof(object), typeof(AuxTranslatedBadgeConverter),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.Inherits));

    public static object? GetContext(DependencyObject target) => target.GetValue(ContextProperty);
    public static void SetContext(DependencyObject target, object? value) => target.SetValue(ContextProperty, value);

    public static Visibility GetBatchMode(DependencyObject target) => (Visibility)target.GetValue(BatchModeProperty);
    public static void SetBatchMode(DependencyObject target, Visibility value) => target.SetValue(BatchModeProperty, value);

    public static object? GetBatchSelection(DependencyObject target) => target.GetValue(BatchSelectionProperty);
    public static void SetBatchSelection(DependencyObject target, object? value) => target.SetValue(BatchSelectionProperty, value);

    public object Convert(object[] values, Type targetType, object parameter, CultureInfo culture) =>
        values is [DialogueLine line, Predicate<DialogueLine> hasTranslation] && hasTranslation(line)
            ? Visibility.Visible : Visibility.Collapsed;

    public object[] ConvertBack(object value, Type[] targetTypes, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

public sealed class AuxBatchCheckedConverter : IMultiValueConverter
{
    public object Convert(object[] values, Type targetType, object parameter, CultureInfo culture) =>
        values is [DialogueLine line, Predicate<DialogueLine> isChecked] && isChecked(line);

    public object[] ConvertBack(object value, Type[] targetTypes, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}
