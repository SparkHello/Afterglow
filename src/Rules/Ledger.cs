using Microsoft.Data.Sqlite;
using System.Globalization;

namespace Afterglow.Rules;

public enum NoticeKind { General, Upload }
public record Notice(DateTime At, string AppId, string Name, string Title, string Detail, bool Alert)
{
    public NoticeKind Kind { get; init; }
}
public record Usage(DateTime At, string Id, string Name, long Sent, long Received, long Background, long AfterClose, long Local, bool Partial);
public record WindowSample(DateTime At, string Id, string Name, string Scope, long Sent, int ActiveSeconds, bool Partial, bool AfterClose, bool Warned);
public record SavedRule(long Revision, string Id, string Name, string Scope, Rule Rule, bool Enabled);

/// <summary>Single writer, minute summaries. All dates in SQLite are UTC unix seconds.</summary>
public sealed partial class Ledger : IDisposable
{
    readonly SqliteConnection db;
    static Ledger() => SQLitePCL.raw.SetProvider(new SQLitePCL.SQLite3Provider_winsqlite3());
    static long Stamp(DateTime time) => new DateTimeOffset(time).ToUnixTimeSeconds();
    static DateTime Local(long stamp) => DateTimeOffset.FromUnixTimeSeconds(stamp).LocalDateTime;
    public string Location { get; }
    public Ledger(string dir)
    {
        if (dir != ":memory:") Directory.CreateDirectory(dir);
        Location = dir == ":memory:" ? dir : Path.Combine(dir, "history.sqlite");
        db = new(new SqliteConnectionStringBuilder { DataSource = Location, Pooling = false }.ToString());
        db.Open();
        Run(@"PRAGMA journal_mode=WAL; PRAGMA synchronous=NORMAL; PRAGMA busy_timeout=1500;
         CREATE TABLE IF NOT EXISTS studies(key TEXT PRIMARY KEY,at INTEGER,report TEXT);
         CREATE TABLE IF NOT EXISTS events(at INTEGER,app TEXT,name TEXT,title TEXT,info TEXT,alert INTEGER);
         CREATE TABLE IF NOT EXISTS usage(at INTEGER,app TEXT,name TEXT,up INTEGER,down INTEGER,bg INTEGER,closed INTEGER,local INTEGER,partial INTEGER,PRIMARY KEY(at,app));
         CREATE TABLE IF NOT EXISTS samples(at INTEGER,app TEXT,name TEXT,scope TEXT,up INTEGER,active INTEGER,partial INTEGER,closed INTEGER,warned INTEGER);
         CREATE TABLE IF NOT EXISTS rules(rev INTEGER PRIMARY KEY AUTOINCREMENT,app TEXT,name TEXT,scope TEXT,payload TEXT,enabled INTEGER);
         CREATE INDEX IF NOT EXISTS idx_events ON events(at);
         CREATE INDEX IF NOT EXISTS idx_usage ON usage(app,at);
         CREATE INDEX IF NOT EXISTS idx_samples ON samples(app,at);");
    }
    SqliteCommand Command(string sql, params object[] args)
    {
        var cmd = db.CreateCommand(); cmd.CommandText = sql;
        for (int i = 0; i < args.Length; i++) cmd.Parameters.AddWithValue("$p" + i, args[i]);
        return cmd;
    }
    void Run(string sql, params object[] args) { using var cmd = Command(sql, args); cmd.ExecuteNonQuery(); }
    List<T> Query<T>(string sql, Func<SqliteDataReader, T> row, params object[] args)
    {
        using var cmd = Command(sql, args); using var r = cmd.ExecuteReader();
        var result = new List<T>(); while (r.Read()) result.Add(row(r)); return result;
    }
    public void Add(Notice x) { lock (db) Run("INSERT INTO events VALUES($p0,$p1,$p2,$p3,$p4,$p5)", Stamp(x.At), x.AppId, x.Name, x.Title, x.Detail, x.Alert); }
    public List<Notice> History(string? id = null, int limit = 100, bool alertsOnly = false)
    {
        lock (db) return Query("SELECT * FROM events WHERE ($p0='' OR app=$p0) AND ($p2=0 OR alert=1) ORDER BY at DESC,rowid DESC LIMIT $p1",
          r => new Notice(Local(r.GetInt64(0)), r.GetString(1), r.GetString(2), r.GetString(3), r.GetString(4), r.GetBoolean(5)), id ?? "", limit, alertsOnly ? 1 : 0);
    }
    public void Save(IEnumerable<Usage> values, IEnumerable<WindowSample> samples)
    {
        lock (db)
        {
            using var tx = db.BeginTransaction();
            foreach (var x in values)
            {
                using var c = Command(@"INSERT INTO usage VALUES($p0,$p1,$p2,$p3,$p4,$p5,$p6,$p7,$p8)
                ON CONFLICT(at,app) DO UPDATE SET up=up+excluded.up,down=down+excluded.down,bg=bg+excluded.bg,
                closed=closed+excluded.closed,local=local+excluded.local,partial=max(partial,excluded.partial)",
                Stamp(x.At) / 60 * 60, x.Id, x.Name, x.Sent, x.Received, x.Background, x.AfterClose, x.Local, x.Partial);
                c.Transaction = tx; c.ExecuteNonQuery();
            }
            foreach (var x in samples)
            {
                using var c = Command("INSERT INTO samples VALUES($p0,$p1,$p2,$p3,$p4,$p5,$p6,$p7,$p8)",
                    Stamp(x.At), x.Id, x.Name, x.Scope, x.Sent, x.ActiveSeconds, x.Partial, x.AfterClose, x.Warned);
                c.Transaction = tx; c.ExecuteNonQuery();
            }
            tx.Commit();
        }
    }
    public List<Usage> Bill(DateTime from, DateTime to)
    {
        lock (db) return Query(@"SELECT max(at),app,name,sum(up),sum(down),sum(bg),sum(closed),sum(local),max(partial)
          FROM usage WHERE at>=$p0 AND at<$p1 GROUP BY app ORDER BY sum(up) DESC",
          r => new Usage(Local(r.GetInt64(0)), r.GetString(1), r.GetString(2), r.GetInt64(3), r.GetInt64(4), r.GetInt64(5), r.GetInt64(6), r.GetInt64(7), r.GetBoolean(8)), Stamp(from), Stamp(to));
    }
    public List<Usage> Breakdown(string id, DateTime from, DateTime to, bool hourly)
    {
        // Resolve local calendar boundaries in .NET. Some Windows SQLite builds have
        // reduced localtime support. Stream minute rows to keep memory bounded.
        lock (db)
        {
            using var cmd = Command(@"SELECT at,name,up,down,bg,closed,local,partial FROM usage
                WHERE app=$p0 AND at>=$p1 AND at<$p2 ORDER BY at DESC", id, Stamp(from), Stamp(to));
            using var row = cmd.ExecuteReader();
            var result = new List<Usage>();
            DateTime bucket = default;
            while (row.Read())
            {
                var time = Local(row.GetInt64(0));
                var key = hourly ? time.Date.AddHours(time.Hour) : time.Date;
                if (result.Count == 0 || key != bucket)
                {
                    bucket = key;
                    result.Add(new Usage(time, id, row.GetString(1), 0, 0, 0, 0, 0, false));
                }
                var old = result[^1];
                result[^1] = old with
                {
                    Sent = old.Sent + row.GetInt64(2),
                    Received = old.Received + row.GetInt64(3),
                    Background = old.Background + row.GetInt64(4),
                    AfterClose = old.AfterClose + row.GetInt64(5),
                    Local = old.Local + row.GetInt64(6),
                    Partial = old.Partial || row.GetBoolean(7)
                };
            }
            return result;
        }
    }
    public List<WindowSample> Samples(string id, int limit = 300)
    {
        lock (db) return Query("SELECT * FROM samples WHERE app=$p0 ORDER BY at DESC LIMIT $p1",
        r => new WindowSample(Local(r.GetInt64(0)), r.GetString(1), r.GetString(2), r.GetString(3), r.GetInt64(4), r.GetInt32(5), r.GetBoolean(6), r.GetBoolean(7), r.GetBoolean(8)), id, limit);
    }
    public List<SavedRule> Versions(string? id = null)
    {
        lock (db) return Query("SELECT * FROM rules WHERE $p0='' OR app=$p0 ORDER BY rev DESC",
        r => new SavedRule(r.GetInt64(0), r.GetString(1), r.GetString(2), r.GetString(3), Rule.Parse(r.GetString(4)), r.GetBoolean(5)), id ?? "");
    }
    public void Apply(string id, string name, string scope, Rule rule, bool enabled = true)
    {
        if (string.IsNullOrWhiteSpace(scope) || id.StartsWith('@')) throw new InvalidOperationException("无法确认应用身份，不能保存规则。");
        string json = rule.Serialize(); Rule.Parse(json);
        lock (db) Run("INSERT INTO rules(app,name,scope,payload,enabled) VALUES ($p0,$p1,$p2,$p3,$p4)", id, name, scope, json, enabled);
    }
    public void Purge(int days)
    {
        lock (db) foreach (string table in new[] { "events", "usage", "samples", "studies" }) Run("DELETE FROM " + table + " WHERE at<$p0", Stamp(DateTime.Now.AddDays(-days)));
    }
    public void Clear() { lock (db) Run("DELETE FROM studies;DELETE FROM events;DELETE FROM samples;DELETE FROM usage;PRAGMA wal_checkpoint(TRUNCATE);VACUUM;"); }
    public void Dispose() { lock (db) db.Dispose(); }
}
