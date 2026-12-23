using System;
using System.Globalization;
using System.Windows.Data;

namespace NovaSonics.Converters
{
    public class FloatToPercentageConverter : IValueConverter
    {
        public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
        {
            if (value is float f)
            {
                int percent = (int)Math.Round(f * 100f);
                return parameter is "Number" ? percent.ToString(culture) : $"{percent}%";
            }
            return parameter is "Number" ? "0" : "0%";
        }

        public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => throw new NotImplementedException();
    }

    public class InverseBooleanConverter : IValueConverter
    {
        public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
        {
            return (value is bool b) && !b;
        }

        public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => throw new NotImplementedException();
    }
}
