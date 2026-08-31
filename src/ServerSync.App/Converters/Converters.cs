using System.Globalization;
using System.Windows;
using System.Windows.Data;
using System.Windows.Media;

namespace ServerSync.App.Converters;

/// <summary>bool → Visibility。</summary>
public sealed class BoolToVisibilityConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value is bool b && b ? Visibility.Visible : Visibility.Collapsed;

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

/// <summary>bool 取反后转 Visibility。用于"环境未就绪时才显示待办清单"。</summary>
public sealed class InverseBoolToVisibilityConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        var flag = value is bool b && b;
        return flag ? Visibility.Collapsed : Visibility.Visible;
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

/// <summary>数值大于 0 时显示。用于冲突/问题计数区块。</summary>
public sealed class CountToVisibilityConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        var count = value switch
        {
            int i => i,
            ulong u => (int)Math.Min(u, int.MaxValue),
            long l => (int)Math.Min(l, int.MaxValue),
            _ => 0,
        };

        return count > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

/// <summary>非 null 时显示。用于告警条。</summary>
public sealed class NullToVisibilityConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value is null ? Visibility.Collapsed : Visibility.Visible;

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

/// <summary>有阻塞项时显示橙色，否则绿色。</summary>
public sealed class BoolToStatusBrushConverter : IValueConverter
{
    private static readonly SolidColorBrush Warn =
        new(Color.FromRgb(0xBA, 0x75, 0x17));

    private static readonly SolidColorBrush Ok =
        new(Color.FromRgb(0x1D, 0x9E, 0x75));

    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value is bool hasBlockers && hasBlockers ? Warn : Ok;

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

/// <summary>字符串颜色值 → Brush。差异行的类型着色用。</summary>
public sealed class StringToBrushConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        if (value is string hex && !string.IsNullOrWhiteSpace(hex))
        {
            try
            {
                return (SolidColorBrush)new BrushConverter().ConvertFrom(hex)!;
            }
            catch (Exception ex) when (ex is FormatException or NotSupportedException)
            {
                // 落到默认色
            }
        }

        return new SolidColorBrush(Color.FromRgb(0x6B, 0x6B, 0x66));
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

/// <summary>
/// 0.10 ↔ 10：选项内部存小数比例，UI 显示百分比整数。
/// </summary>
public sealed class RatioToPercentConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        if (value is double d)
        {
            return Math.Round(d * 100).ToString(CultureInfo.InvariantCulture);
        }

        return "0";
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        if (value is string s &&
            double.TryParse(s.TrimEnd('%'), NumberStyles.Float,
                CultureInfo.InvariantCulture, out var n))
        {
            return Math.Clamp(n, 0, 100) / 100.0;
        }

        return 0.10;
    }
}
