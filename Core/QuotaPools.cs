namespace QuotaMonitor.Core;

public sealed record QuotaPoolId(string Source, string Name);

public readonly record struct QuotaPeriods(double? FiveHour, double? Weekly)
{
    public bool HasValue => FiveHour is not null || Weekly is not null;
}

public sealed record QuotaPoolReading(QuotaPoolId Id, double? Fraction = null, double? Amount = null, string? Unit = null)
{
    public QuotaPeriods Periods { get; init; }

    public string Value => Fraction is { } fraction ? fraction.ToString("P0") :
        Amount is { } amount ? $"{amount:0.##}{(string.IsNullOrWhiteSpace(Unit) ? "" : $" {Unit}")}" : "—";
}

public static class QuotaPools
{
    public static QuotaPoolReading[] Collect(IEnumerable<Snapshot> snapshots, DateTimeOffset now,
        Func<Snapshot, TimeSpan> maxAge) =>
        snapshots.SelectMany(snapshot => snapshot.Buckets.GroupBy(bucket => bucket.Group, StringComparer.Ordinal)
            .Select(group =>
            {
                var id = new QuotaPoolId(snapshot.Source, group.Key);
                var fresh = group.Where(bucket => !bucket.Disabled && !bucket.IsStale(snapshot.Observed, now, maxAge(snapshot))).ToArray();
                var minimum = fresh.Min(bucket => bucket.Fraction);
                var periods = new QuotaPeriods(
                    fresh.Where(bucket => PeriodToken(bucket) is "5h" or "5-hour" or "5_hour" or "5_hours" or "five_hour")
                        .Min(bucket => bucket.Fraction),
                    fresh.Where(bucket => PeriodToken(bucket) is "weekly" or "week" or "1w" or "7d" or "1_week")
                        .Min(bucket => bucket.Fraction));
                if (minimum is not null) return new QuotaPoolReading(id, minimum) { Periods = periods };
                var amounts = fresh.Where(bucket => bucket.Amount is not null).ToArray();
                return amounts.Length > 0 && amounts.All(bucket => bucket.Unit == amounts[0].Unit)
                    ? new QuotaPoolReading(id, Amount: amounts.Min(bucket => bucket.Amount), Unit: amounts[0].Unit)
                    : new QuotaPoolReading(id);
            })).ToArray();

    private static string PeriodToken(Bucket bucket) =>
        (bucket.Window == "未披露" ? bucket.Name : bucket.Window).Trim().ToLowerInvariant();

    public static QuotaPoolReading[] Select(IEnumerable<QuotaPoolReading> pools, IEnumerable<QuotaPoolId> selected)
    {
        var lookup = pools.ToDictionary(pool => pool.Id);
        return selected.Distinct().Select(id => lookup.GetValueOrDefault(id) ?? new QuotaPoolReading(id)).ToArray();
    }

    public static QuotaPeriods DefaultPeriods(IReadOnlyList<QuotaPoolReading> pools, string? preferredSource)
    {
        var source = pools.Any(pool => pool.Id.Source == preferredSource && pool.Periods.HasValue) ? preferredSource :
            pools.FirstOrDefault(pool => pool.Periods.HasValue)?.Id.Source;
        var sameSource = pools.Where(pool => pool.Id.Source == source);
        return new QuotaPeriods(sameSource.Min(pool => pool.Periods.FiveHour), sameSource.Min(pool => pool.Periods.Weekly));
    }
}
