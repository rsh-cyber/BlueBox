using System.Globalization;
using System.Windows.Data;
using BlueBox.Core;

namespace BlueBox.Desktop;

public sealed class PatchExcerptConverter : IMultiValueConverter
{
    public object Convert(object[] values, Type targetType, object parameter, CultureInfo culture)
    {
        if (values[0] is not DialogueLine line) return "";
        var language = values[1] as string;
        var reading = ProjectBrowseView.TranslationReadings(line, language).FirstOrDefault();
        return reading != null ? reading.Text.Replace("\r", "").Replace("\n", " ") : language == null ? line.PatchExcerpt : "";
    }

    public object[] ConvertBack(object value, Type[] targetTypes, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}
