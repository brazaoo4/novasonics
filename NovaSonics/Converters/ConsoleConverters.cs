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

public sealed class PriorityListHeightConverter : IMultiValueConverter
{
    public object Convert(object[] values, Type targetType, object parameter, CultureInfo culture)
    {
        if (values is not [int count, double area, System.Windows.Thickness padding, double heading, double excluded])
            return double.NaN;

        // Share the remaining space equally. Below 57 DIPs per row, let the
        // single list scroll. Reserve the card border, group margins and DPI rounding.
        double available = area - padding.Top - padding.Bottom - heading - excluded - 6;
        return Math.Clamp(Math.Floor(available), 57d * count, 81d * count);
    }

    public object[] ConvertBack(object value, Type[] targetTypes, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

public sealed class MatchesConverter : IMultiValueConverter
{
    public object Convert(object[] values, Type targetType, object parameter, CultureInfo culture) =>
        values.Length == 2 && values[0]?.ToString() == values[1]?.ToString();

    public object[] ConvertBack(object value, Type[] targetTypes, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

public sealed partial class DeviceIconConverter : IValueConverter, IMultiValueConverter
{
    [GeneratedRegex(@"\b(?:mic(?:rophone)?|input)\b", RegexOptions.IgnoreCase)]
    private static partial Regex CaptureDevicePattern();

    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
        value is AudioDeviceModel device ? IconFor(device.Name, device.Description) : "Devices";

    // The Devices list keeps row instances across endpoint refreshes. Observe
    // both labels there so a renamed or reconnected device gets the right icon.
    public object Convert(object[] values, Type targetType, object parameter, CultureInfo culture) =>
        values is [string name, string description] ? IconFor(name, description) : "Devices";

    private static string IconFor(string name, string description)
    {
        string text = $"{name} {description}";
        bool Has(string part) => text.Contains(part, StringComparison.OrdinalIgnoreCase);
        if (CaptureDevicePattern().IsMatch(text)) return "Mic";
        if (AudioDeviceModel.IsNovaHeadsetName(name, description) || Has("head") || Has("earphone")) return "Headphones";
        return Has("display") || Has("HDMI") || Has("monitor") || Has("NVIDIA") ? "Monitor" : "Devices";
    }

    public object[] ConvertBack(object value, Type[] targetTypes, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();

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
