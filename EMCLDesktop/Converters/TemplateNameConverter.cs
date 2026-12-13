using System.Globalization;
using Avalonia.Data.Converters;
using EMCLDesktop.ViewModels;

namespace EMCLDesktop.Converters;

public sealed class TemplateNameConverter : IMultiValueConverter
{
    public static TemplateNameConverter Instance { get; } = new();
    public object Convert(IList<object?> values, Type targetType, object? parameter, CultureInfo culture)
    {
        if (values.Count < 2 || values[0] is not string name || values[1] is not ConnectionWorkspaceViewModel workspace)
            return "";
        return workspace.HasTemplateChanges(name) ? $"{name} •" : name;
    }
}
