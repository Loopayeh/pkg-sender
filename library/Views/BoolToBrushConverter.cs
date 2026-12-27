using System;
using System.Globalization;
using Avalonia;
using Avalonia.Data.Converters;
using Avalonia.Media;

namespace PkgSender.Views;

public sealed class Ps5CardBackgroundConverter : IValueConverter
{
    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
        => new SolidColorBrush(Color.Parse(value is true ? "#27272A" : "#222225"));

    public object? ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        => throw new NotSupportedException();
}

public sealed class Ps5ImageBackgroundConverter : IValueConverter
{
    // Opaque for both: rounded image corners are only visible on a solid bg.
    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
        => new SolidColorBrush(Color.Parse("#141416"));

    public object? ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        => throw new NotSupportedException();
}

public sealed class SelectedBorderConverter : IValueConverter
{
    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
        => new SolidColorBrush(Color.Parse(value is true ? "#ECECEF" : "#26FFFFFF"));

    public object? ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        => throw new NotSupportedException();
}

/// <summary>Image format badge colors, mirrored from pkg-viewer's
/// per-format icons (dominant hues): pkg blue, exfat teal,
/// ffpfsc gold, ffpkg purple.</summary>
public sealed class FormatBadgeConverter : IValueConverter
{
    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
        => (value as string)?.ToLowerInvariant() switch
        {
            "exfat" => new SolidColorBrush(Color.Parse("#4FC7A4")),
            "ffpfsc" => new SolidColorBrush(Color.Parse("#E5B25C")),
            "ffpkg" => new SolidColorBrush(Color.Parse("#B07AC9")),
            _ => new SolidColorBrush(Color.Parse("#D4D4D8")),
        };

    public object? ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        => throw new NotSupportedException();
}

public sealed class Ps5CardPaddingConverter : IValueConverter
{
    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
        => new Thickness(10);

    public object? ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        => throw new NotSupportedException();
}

/// <summary>Finished queue rows get a green tint so they read as a group,
/// fully separated from the active rows above.</summary>
public sealed class SentRowBackgroundConverter : IValueConverter
{
    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
        => new SolidColorBrush(Color.Parse(value is true ? "#16241E" : "#28282C"));

    public object? ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        => throw new NotSupportedException();
}

/// <summary>State text of finished rows turns green, active stays blue.</summary>
public sealed class SentStateTextConverter : IValueConverter
{
    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
        => new SolidColorBrush(Color.Parse(value is true ? "#4FD1A1" : "#E4E4E7"));

    public object? ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        => throw new NotSupportedException();
}
