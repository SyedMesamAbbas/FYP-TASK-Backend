namespace HouseofTutorAPI.Services;

/// <summary>
/// The one stored form of a weekly slot: day "Tue", time "5:00-6:00 pm".
/// Text that cannot be read safely is returned unchanged.
/// </summary>
public static class SlotFormat
{
    private static readonly string[] Days =
        { "Monday", "Tuesday", "Wednesday", "Thursday", "Friday", "Saturday", "Sunday" };

    public static string? Day(string? day)
    {
        var text = day?.Trim();
        if (string.IsNullOrEmpty(text) || text.Length < 3) return day;
        var match = Days.FirstOrDefault(d => d.StartsWith(text, StringComparison.OrdinalIgnoreCase));
        return match == null ? day : match[..3];
    }

    public static string? Time(string? time)
    {
        if (!ClassRules.TryClassTime(time, out var start, out var end)) return time;

        // TimeOnly.MaxValue stands for a class that ends at midnight.
        var until = end == TimeOnly.MaxValue ? TimeOnly.MinValue : end;
        var text = string.Format(System.Globalization.CultureInfo.InvariantCulture,
            "{0:h:mm}-{1:h:mm} {2}", start, until, until.Hour < 12 ? "am" : "pm");

        // Only one am/pm is written, so keep the original when that would change the hours.
        return ClassRules.TryClassTime(text, out var from, out var to) && from == start && to == end
            ? text
            : time;
    }
}
