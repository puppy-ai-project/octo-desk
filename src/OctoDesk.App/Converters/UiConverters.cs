using System.Globalization;
using Avalonia.Controls;
using Avalonia.Data.Converters;
using Avalonia.Media;

namespace OctoDesk.App.Converters;

internal static class ThemeResourceLookup
{
    public static object ResolveBrush(string key, IBrush fallback)
    {
        var app = Avalonia.Application.Current;
        if (app is not null && app.TryFindResource(key, app.ActualThemeVariant, out var resource) && resource is not null)
        {
            return resource;
        }

        return fallback;
    }
}

public sealed class BoolToTabBgConverter : IValueConverter
{
    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
        => value is true ? ThemeResourceLookup.ResolveBrush("SelectionBrush", Brushes.White) : Brushes.Transparent;

    public object? ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        => throw new NotSupportedException();
}

public sealed class BoolToTabBorderConverter : IValueConverter
{
    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
        => value is true ? ThemeResourceLookup.ResolveBrush("AccentBrush", Brushes.DodgerBlue) : Brushes.Transparent;

    public object? ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        => throw new NotSupportedException();
}

public sealed class BoolToStatusBrushConverter : IValueConverter
{
    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
        => value is true
            ? ThemeResourceLookup.ResolveBrush("SuccessBrush", Brushes.Green)
            : ThemeResourceLookup.ResolveBrush("MutedBrush", Brushes.Gray);

    public object? ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        => throw new NotSupportedException();
}

public sealed class BoolToTestBgConverter : IValueConverter
{
    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
        => value is true
            ? ThemeResourceLookup.ResolveBrush("SuccessSoftBrush", Brushes.LightGreen)
            : ThemeResourceLookup.ResolveBrush("SurfaceSecondaryBrush", Brushes.LightGray);

    public object? ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        => throw new NotSupportedException();
}

public sealed class BoolToTestFgConverter : IValueConverter
{
    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
        => value is true
            ? ThemeResourceLookup.ResolveBrush("SuccessBrush", Brushes.Green)
            : ThemeResourceLookup.ResolveBrush("TextBrush", Brushes.Black);

    public object? ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        => throw new NotSupportedException();
}
