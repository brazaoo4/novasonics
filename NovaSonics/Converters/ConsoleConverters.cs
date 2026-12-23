using System;
using System.Globalization;
using System.Text.RegularExpressions;
using System.Windows.Data;
using NovaSonics.Models;

namespace NovaSonics.Converters;

public sealed class RankConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
        value is int rank ? (rank + 1).ToString(culture) : string.Empty;

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

public sealed class MatchesConverter : IMultiValueConverter
{
    public object Convert(object[] values, Type targetType, object parameter, CultureInfo culture) =>
        values.Length == 2 && values[0]?.ToString() == values[1]?.ToString();

    public object[] ConvertBack(object value, Type[] targetTypes, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

public sealed partial class DeviceIconConverter : IValueConverter
{
    [GeneratedRegex(@"\b(?:mic(?:rophone)?|input)\b", RegexOptions.IgnoreCase)]
    private static partial Regex CaptureDevicePattern();

    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        if (value is not AudioDeviceModel device) return "Devices";
        string text = $"{device.Name} {device.Description}";
        bool Has(string part) => text.Contains(part, StringComparison.OrdinalIgnoreCase);
        if (CaptureDevicePattern().IsMatch(text)) return "Mic";
        if (device.IsNovaHeadset || Has("head")) return "Headphones";
        return Has("display") || Has("HDMI") || Has("monitor") || Has("NVIDIA") ? "Monitor" : "Devices";
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

public sealed class BalanceTextConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
        value is not float balance || Math.Abs(balance) < 0.005f ? "Balanced" :
        string.Create(culture, $"{(balance < 0 ? "Chat" : "Game and Media")} reduced by {Math.Abs(balance):P0}");

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}
