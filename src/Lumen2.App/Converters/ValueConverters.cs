using System.Globalization;
using System.Windows;
using System.Windows.Data;
using System.Windows.Media;
using Lumen2.App.Helpers;
using Lumen2.Core.Models;
using Lumen2.App.ViewModels;

namespace Lumen2.App.Converters;

/// <summary>Converts ARGB/RGB hex strings exposed by view models into WPF brushes.</summary>
public sealed class HexBrushConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        try
        {
            var color = (Color)ColorConverter.ConvertFromString(value?.ToString() ?? string.Empty)!;
            var brush = new SolidColorBrush(color);
            brush.Freeze();
            return brush;
        }
        catch (FormatException)
        {
            return Brushes.Transparent;
        }
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => Binding.DoNothing;
}

public sealed class SortModeLabelConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value is SortMode mode ? PlaylistViewModel.GetSortModeLabel(mode) : value ?? string.Empty;
    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => Binding.DoNothing;
}

/// <summary>Converts a boolean to Visibility, supporting optional "Invert" parameter.</summary>
public sealed class BoolToVisibilityConverter : IValueConverter
{
    /// <inheritdoc />
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        var flag = value is true;
        var invert = parameter is string s &&
                     (s.Equals("Invert", StringComparison.OrdinalIgnoreCase) ||
                      s.Equals("Inverse", StringComparison.OrdinalIgnoreCase));
        if (invert)
        {
            flag = !flag;
        }

        return flag ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <inheritdoc />
    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        var visible = value is Visibility v && v == Visibility.Visible;
        var invert = parameter is string s &&
                     (s.Equals("Invert", StringComparison.OrdinalIgnoreCase) ||
                      s.Equals("Inverse", StringComparison.OrdinalIgnoreCase));
        return invert ? !visible : visible;
    }
}

/// <summary>Inverts a boolean value.</summary>
public sealed class InverseBoolConverter : IValueConverter
{
    /// <inheritdoc />
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value is bool b ? !b : false;

    /// <inheritdoc />
    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value is bool b ? !b : false;
}

/// <summary>Returns Visible when an integer count is 0.</summary>
public sealed class ZeroToVisibleConverter : IValueConverter
{
    /// <inheritdoc />
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value is int count && count == 0 ? Visibility.Visible : Visibility.Collapsed;

    /// <inheritdoc />
    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        Binding.DoNothing;
}

/// <summary>Returns Visible when an integer count is greater than 0.</summary>
public sealed class NonZeroToVisibleConverter : IValueConverter
{
    /// <inheritdoc />
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        var number = value switch
        {
            int count => (double)count,
            long count => count,
            double count => count,
            float count => count,
            _ => double.NaN
        };

        return double.IsFinite(number) && number > 0d
            ? Visibility.Visible
            : Visibility.Collapsed;
    }

    /// <inheritdoc />
    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        Binding.DoNothing;
}

/// <summary>Returns Visible when value is non-null (and non-empty if string).</summary>
public sealed class NotNullToVisibilityConverter : IValueConverter
{
    /// <inheritdoc />
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        var hasValue = value is string str ? !string.IsNullOrWhiteSpace(str) : value is not null;
        return hasValue ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <inheritdoc />
    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        Binding.DoNothing;
}

/// <summary>Maps IsPlaying bool to subtle accent background brush.</summary>
public sealed class PlayingRowBrushConverter : IValueConverter
{
    private static readonly SolidColorBrush PlayingBrush = CreateFrozenBrush(0x33, 0xE9, 0x45, 0x60);

    private static SolidColorBrush CreateFrozenBrush(byte a, byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(Color.FromArgb(a, r, g, b));
        brush.Freeze();
        return brush;
    }

    /// <inheritdoc />
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value is true ? PlayingBrush : Brushes.Transparent;

    /// <inheritdoc />
    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        Binding.DoNothing;
}

/// <summary>Maps IsPaused bool to Segoe Fluent Icons Play or Pause glyph.</summary>
public sealed class PlayPauseGlyphConverter : IValueConverter
{
    /// <inheritdoc />
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value is true ? "\uE768" : "\uE769";

    /// <inheritdoc />
    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        Binding.DoNothing;
}

/// <summary>Maps IsMuted bool to Segoe Fluent Icons Mute or Volume glyph.</summary>
public sealed class MuteGlyphConverter : IValueConverter
{
    /// <inheritdoc />
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value is true ? "\uE74F" : "\uE767";

    /// <inheritdoc />
    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        Binding.DoNothing;
}

/// <summary>Maps IsExpanded bool to downward or rightward chevron glyph.</summary>
public sealed class BoolToExpandGlyphConverter : IValueConverter
{
    /// <inheritdoc />
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value is true ? "\uE70D" : "\uE76C";

    /// <inheritdoc />
    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        Binding.DoNothing;
}

/// <summary>Maps MediaType to Segoe Fluent Icons glyph.</summary>
public sealed class MediaTypeGlyphConverter : IValueConverter
{
    /// <inheritdoc />
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value switch
        {
            MediaType.Video => "\uE714",
            MediaType.Image => "\uEB9F",
            MediaType.Audio => "\uE8D6",
            MediaType.Document => "\uEA90",
            _ => "\uE8A5"
        };

    /// <inheritdoc />
    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        Binding.DoNothing;
}

/// <summary>Formats double seconds to HH:MM:SS or MM:SS.</summary>
public sealed class TimeFormatConverter : IValueConverter
{
    /// <inheritdoc />
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value is double seconds
            ? DisplayFormatHelper.FormatDuration(seconds)
            : "00:00";

    /// <inheritdoc />
    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        Binding.DoNothing;
}

/// <summary>Computes watch progress bar width from normalized progress (0..1) and container width.</summary>
public sealed class WatchProgressWidthConverter : IMultiValueConverter
{
    /// <inheritdoc />
    public object Convert(object[]? values, Type targetType, object? parameter, CultureInfo culture)
    {
        if (values is not [double progress, double width] || double.IsNaN(progress) || double.IsNaN(width))
        {
            return 0d;
        }

        var clamped = Math.Clamp(progress, 0d, 1d);
        return clamped * Math.Max(0d, width);
    }

    /// <inheritdoc />
    public object[] ConvertBack(object value, Type[] targetTypes, object parameter, CultureInfo culture) =>
        [];
}
