using System.Globalization;

namespace AlesteCommander.Core.Files;

public enum SizeStyle { Float, Bytes }

public static class SizeFormat
{
    private static readonly string[] Units = ["", " K", " M", " G", " T", " P"];

    private static readonly NumberFormatInfo Grouped = new() { NumberGroupSeparator = " ", NumberDecimalDigits = 0 };

    /// <summary>"174", "1.5 K", "28.0 G" - the float style of Double Commander.</summary>
    public static string Format(long bytes, SizeStyle style = SizeStyle.Float)
    {
        if (bytes < 0) return "";
        if (style == SizeStyle.Bytes) return bytes.ToString("N", Grouped);
        if (bytes < 1024) return bytes.ToString(CultureInfo.InvariantCulture);
        double value = bytes;
        int unit = 0;
        while (value >= 1024 && unit < Units.Length - 1) { value /= 1024; unit++; }
        return value.ToString("0.0", CultureInfo.InvariantCulture) + Units[unit];
    }

    public static string FormatExact(long bytes) => bytes.ToString("N", Grouped);
}
