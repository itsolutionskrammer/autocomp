using System.Globalization;
using Avalonia.Data.Converters;

namespace AutoComp.Mac;

public static class Converters
{
    /// <summary>true, wenn der Wert (Enum) dem ConverterParameter entspricht – für Classes.x="{Binding …}" (Farbe per Stil, sonst Themenfarbe).</summary>
    public static readonly IValueConverter Is = new IsConverter();

    sealed class IsConverter : IValueConverter
    {
        public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) => value?.ToString() == parameter as string;
        public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => throw new NotSupportedException();
    }
}
