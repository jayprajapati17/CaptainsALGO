namespace AlgoData.Models;

/// <summary>
/// The one place that knows about the exchange's timezone. The Indian exchange runs on India Standard Time and every "market
/// clock" question -- what time is it on the exchange, which trading date is it, which weekday -- is answered here with the real
/// IST timezone (TimeZoneInfo), never with a hard-coded offset. Instants are stored and passed around as DateTimeOffset (UTC now);
/// time settings such as SessionStartTime "09:15" are IST wall-clock values compared against the IST value of the instant.
/// Windows knows the zone as "India Standard Time", Linux / macOS as "Asia/Kolkata" (Linux needs the tzdata package).
/// </summary>
public static class MarketTime
{
    /// <summary>India Standard Time.</summary>
    public static readonly TimeZoneInfo Ist = FindIst();

    private static TimeZoneInfo FindIst()
    {
        foreach (var id in new[] { "India Standard Time", "Asia/Kolkata" })
        {
            try { return TimeZoneInfo.FindSystemTimeZoneById(id); }
            catch (TimeZoneNotFoundException) { }
            catch (InvalidTimeZoneException) { }
        }
        throw new TimeZoneNotFoundException("The India Standard Time zone ('India Standard Time' / 'Asia/Kolkata') was not found on this machine. On Linux install the tzdata package.");
    }

    /// <summary>The current instant, expressed in IST.</summary>
    public static DateTimeOffset Now => ToIst(DateTimeOffset.UtcNow);

    /// <summary>The same instant expressed in IST (for time-of-day / weekday / date comparisons and for display).</summary>
    public static DateTimeOffset ToIst(this DateTimeOffset value) => TimeZoneInfo.ConvertTime(value, Ist);

    /// <summary>The same instant for a nullable timestamp.</summary>
    public static DateTimeOffset? ToIst(this DateTimeOffset? value) => value is null ? null : ToIst(value.Value);

    /// <summary>The exchange (IST) calendar date right now.</summary>
    public static DateOnly Today => DateOf(DateTimeOffset.UtcNow);

    /// <summary>The IST calendar date of an instant, whatever offset it carries.</summary>
    public static DateOnly DateOf(DateTimeOffset value) => DateOnly.FromDateTime(ToIst(value).DateTime);

    /// <summary>The IST wall-clock time of an instant, whatever offset it carries.</summary>
    public static TimeOnly TimeOf(DateTimeOffset value) => TimeOnly.FromDateTime(ToIst(value).DateTime);

    /// <summary>The IST weekday of an instant.</summary>
    public static DayOfWeek DayOfWeekOf(DateTimeOffset value) => ToIst(value).DayOfWeek;

    /// <summary>An IST wall-clock value (Kind unspecified, e.g. an index candle's start time) as an instant.</summary>
    public static DateTimeOffset FromIstWallClock(DateTime wallClock)
    {
        var unspecified = DateTime.SpecifyKind(wallClock, DateTimeKind.Unspecified);
        return new DateTimeOffset(unspecified, Ist.GetUtcOffset(unspecified));
    }

    /// <summary>Midnight (start of the IST trading day) of the given date, as an instant.</summary>
    public static DateTimeOffset StartOfDay(DateOnly day) => FromIstWallClock(day.ToDateTime(TimeOnly.MinValue));
}
