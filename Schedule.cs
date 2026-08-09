using System.Globalization;

namespace AmazonStockCheck;

/// <summary>
/// Daily window during which polling is allowed. Outside it the watcher sleeps instead of
/// spending its request budget on hours nobody would act on an alert anyway.
/// </summary>
public sealed class Schedule
{
    private readonly TimeOnly _from;
    private readonly TimeOnly _to;

    public bool AlwaysActive { get; }

    private Schedule(bool alwaysActive, TimeOnly from = default, TimeOnly to = default)
    {
        AlwaysActive = alwaysActive;
        _from = from;
        _to = to;
    }

    public static Schedule AlwaysOn { get; } = new(alwaysActive: true);

    /// <summary>
    /// Builds a window from two "HH:mm" strings. Blank values, an unparseable value, or a
    /// zero-length window all mean "run around the clock" - a broken schedule string should
    /// not silently stop the watcher from ever running.
    /// </summary>
    public static Schedule Parse(string? from, string? to, out string? warning)
    {
        warning = null;

        if (string.IsNullOrWhiteSpace(from) || string.IsNullOrWhiteSpace(to))
            return AlwaysOn;

        if (!TryParseTime(from, out var start) || !TryParseTime(to, out var end))
        {
            warning = $"Could not read active hours \"{from}\"-\"{to}\" (expected HH:mm) - running around the clock.";
            return AlwaysOn;
        }

        if (start == end)
        {
            warning = "Active hours start and end are identical - running around the clock.";
            return AlwaysOn;
        }

        return new Schedule(alwaysActive: false, start, end);
    }

    // "%H" rather than "H": a single-character format string is read as a standard specifier,
    // and TimeOnly throws FormatException on an unknown one instead of returning false.
    private static readonly string[] TimeFormats = { "HH:mm", "H:mm", "HH.mm", "H.mm", "%H", "HH" };

    private static bool TryParseTime(string value, out TimeOnly time)
    {
        try
        {
            return TimeOnly.TryParseExact(value.Trim(), TimeFormats,
                CultureInfo.InvariantCulture, DateTimeStyles.None, out time);
        }
        catch (FormatException)
        {
            time = default;
            return false;
        }
    }

    public bool IsActive(DateTime now)
    {
        if (AlwaysActive) return true;

        var t = TimeOnly.FromDateTime(now);

        // A window that ends before it starts wraps past midnight, e.g. 22:00-07:00.
        return _from <= _to
            ? t >= _from && t < _to
            : t >= _from || t < _to;
    }

    /// <summary>When polling may resume. Equals <paramref name="now"/> if it already may.</summary>
    public DateTime NextStart(DateTime now)
    {
        if (IsActive(now)) return now;

        var today = now.Date + _from.ToTimeSpan();
        return today > now ? today : today.AddDays(1);
    }

    public string Describe() =>
        AlwaysActive ? "around the clock" : $"{_from:HH\\:mm}-{_to:HH\\:mm} daily";
}
