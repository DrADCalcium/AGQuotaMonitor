using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace QuotaMonitor.Core;

public sealed record Bucket(string Key, string Group, string Name, string Window, string? Unit,
    double? Fraction, double? Amount, DateTimeOffset? Reset, bool Disabled, string? Models)
{
    public bool Stable { get; init; } = true;
    public DateTimeOffset? LastObserved { get; init; }

    public bool IsStale(DateTimeOffset observed, DateTimeOffset now, TimeSpan maxAge) =>
        Reset <= now || now - (LastObserved ?? observed) > maxAge;
}

public sealed record Snapshot(string Source, string? Account, string? Plan, DateTimeOffset Observed, IReadOnlyList<Bucket> Buckets);

public static class SnapshotCache
{
    public static Snapshot Update(Snapshot? previous, Snapshot next)
    {
        // Anonymous snapshots may belong to different accounts, even if their bucket IDs match.
        if (next.Account is null || previous is null || previous.Account != next.Account ||
            previous.Source != next.Source || previous.Plan != next.Plan) return next;
        var old = previous.Buckets.Where(b => b.Stable).ToDictionary(b => b.Key);
        var rows = next.Buckets.Select(b => b.Stable && !b.Disabled && b.Amount is null && b.Fraction is null &&
            old.TryGetValue(b.Key, out var prior) && (prior.Fraction is not null || prior.Amount is not null)
                ? prior with { LastObserved = prior.LastObserved ?? previous.Observed }
                : b).ToList();
        var keys = rows.Select(b => b.Key).ToHashSet();
        rows.AddRange(old.Values.Where(b => !keys.Contains(b.Key) &&
            next.Observed - (b.LastObserved ?? previous.Observed) <= TimeSpan.FromMinutes(30))
            .Select(b => b with { LastObserved = b.LastObserved ?? previous.Observed }));
        return next with { Buckets = rows };
    }
}

public static class QuotaParser
{
    public static Snapshot ParsePrint(string json, DateTimeOffset observed)
    {
        using var doc = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 32 });
        var root = doc.RootElement;
        var command = Field(root, "command");
        var data = Field(command, "data");
        var groups = Field(data, "groups");
        if (Text(root, "status") != "SUCCESS" ||
            (Text(command, "name") is not ("usage" or "quota")) ||
            Number(root, "num_turns") is not (null or 0) || groups.ValueKind != JsonValueKind.Array)
            throw new FormatException("Not an Antigravity quota report.");

        List<Bucket> buckets = [];
        foreach (var group in groups.EnumerateArray())
        {
            var name = Text(group, "name") ?? "未命名额度池";
            var groupKey = Text(group, "id") ?? name;
            var models = Field(group, "models");
            string? members = models.ValueKind == JsonValueKind.Array
                ? string.Join("、", models.EnumerateArray().Select(m => m.ValueKind == JsonValueKind.String ?
                    m.GetString() : Text(m, "name")).Where(m => !string.IsNullOrWhiteSpace(m)).Take(60))
                : null;
            var array = Field(group, "buckets");
            if (array.ValueKind != JsonValueKind.Array) continue;
            foreach (var row in array.EnumerateArray())
            {
                if (row.ValueKind != JsonValueKind.Object) continue;
                var id = Text(row, "id");
                var label = Text(row, "name") ?? id;
                if (label is null) continue;
                var bucket = ParseBucket(row, "", name, label, members);
                var key = id is null ? Key(groupKey, bucket.Window, bucket.Unit, label) : Key(groupKey, id);
                buckets.Add(bucket with { Key = key, Stable = id is not null });
            }
        }
        return Finish("CLI", null, null, observed, buckets);
    }

    public static Snapshot ParseStatusLine(string json, DateTimeOffset observed)
    {
        using var doc = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 32 });
        var root = doc.RootElement;
        var quota = Field(root, "quota");
        var email = Text(root, "email");
        if (Text(root, "product") != "antigravity" || quota.ValueKind != JsonValueKind.Object || email is null ||
            !email.Contains('@') || email.Length > 254)
            throw new FormatException("No attributable Antigravity status-line report.");
        var buckets = quota.EnumerateObject()
            .Where(row => row.Value.ValueKind == JsonValueKind.Object)
            .Select(row => ParseBucket(row.Value, Key(row.Name), Text(row.Value, "group") ?? "CLI 额度池",
                Text(row.Value, "name") ?? Shorten(row.Name), null)).ToList();
        return Finish("CLI 状态栏", Key(email.Trim().ToLowerInvariant()), Text(root, "plan_tier"), observed, buckets);
    }

    private static Snapshot Finish(string source, string? account, string? plan, DateTimeOffset observed, List<Bucket> rows)
    {
        if (rows.Count == 0 || rows.Count > 500) throw new FormatException("No usable quota buckets.");
        var duplicates = rows.GroupBy(row => row.Key).Where(g => g.Count() > 1).Select(g => g.Key).ToHashSet();
        for (int i = 0; i < rows.Count; i++)
            if (duplicates.Contains(rows[i].Key))
                rows[i] = rows[i] with { Key = Key(rows[i].Key, i.ToString(CultureInfo.InvariantCulture)), Stable = false };
        return new(source, account, plan, observed, rows);
    }

    private static Bucket ParseBucket(JsonElement row, string key, string group, string label, string? models)
    {
        var fraction = Number(row, "remaining_fraction");
        var amount = Number(row, "remaining_amount");
        var unit = Text(row, "unit");
        var disabled = Field(row, "disabled").ValueKind == JsonValueKind.True;
        if (fraction is < 0 or > 1) fraction = null;
        if (amount is < 0) amount = null;
        var reset = DateTimeOffset.TryParse(Text(row, "reset_time"), CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal, out var time) ? time.ToUniversalTime() : (DateTimeOffset?)null;
        return new(key, group, label, Text(row, "window") ?? "未披露", unit,
            disabled ? null : fraction, disabled ? null : amount, reset, disabled, models);
    }

    private static string Key(params string?[] parts) =>
        Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(parts))).ToLowerInvariant();
    private static JsonElement Field(JsonElement element, string key) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(key, out var value) ? value : default;
    private static string? Text(JsonElement element, string key) =>
        Field(element, key) is { ValueKind: JsonValueKind.String } value && value.GetString() is { } text &&
        !string.IsNullOrWhiteSpace(text) ? Shorten(text.Trim()) : null;
    private static string Shorten(string text) => text.Length <= 240 ? text : text[..240];
    private static double? Number(JsonElement element, string key) =>
        Field(element, key) is { ValueKind: JsonValueKind.Number } value && value.TryGetDouble(out var number) &&
        double.IsFinite(number) ? number : null;
}

public enum Failure { None, Missing, Login, Denied, RateLimited, Offline, Preflight, Unsupported, Temporary }

public sealed record Reading(Snapshot? Snapshot, Failure Error = Failure.None, TimeSpan? RetryAfter = null, bool LoginConfirmed = false)
{
    public static Reading Fail(Failure error, TimeSpan? retryAfter = null, bool loginConfirmed = false) =>
        new(null, error, retryAfter, loginConfirmed);
}

public sealed class Schedule(DateTimeOffset next)
{
    public static readonly TimeSpan StatusLineWindow = TimeSpan.FromMinutes(30);
    public DateTimeOffset Next { get; private set; } = next;
    public DateTimeOffset NotBefore { get; private set; } = next;
    public DateTimeOffset? FreshStatusUntil { get; private set; }
    public Failure LastError { get; private set; }
    public bool NeedsLogin { get; private set; }
    public bool PendingLoginConfirmation => !NeedsLogin && loginFailures > 0;
    public bool WaitsForUser => NeedsLogin || LastError is Failure.Denied or Failure.Missing or Failure.Unsupported;
    private int failures;
    private int loginFailures;

    public bool HasFreshStatusLine(DateTimeOffset now) => FreshStatusUntil is { } until && now < until;

    public bool Allows(DateTimeOffset now, bool manual) =>
        now >= NotBefore && (manual || !HasFreshStatusLine(now) && now >= Next && !WaitsForUser);

    public void Advance(DateTimeOffset when)
    {
        var allowed = when >= NotBefore ? when : NotBefore;
        if (allowed < Next) Next = allowed;
    }

    public void ObserveStatusLine(DateTimeOffset observed, DateTimeOffset now, TimeSpan? window = null)
    {
        var span = window ?? StatusLineWindow;
        if (observed > now || now - observed > span) return;
        var until = observed + span;
        if (FreshStatusUntil is null || until > FreshStatusUntil) FreshStatusUntil = until;
        NeedsLogin = false;
        loginFailures = 0;
        if (LastError == Failure.Login) LastError = Failure.None;
        var target = until > NotBefore ? until : NotBefore;
        if (Next < target) Next = target;
    }

    public void ClearStatusLine(DateTimeOffset now)
    {
        FreshStatusUntil = null;
        var allowed = now >= NotBefore ? now : NotBefore;
        if (Next > allowed) Next = allowed;
    }

    public void ResetLoginCooldown(DateTimeOffset now)
    {
        if (LastError != Failure.RateLimited && NotBefore > now) NotBefore = now;
    }

    public void Restore(DateTimeOffset coolUntil)
    {
        NotBefore = coolUntil > NotBefore ? coolUntil : NotBefore;
        Next = NotBefore;
    }

    public void Complete(Reading result, DateTimeOffset now, TimeSpan interval, double jitter = 1)
    {
        if (result.Error == Failure.None && result.Snapshot is not null)
        {
            failures = 0;
            loginFailures = 0;
            NeedsLogin = false;
            LastError = Failure.None;
            NotBefore = now + TimeSpan.FromSeconds(15);
            Next = now + interval * jitter;
            if (FreshStatusUntil is { } freshUntil && freshUntil > Next) Next = freshUntil;
            if (Next < NotBefore) Next = NotBefore;
            var reset = result.Snapshot.Buckets.Where(b => b.Reset > now && !b.Disabled).Min(b => b.Reset);
            if (reset is { } resetAt && resetAt.AddSeconds(15) < Next)
                Next = resetAt.AddSeconds(15) > NotBefore ? resetAt.AddSeconds(15) : NotBefore;
            return;
        }

        if (result.Error == Failure.Login)
        {
            if (HasFreshStatusLine(now))
            {
                // Fresh interactive status-line telemetry proves an active CLI login; do not trigger re-login.
                loginFailures = 0;
                NeedsLogin = false;
                LastError = Failure.Temporary;
                NotBefore = now + TimeSpan.FromSeconds(15);
                Next = FreshStatusUntil is { } until && until > NotBefore ? until : now + interval * jitter;
                return;
            }

            loginFailures = Math.Min(loginFailures + 1, 10);
            if (NeedsLogin || result.LoginConfirmed || loginFailures >= 2)
            {
                NeedsLogin = true;
                LastError = Failure.Login;
                NotBefore = now + TimeSpan.FromSeconds(10);
                Next = NotBefore;
                return;
            }

            // First unconfirmed auth failure after preflight: schedule one silent confirmation retry before alerting.
            LastError = Failure.Temporary;
            var confirmDelay = TimeSpan.FromSeconds(45 * jitter);
            NotBefore = now + TimeSpan.FromSeconds(10);
            Next = now + confirmDelay;
            if (Next < NotBefore) Next = NotBefore;
            return;
        }

        failures = result.Error == LastError ? Math.Min(failures + 1, 10) : 1;
        LastError = result.Error;
        var backoff = LastError switch
        {
            Failure.RateLimited => result.RetryAfter is { } after && after >= TimeSpan.Zero
                ? after : TimeSpan.FromMinutes(Math.Min(60, 2 * Math.Pow(2, failures - 1)) * Math.Max(1, jitter)),
            Failure.Temporary or Failure.Offline or Failure.Preflight =>
                TimeSpan.FromSeconds(Math.Min(900, 30 * Math.Pow(2, failures - 1)) * jitter),
            _ => TimeSpan.FromSeconds(15)
        };
        NotBefore = LastError switch
        {
            Failure.RateLimited => now + backoff,
            Failure.Preflight or Failure.Offline => now + TimeSpan.FromSeconds(5),
            Failure.Temporary => now + TimeSpan.FromSeconds(10),
            _ => now + backoff
        };
        Next = now + backoff;
        if (Next < NotBefore) Next = NotBefore;
    }
}
