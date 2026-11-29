using System.Globalization;
using System.Text.RegularExpressions;

namespace QuotaMonitor.Core;

public static partial class QuotaPace
{
    private static readonly TimeSpan ClockSkewAllowance = TimeSpan.FromMinutes(5);

    /// <summary>
    /// Computes the expected remaining quota fraction in [0, 1] at <paramref name="now"/> under an even burn pace
    /// across the bucket's window ending at <see cref="Bucket.Reset"/>.
    /// Returns <see langword="null"/> when the bucket is disabled, stale/expired, has no percentage fraction,
    /// has no future reset time, has an unrecognized window length, or has a reset time beyond its window length.
    /// </summary>
    public static double? EvenPaceRemaining(Bucket bucket, DateTimeOffset observed, DateTimeOffset now, TimeSpan maxAge)
    {
        if (bucket.Disabled || bucket.Fraction is null || bucket.Reset is not { } reset) return null;
        if (bucket.IsStale(observed, now, maxAge) || reset <= now) return null;
        if (WindowDuration(bucket, reset) is not { } duration || duration <= TimeSpan.Zero) return null;

        var remaining = reset - now;
        if (remaining > duration + ClockSkewAllowance) return null;

        return Math.Clamp(remaining.TotalSeconds / duration.TotalSeconds, 0.0, 1.0);
    }

    public static TimeSpan? WindowDuration(Bucket bucket, DateTimeOffset reset)
    {
        if (bucket.Window is { Length: > 0 } window && window != "未披露" && ParseDuration(window, reset) is { } parsed)
            return parsed;
        return ParseFromName(bucket.Name, reset);
    }

    public static TimeSpan? ParseDuration(string token, DateTimeOffset reset)
    {
        var normalized = token.Trim().ToLowerInvariant();
        if (normalized.Length == 0) return null;

        if (normalized is "5h" or "5-hour" or "5_hour" or "5_hours" or "five_hour" or "five-hour" or "five hour")
            return TimeSpan.FromHours(5);
        if (normalized is "weekly" or "week" or "1w" or "7d" or "1_week" or "1-week")
            return TimeSpan.FromDays(7);
        if (normalized is "daily" or "day" or "1d" or "24h" or "1_day" or "1-day")
            return TimeSpan.FromDays(1);
        if (normalized is "biweekly" or "2w" or "14d" or "14d_rolling")
            return TimeSpan.FromDays(14);
        if (normalized is "monthly" or "month" or "1_month" or "1-month" or "1m" or "1mo")
            return reset - reset.AddMonths(-1);
        if (normalized is "hourly" or "hour" or "1h" or "1_hour" or "1-hour")
            return TimeSpan.FromHours(1);

        var match = DurationPattern().Match(normalized);
        if (!match.Success ||
            !int.TryParse(match.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var value) ||
            value <= 0)
            return null;

        return match.Groups[2].Value switch
        {
            "min" or "mins" or "minute" or "minutes" => TimeSpan.FromMinutes(value),
            "h" or "hr" or "hrs" or "hour" or "hours" => TimeSpan.FromHours(value),
            "d" or "day" or "days" => TimeSpan.FromDays(value),
            "w" or "wk" or "wks" or "week" or "weeks" => TimeSpan.FromDays(value * 7),
            "mo" or "month" or "months" => reset - reset.AddMonths(-value),
            _ => null
        };
    }

    private static TimeSpan? ParseFromName(string name, DateTimeOffset reset)
    {
        if (string.IsNullOrWhiteSpace(name)) return null;
        if (ParseDuration(name, reset) is { } exact) return exact;
        var lower = name.Trim().ToLowerInvariant();
        if (FiveHourNamePattern().IsMatch(lower)) return TimeSpan.FromHours(5);
        if (BiweeklyNamePattern().IsMatch(lower)) return TimeSpan.FromDays(14);
        if (WeeklyNamePattern().IsMatch(lower)) return TimeSpan.FromDays(7);
        if (DailyNamePattern().IsMatch(lower)) return TimeSpan.FromDays(1);
        if (MonthlyNamePattern().IsMatch(lower)) return reset - reset.AddMonths(-1);
        return null;
    }

    [GeneratedRegex(@"^(\d+)[\s_-]*(min|mins|minute|minutes|h|hr|hrs|hour|hours|d|day|days|w|wk|wks|week|weeks|mo|month|months)(?:[\s_-]*rolling)?$")]
    private static partial Regex DurationPattern();

    [GeneratedRegex(@"\b(?:five[\s_-]+hour|5[\s_-]*hours?|5h)\b")]
    private static partial Regex FiveHourNamePattern();

    [GeneratedRegex(@"\b(?:biweekly|14[\s_-]*days?|14d|2[\s_-]*weeks?|2w)\b")]
    private static partial Regex BiweeklyNamePattern();

    [GeneratedRegex(@"\b(?:weekly|7[\s_-]*days?|7d|1[\s_-]*week|1w)\b")]
    private static partial Regex WeeklyNamePattern();

    [GeneratedRegex(@"\b(?:daily|24[\s_-]*hours?|24h|1[\s_-]*day|1d)\b")]
    private static partial Regex DailyNamePattern();

    [GeneratedRegex(@"\b(?:monthly|1[\s_-]*month)\b")]
    private static partial Regex MonthlyNamePattern();
}
