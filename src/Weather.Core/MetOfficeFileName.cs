using System.Globalization;
using System.Text.RegularExpressions;

namespace Weather.Core;

/// <summary>
/// A Met Office file name such as 20261202T0600Z-PT0006H00M-temperature_on_pressure_levels.nc:
/// {validity time}-PT{lead hours}H{lead minutes}M-{parameter}.nc. The run (reference) time is validity minus lead.
/// The parameter must come from the name: e.g. air_temperature is the variable in both
/// temperature_at_screen_level and temperature_on_pressure_levels.
/// </summary>
public sealed partial record MetOfficeFileName(string Path, DateTime ValidTime, int LeadMinutes, string ParameterCode)
{
    public int LeadHours => LeadMinutes / 60;
    public DateTime ReferenceTime => ValidTime.AddMinutes(-LeadMinutes);

    [GeneratedRegex(@"^(?<valid>\d{8}T\d{4}Z)-PT(?<h>\d+)H(?<m>\d{2})M-(?<param>.+)\.nc$")]
    private static partial Regex Pattern();

    public static MetOfficeFileName? TryParse(string path)
    {
        var match = Pattern().Match(System.IO.Path.GetFileName(path));
        if (!match.Success
            || !DateTime.TryParseExact(match.Groups["valid"].Value, "yyyyMMdd'T'HHmm'Z'", CultureInfo.InvariantCulture,
                DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var validTime)
            || !int.TryParse(match.Groups["h"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var leadHours)
            || !int.TryParse(match.Groups["m"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var leadMinutes)
            || leadHours > (int.MaxValue - leadMinutes) / 60)
        {
            return null;
        }

        return new MetOfficeFileName(path, validTime, leadHours * 60 + leadMinutes, match.Groups["param"].Value);
    }

    public static DateTime ParseTime(string s) =>
        DateTime.ParseExact(s, "yyyyMMdd'T'HHmm'Z'", CultureInfo.InvariantCulture,
            DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal);

    public static string FormatTime(DateTime t) => t.ToUniversalTime().ToString("yyyyMMdd'T'HHmm'Z'", CultureInfo.InvariantCulture);
}
