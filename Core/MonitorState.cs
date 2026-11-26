using Microsoft.Data.Sqlite;

namespace QuotaMonitor.Core;

public record Notice(string Text, int Severity);

public sealed class MonitorState : IDisposable
{
    private readonly SqliteConnection db;

    public MonitorState(string path)
    {
        db = new(new SqliteConnectionStringBuilder { DataSource = path }.ToString());
        db.Open();
        using var schema = Command("""
            PRAGMA journal_mode=WAL;
            CREATE TABLE IF NOT EXISTS alerts (
              account TEXT NOT NULL, source TEXT NOT NULL, bucket TEXT NOT NULL, stage INTEGER NOT NULL,
              PRIMARY KEY (account,source,bucket)
            );
            CREATE TABLE IF NOT EXISTS state (key TEXT PRIMARY KEY, value INTEGER NOT NULL);
            """);
        schema.ExecuteNonQuery();
    }

    public DateTimeOffset? Cooldown()
    {
        using var cmd = Command("SELECT value FROM state WHERE key='agy-cooldown'");
        return cmd.ExecuteScalar() is long value ? DateTimeOffset.FromUnixTimeMilliseconds(value) : null;
    }

    public void SetCooldown(DateTimeOffset? value)
    {
        using var cmd = Command(value is null ? "DELETE FROM state WHERE key='agy-cooldown'" :
            "INSERT OR REPLACE INTO state VALUES ('agy-cooldown',$value)", null,
            ("$value", value?.ToUnixTimeMilliseconds()));
        cmd.ExecuteNonQuery();
    }

    public IReadOnlyList<Notice> UpdateAlerts(Snapshot snapshot, DateTimeOffset now)
    {
        if (snapshot.Account is not { } account || snapshot.Observed > now ||
            now - snapshot.Observed > TimeSpan.FromMinutes(2)) return [];
        using var tx = db.BeginTransaction();
        List<Notice> notices = [];
        foreach (var b in snapshot.Buckets)
        {
            if (!b.Stable || b.Disabled || b.LastObserved is not null || b.Reset <= now || b.Fraction is not double fraction)
                continue;
            using var read = Command("SELECT stage FROM alerts WHERE account=$a AND source=$s AND bucket=$b", tx,
                ("$a", account), ("$s", snapshot.Source), ("$b", b.Key));
            var prior = read.ExecuteScalar() is long value ? (int)value : 0;
            var stage = fraction <= .05 ? 2 : fraction <= .20 ? 1 : 0;
            var next = fraction >= .25 ? 0 : Math.Max(stage, prior);
            if (next == prior) continue;
            using var write = Command("INSERT OR REPLACE INTO alerts VALUES ($a,$s,$b,$v)", tx,
                ("$a", account), ("$s", snapshot.Source), ("$b", b.Key), ("$v", next));
            write.ExecuteNonQuery();
            if (stage > prior) notices.Add(new($"{b.Group} · {b.Name}：剩余 {fraction:P0}", stage));
        }
        tx.Commit();
        return notices;
    }

    private SqliteCommand Command(string sql, SqliteTransaction? tx = null, params (string Name, object? Value)[] parameters)
    {
        var cmd = db.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = sql;
        foreach (var (name, value) in parameters) cmd.Parameters.AddWithValue(name, value ?? DBNull.Value);
        return cmd;
    }

    public void Dispose() => db.Dispose();
}
