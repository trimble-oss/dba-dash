namespace DBADashWeb.Tree;

/// <summary>The date range chosen at the top of the page.  Held in UTC, and shown in the person's time zone.</summary>
public sealed record DateRangeSelection
{
    /// <summary>The ranges the Windows app offers</summary>
    public static readonly IReadOnlyList<(string Text, TimeSpan Span)> Ranges =
    [
        ("5 Mins", TimeSpan.FromMinutes(5)), ("10 Mins", TimeSpan.FromMinutes(10)), ("15 Mins", TimeSpan.FromMinutes(15)), ("30 Mins", TimeSpan.FromMinutes(30)),
        ("1 Hr", TimeSpan.FromHours(1)), ("2 Hr", TimeSpan.FromHours(2)), ("3 Hr", TimeSpan.FromHours(3)), ("6 Hr", TimeSpan.FromHours(6)), ("12 Hr", TimeSpan.FromHours(12)),
        ("1 Day", TimeSpan.FromDays(1)), ("2 Days", TimeSpan.FromDays(2)), ("3 Days", TimeSpan.FromDays(3)), ("7 Days", TimeSpan.FromDays(7)), ("14 Days", TimeSpan.FromDays(14)),
        ("28 Days", TimeSpan.FromDays(28)), ("30 Days", TimeSpan.FromDays(30)), ("60 Days", TimeSpan.FromDays(60)), ("90 Days", TimeSpan.FromDays(90)), ("180 Days", TimeSpan.FromDays(180)),
        ("1 year", TimeSpan.FromDays(365))
    ];

    public static readonly DateRangeSelection Default = Last(TimeSpan.FromHours(1));

    private DateRangeSelection()
    {
    }

    /// <summary>Up to now, or null for fixed dates</summary>
    public TimeSpan? Span { get; private init; }

    private DateTime CustomFromUtc { get; init; }
    private DateTime CustomToUtc { get; init; }

    public static DateRangeSelection Last(TimeSpan span) => new() { Span = span };

    /// <summary>Fixed dates in a time zone.  Null if they aren't a range.</summary>
    public static DateRangeSelection? Between(DateTime from, DateTime to, TimeZoneInfo zone) => Between(ToUtc(from, zone), ToUtc(to, zone));

    public static DateRangeSelection? Between(DateTime fromUtc, DateTime toUtc) => toUtc > fromUtc ? new DateRangeSelection { CustomFromUtc = fromUtc, CustomToUtc = toUtc } : null;

    public string Text => Span is { } span ? Ranges.FirstOrDefault(r => r.Span == span).Text ?? span.ToString() : "Custom";

    /// <summary>The dates now.  From the start of the hour for more than two hours, as in the Windows app.</summary>
    public (DateTime FromUtc, DateTime ToUtc) At(DateTime utcNow)
    {
        if (Span is not { } span) return (CustomFromUtc, CustomToUtc);
        var from = utcNow - span;
        return (span.TotalMinutes > 120 ? new DateTime(from.Year, from.Month, from.Day, from.Hour, 0, 0, DateTimeKind.Utc) : from, utcNow);
    }

    private static DateTime ToUtc(DateTime local, TimeZoneInfo zone)
    {
        local = DateTime.SpecifyKind(local, DateTimeKind.Unspecified);
        // A time skipped when the clocks go forward doesn't exist, so the hour after is used
        return TimeZoneInfo.ConvertTimeToUtc(zone.IsInvalidTime(local) ? local.AddHours(1) : local, zone);
    }
}
