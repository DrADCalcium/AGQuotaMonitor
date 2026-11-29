using QuotaMonitor.Core;

var now = new DateTimeOffset(2026, 11, 18, 10, 0, 0, TimeSpan.Zero);
var report = QuotaParser.ParsePrint("""
    {"status":"SUCCESS","num_turns":0,"usage":{"total_tokens":128000},"command":{"name":"usage","data":{"groups":[
      {"name":"Shared","models":["a","b","c"],"buckets":[
          {"id":"5h","window":"5h","remaining_fraction":0.18,"reset_time":"2026-11-18T10:03:00Z"},
          {"id":"weekly","window":"weekly","remaining_fraction":0.0},
          {"id":"disabled","window":"daily","disabled":true,"remaining_fraction":1},
          {"id":"missing","reset_time":"2026-11-18T10:03:00Z"}
      ]},
      {"name":"Extra Credits","buckets":[{"id":"balance","window":"monthly","remaining_amount":19.5,"unit":"USD"}]},
      {"name":"New Model Pool","buckets":[{"id":"14d","window":"14d_rolling","remaining_amount":12}]}
    ]}}}
    """, now);
Check("percentage, true zero, disabled, missing and shared models", report.Buckets.Count == 6 &&
    report.Buckets[0].Fraction == .18 && report.Buckets[0].Models == "a、b、c" &&
    report.Buckets[1].Fraction == 0 && report.Buckets[2] is { Disabled: true, Fraction: null } &&
    report.Buckets[3] is { Disabled: false, Fraction: null });
Check("amount, unit and unknown cadence", report.Buckets[4] is { Amount: 19.5, Unit: "USD", Fraction: null } &&
    report.Buckets[5] is { Window: "14d_rolling", Amount: 12, Unit: null, Fraction: null });

using var monitorState = new MonitorState(":memory:");
Check("anonymous samples cannot trigger account alerts", monitorState.UpdateAlerts(report, now).Count == 0);
var named = QuotaParser.ParseStatusLine("""
    {"product":"antigravity","email":"one@example.test","plan_tier":"Test","quota":{
       "rolling":{"remaining_fraction":0,"reset_time":"2026-11-18T10:03:00Z"},
       "weekly":{"remaining_fraction":0.62},
       "disabled":{"remaining_fraction":0,"disabled":true}
    }}
    """, now);
var nextAccount = QuotaParser.ParseStatusLine("""
    {"product":"antigravity","email":"two@example.test","quota":{"weekly":{"remaining_fraction":0.8}}}
    """, now.AddMinutes(1));
Check("separate identity and sources, no inherited buckets", named.Account?.Length == 64 &&
    named.Account != nextAccount.Account && SnapshotCache.Update(named, nextAccount).Buckets.Count == 1 &&
    SnapshotCache.Update(named, report).Account is null &&
    SnapshotCache.Update(report, report with { Buckets = [report.Buckets[0]] }).Buckets.Count == 1);
Check("alert deduplication and disabled exclusion", monitorState.UpdateAlerts(named, now) is [Notice { Severity: 2 }] &&
    monitorState.UpdateAlerts(named, now).Count == 0);
var recovered = named with { Observed = now.AddMinutes(1), Buckets = [named.Buckets[0] with { Fraction = .90 }] };
Check("alerts rearm after recovery without needing history",
    monitorState.UpdateAlerts(recovered, recovered.Observed).Count == 0 &&
    monitorState.UpdateAlerts(named with { Observed = now.AddMinutes(2) }, now.AddMinutes(2)) is [Notice { Severity: 2 }]);

var schedule = new Schedule(now);
var limited = AgySource.Classify("upstream returned 429\nRetry-After: 600");
schedule.Complete(limited, now, TimeSpan.FromMinutes(5));
monitorState.SetCooldown(schedule.NotBefore);
var restarted = new Schedule(now.AddMinutes(2));
restarted.Restore(monitorState.Cooldown()!.Value);
Check("429 blocks manual, reset-wake and restarted queries", limited.RetryAfter == TimeSpan.FromMinutes(10) &&
    !schedule.Allows(now.AddMinutes(1), true) && !schedule.Allows(now.AddSeconds(195), false) &&
    !restarted.Allows(now.AddMinutes(9), true) && restarted.Allows(now.AddMinutes(10), true));
var retry = new Schedule(now);
for (int i = 1; i <= 3; i++)
{
    retry.Complete(Reading.Fail(Failure.RateLimited), now, TimeSpan.FromMinutes(5));
    Check($"rate backoff {i}", retry.Next == now.AddMinutes(1 << i));
}
Check("network error takes precedence over incidental OAuth text",
    AgySource.Classify("oauth2: lookup login.example.test: no such host").Error == Failure.Offline);
Check("explicit invalid_grant confirms expired refresh token immediately",
    AgySource.Classify("oauth2: cannot fetch token: 400 Bad Request {\"error\":\"invalid_grant\"}") is
        { Error: Failure.Login, LoginConfirmed: true } &&
    Pause(Failure.Denied));
var hardExpired = new Schedule(now);
hardExpired.Complete(AgySource.Classify("invalid_grant"), now, TimeSpan.FromMinutes(5));
Check("confirmed expired refresh token pauses automatic requests",
    hardExpired.NeedsLogin && !hardExpired.Allows(now.AddHours(1), false) && hardExpired.Allows(now.AddHours(1), true));

const string codePrompt = "Paste the authorization code:";
Check("code prompt requires login without overriding network, permission or rate errors",
    AgySource.Classify(codePrompt) is { Error: Failure.Login, LoginConfirmed: false } &&
    AgySource.Classify("Enter your verification code:") is { Error: Failure.Login, LoginConfirmed: false } &&
    AgySource.Classify($"{codePrompt}\nlookup login.example.test: no such host").Error == Failure.Offline &&
    AgySource.Classify($"{codePrompt}\n403 Forbidden").Error == Failure.Denied &&
    AgySource.Classify($"{codePrompt}\n429 Too Many Requests").Error == Failure.RateLimited);

var verification = new Schedule(now);
var interval = TimeSpan.FromMinutes(5);
verification.Complete(AgySource.Classify(codePrompt), now, interval);
Check("single unconfirmed login failure schedules silent confirmation without triggering login prompt",
    !verification.NeedsLogin && verification.PendingLoginConfirmation &&
    !verification.Allows(now.AddSeconds(30), false) && verification.Allows(now.AddSeconds(45), false));
verification.Complete(AgySource.Classify(codePrompt), now.AddSeconds(45), interval);
verification.Complete(Reading.Fail(Failure.Offline), now.AddMinutes(1), interval);
Check("second consecutive login failure confirms expiry and keeps automatic polling paused across offline blips",
    verification.NeedsLogin && !verification.Allows(now.AddHours(1), false));
verification.Complete(limited, now.AddMinutes(2), interval);
Check("manual login verification respects rate limit",
    verification.NeedsLogin && !verification.Allows(now.AddMinutes(11), true) &&
    verification.Allows(now.AddMinutes(12), true) && !verification.Allows(now.AddMinutes(12), false));
var verifiedAt = now.AddMinutes(12);
verification.Complete(new Reading(report with { Observed = verifiedAt }), verifiedAt, interval);
Check("valid report resumes normal polling",
    !verification.NeedsLogin && !verification.Allows(verifiedAt.AddMinutes(4), false) &&
    verification.Allows(verifiedAt.AddMinutes(5), false));

var preflightSchedule = new Schedule(now);
preflightSchedule.Complete(Reading.Fail(Failure.Preflight), now, interval);
Check("preflight connectivity failure never triggers login flow and allows quick manual retry",
    !preflightSchedule.NeedsLogin && preflightSchedule.LastError == Failure.Preflight &&
    !preflightSchedule.Allows(now.AddSeconds(20), false) && preflightSchedule.Allows(now.AddSeconds(30), false) &&
    preflightSchedule.Allows(now.AddSeconds(6), true));

var statusSchedule = new Schedule(now);
statusSchedule.ObserveStatusLine(now.AddMinutes(-10), now);
statusSchedule.Complete(AgySource.Classify("invalid_grant"), now.AddMinutes(1), interval);
Check("fresh CLI status-line sample within 30 minutes suppresses cold-start polling and prevents login prompt",
    statusSchedule.HasFreshStatusLine(now.AddMinutes(19)) && !statusSchedule.NeedsLogin &&
    !statusSchedule.Allows(now.AddMinutes(19), false) && statusSchedule.Allows(now.AddMinutes(19), true) &&
    !statusSchedule.HasFreshStatusLine(now.AddMinutes(21)) && statusSchedule.Allows(now.AddMinutes(21), false));

var extractedUri = AgyLoginSession.ExtractAuthUri(
    "Open this link in a browser to log in with Google:\n\n  https://accounts.google.com/o/oauth2/v2/auth?client_id=abc&redirect_uri=https%3A%2F%2Fantigravity.google%2Foauth-callback\n\nThen paste the authorization code:");
Check("login helper extracts HTTPS OAuth URL and sanitizes pasted verification codes",
    extractedUri?.Host == "accounts.google.com" &&
    AgyLoginSession.CleanCode("  4/0AanRRrt-example_code \r\n ") == "4/0AanRRrt-example_code");

var partial = named with { Observed = now.AddMinutes(4), Buckets = [named.Buckets[1] with { Fraction = .61 }] };
var merged = SnapshotCache.Update(named, partial);
var preserved = merged.Buckets.Single(b => b.Name == "rolling");
var refreshed = merged.Buckets.Single(b => b.Name == "weekly");
Check("partial refresh keeps prior timestamp and reset does not refill", preserved.Fraction == 0 &&
    preserved.LastObserved == now && preserved.IsStale(merged.Observed, partial.Observed, TimeSpan.FromMinutes(10)) &&
    refreshed.Fraction == .61 && !refreshed.IsStale(merged.Observed, partial.Observed, TimeSpan.FromMinutes(10)) &&
    refreshed.IsStale(merged.Observed, now.AddMinutes(15), TimeSpan.FromMinutes(10)));
using var freshState = new MonitorState(":memory:");
Check("cached, expired and old readings cannot trigger alerts",
    freshState.UpdateAlerts(merged, now.AddMinutes(4)).Count == 0 &&
    freshState.UpdateAlerts(named, now.AddMinutes(3)).Count == 0);

var pools = QuotaPools.Collect([report, named with { Buckets = [named.Buckets[1] with { Group = "Shared" }] }],
    now.AddMinutes(4), _ => TimeSpan.FromMinutes(10));
var cliShared = new QuotaPoolId("CLI", "Shared");
var statusShared = new QuotaPoolId("CLI 状态栏", "Shared");
var missingPool = new QuotaPoolId("CLI", "Previous pool");
var displayed = QuotaPools.Select(pools, [statusShared, cliShared, missingPool, cliShared]);
Check("taskbar pools use fresh readings from the selected source in selection order",
    displayed.Select(pool => pool.Id).SequenceEqual(new[] { statusShared, cliShared, missingPool }) &&
    displayed[0].Fraction == .62 && displayed[1].Fraction == 0 && displayed[2].Value == "—");
Check("taskbar amounts keep units and expired data becomes unavailable",
    pools.Single(pool => pool.Id.Name == "Extra Credits") is { Amount: 19.5, Unit: "USD" } &&
    QuotaPools.Collect([report], now.AddMinutes(11), _ => TimeSpan.FromMinutes(10)).All(pool => pool.Value == "—"));
var periods = QuotaPools.Collect([report, named with { Buckets = [named.Buckets[1] with { Group = "Shared" }] }],
    now, _ => TimeSpan.FromMinutes(10));
Check("taskbar displays 5h and 1w independently, including true zero",
    QuotaPools.Select(periods, [cliShared])[0].Periods == new QuotaPeriods(.18, 0) &&
    QuotaPools.Select(pools, [cliShared])[0].Periods == new QuotaPeriods(null, 0));
Check("taskbar does not merge periods from different sources",
    QuotaPools.DefaultPeriods(periods, "CLI 状态栏") == new QuotaPeriods(null, .62) &&
    QuotaPools.DefaultPeriods(periods, "unavailable") == new QuotaPeriods(.18, 0) &&
    !pools.Single(pool => pool.Id.Name == "Extra Credits").Periods.HasValue);
Check("pool label wraps at a word boundary and keeps short names on one line",
    QuotaPoolLabel.Wrap("Gemini Models") == new QuotaPoolLabel("Gemini", "Models") &&
    QuotaPoolLabel.Wrap("Claude") == new QuotaPoolLabel("Claude", null));
Check("pool label ellipsis fits within eight characters and preserves graphemes",
    QuotaPoolLabel.Wrap("甲乙丙丁戊己庚辛壬癸子丑寅卯辰巳午") ==
        new QuotaPoolLabel("甲乙丙丁戊己庚辛", "壬癸子丑寅卯辰…") &&
    QuotaPoolLabel.Wrap("1234567\U0001F680Long continued name").First == "1234567\U0001F680");

var paceMaxAge = TimeSpan.FromMinutes(35);
var fiveHourBucket = new Bucket("k1", "Gemini Models", "Five Hour Limit Remaining", "5h", null, 0.82, null,
    now.AddHours(2.5), false, null);
var weeklyBucket = new Bucket("k2", "Gemini Models", "Weekly Limit Remaining", "weekly", null, 0.482, null,
    now.AddHours(84), false, null);
var inferredBucket = new Bucket("k3", "Gemini Models", "Five Hour Limit Remaining", "未披露", null, 0.70, null,
    now.AddHours(1.25), false, null);
var rolling14d = new Bucket("k4", "Pool", "Rolling", "14d_rolling", null, 0.50, null,
    now.AddDays(7), false, null);
var expiredReset = new Bucket("k5", "Claude", "Weekly Limit Remaining", "weekly", null, 1.0, null,
    DateTimeOffset.UnixEpoch, false, null);
var disabledBucket = new Bucket("k6", "Claude", "Weekly", "weekly", null, 0.5, null,
    now.AddDays(3), true, null);
var amountOnly = new Bucket("k7", "Credits", "Balance", "monthly", "USD", null, 19.5,
    now.AddDays(15), false, null);
var unknownWindow = new Bucket("k8", "Custom", "Mystery Quota", "custom", null, 0.5, null,
    now.AddHours(2), false, null);
var skewedReset = new Bucket("k9", "Gemini", "Five Hour", "5h", null, 0.99, null,
    now.AddHours(5).AddMinutes(2), false, null);
var outOfRangeReset = new Bucket("k10", "Gemini", "Five Hour", "5h", null, 0.99, null,
    now.AddDays(2), false, null);

Check("even pace computes remaining fraction for active 5h, weekly, inferred and rolling windows",
    Math.Abs((QuotaPace.EvenPaceRemaining(fiveHourBucket, now, now, paceMaxAge) ?? -1) - 0.5) < 1e-6 &&
    Math.Abs((QuotaPace.EvenPaceRemaining(weeklyBucket, now, now, paceMaxAge) ?? -1) - 0.5) < 1e-6 &&
    Math.Abs((QuotaPace.EvenPaceRemaining(inferredBucket, now, now, paceMaxAge) ?? -1) - 0.25) < 1e-6 &&
    Math.Abs((QuotaPace.EvenPaceRemaining(rolling14d, now, now, paceMaxAge) ?? -1) - 0.5) < 1e-6);
Check("even pace is hidden for expired, stale, disabled, amount-only, unknown or inconsistent buckets",
    QuotaPace.EvenPaceRemaining(expiredReset, now, now, paceMaxAge) is null &&
    QuotaPace.EvenPaceRemaining(fiveHourBucket, now.AddMinutes(-40), now, paceMaxAge) is null &&
    QuotaPace.EvenPaceRemaining(disabledBucket, now, now, paceMaxAge) is null &&
    QuotaPace.EvenPaceRemaining(amountOnly, now, now, paceMaxAge) is null &&
    QuotaPace.EvenPaceRemaining(unknownWindow, now, now, paceMaxAge) is null &&
    QuotaPace.EvenPaceRemaining(outOfRangeReset, now, now, paceMaxAge) is null &&
    QuotaPace.EvenPaceRemaining(skewedReset, now, now, paceMaxAge) == 1.0);

if (File.Exists(AgySource.DefaultPath))
{
    var blocked = await new AgySource(_ => Task.FromResult(false)).ReadAsync(AgySource.DefaultPath, CancellationToken.None);
    Check("preflight short-circuits before invoking usage query", blocked.Error == Failure.Preflight && blocked.Snapshot is null);
}

var live = Array.IndexOf(args, "--live");
if (live >= 0)
{
    var cli = live + 1 < args.Length ? args[live + 1] : AgySource.DefaultPath;
    var real = await new AgySource().ReadAsync(cli, CancellationToken.None);
    Console.WriteLine($"LIVE result={real.Error} windows={real.Snapshot?.Buckets.Count ?? 0} " +
        $"groups={real.Snapshot?.Buckets.Select(b => b.Group).Distinct().Count() ?? 0} " +
        $"attributed={real.Snapshot?.Account is not null}");
    if (real.Snapshot is null) return 2;
}
return 0;

bool Pause(Failure failure)
{
    var delay = new Schedule(now);
    delay.Complete(Reading.Fail(failure), now, TimeSpan.FromMinutes(5));
    return !delay.Allows(now.AddHours(1), false) && delay.Allows(now.AddHours(1), true);
}

static void Check(string name, bool condition)
{
    if (!condition) throw new InvalidOperationException($"FAIL {name}");
    Console.WriteLine($"PASS {name}");
}
