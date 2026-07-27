using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace NostrRelay;

/// <summary>SQLite persistence layer. All access is serialized behind a lock.</summary>
public sealed class Store : IDisposable
{
    private readonly SqliteConnection _db;
    private readonly object _gate = new();

    public Store(string path)
    {
        _db = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = path,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Cache = SqliteCacheMode.Private,
        }.ToString());
        _db.Open();
        Exec("PRAGMA journal_mode = WAL;");
        Exec("PRAGMA foreign_keys = ON;");
        Exec("PRAGMA synchronous = NORMAL;");
        Migrate();
    }

    private void Exec(string sql)
    {
        using SqliteCommand cmd = _db.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }

    private void Migrate() => Exec("""
        CREATE TABLE IF NOT EXISTS events (
            id          TEXT PRIMARY KEY,
            pubkey      TEXT NOT NULL,
            created_at  INTEGER NOT NULL,
            kind        INTEGER NOT NULL,
            content     TEXT NOT NULL,
            tags        TEXT NOT NULL,
            sig         TEXT NOT NULL,
            d_tag       TEXT NOT NULL DEFAULT '',
            expiration  INTEGER
        );
        CREATE INDEX IF NOT EXISTS idx_events_pubkey     ON events(pubkey);
        CREATE INDEX IF NOT EXISTS idx_events_kind       ON events(kind);
        CREATE INDEX IF NOT EXISTS idx_events_created_at ON events(created_at);
        CREATE INDEX IF NOT EXISTS idx_events_addr       ON events(pubkey, kind, d_tag);
        CREATE INDEX IF NOT EXISTS idx_events_expiration ON events(expiration);

        CREATE TABLE IF NOT EXISTS tags (
            event_id  TEXT NOT NULL,
            tag       TEXT NOT NULL,
            value     TEXT NOT NULL,
            FOREIGN KEY (event_id) REFERENCES events(id) ON DELETE CASCADE
        );
        CREATE INDEX IF NOT EXISTS idx_tags_lookup ON tags(tag, value);
        CREATE INDEX IF NOT EXISTS idx_tags_event  ON tags(event_id);

        CREATE TABLE IF NOT EXISTS deletions (
            target      TEXT PRIMARY KEY,
            pubkey      TEXT NOT NULL,
            created_at  INTEGER NOT NULL
        );
        """);

    private bool HasEvent(string id)
    {
        using SqliteCommand cmd = _db.CreateCommand();
        cmd.CommandText = "SELECT 1 FROM events WHERE id = $id LIMIT 1";
        cmd.Parameters.AddWithValue("$id", id);
        return cmd.ExecuteScalar() is not null;
    }

    private bool WasDeleted(NostrEvent e)
    {
        using (SqliteCommand cmd = _db.CreateCommand())
        {
            cmd.CommandText = "SELECT 1 FROM deletions WHERE target = $t AND pubkey = $p LIMIT 1";
            cmd.Parameters.AddWithValue("$t", e.Id);
            cmd.Parameters.AddWithValue("$p", e.Pubkey);
            if (cmd.ExecuteScalar() is not null) return true;
        }

        if (e.IsAddressable || e.IsReplaceable)
        {
            string addr = $"{e.Kind}:{e.Pubkey}:{e.DTag}";
            using SqliteCommand cmd = _db.CreateCommand();
            cmd.CommandText = "SELECT created_at FROM deletions WHERE target = $t AND pubkey = $p";
            cmd.Parameters.AddWithValue("$t", addr);
            cmd.Parameters.AddWithValue("$p", e.Pubkey);
            object? result = cmd.ExecuteScalar();
            if (result is not null && e.CreatedAt <= Convert.ToInt64(result)) return true;
        }
        return false;
    }

    public (bool Stored, string Reason) Insert(NostrEvent e)
    {
        lock (_gate)
        {
            if (HasEvent(e.Id)) return (false, "duplicate: already have this event");
            if (WasDeleted(e)) return (false, "blocked: event was deleted");

            using SqliteTransaction tx = _db.BeginTransaction();
            try
            {
                if (e.IsReplaceable || e.IsAddressable)
                {
                    (string? existingId, long existingCreated) = FindExisting(e, tx);
                    if (existingId is not null)
                    {
                        bool newer = e.CreatedAt > existingCreated ||
                                     (e.CreatedAt == existingCreated && string.CompareOrdinal(e.Id, existingId) < 0);
                        if (!newer)
                        {
                            tx.Rollback();
                            return (false, "duplicate: have a newer version");
                        }
                        DeleteById(existingId, tx);
                    }
                }
                RawInsert(e, tx);
                tx.Commit();
                return (true, "");
            }
            catch
            {
                tx.Rollback();
                throw;
            }
        }
    }

    private (string?, long) FindExisting(NostrEvent e, SqliteTransaction tx)
    {
        using SqliteCommand cmd = _db.CreateCommand();
        cmd.Transaction = tx;
        if (e.IsAddressable)
        {
            cmd.CommandText = "SELECT id, created_at FROM events WHERE pubkey = $p AND kind = $k AND d_tag = $d";
            cmd.Parameters.AddWithValue("$d", e.DTag);
        }
        else
        {
            cmd.CommandText = "SELECT id, created_at FROM events WHERE pubkey = $p AND kind = $k";
        }
        cmd.Parameters.AddWithValue("$p", e.Pubkey);
        cmd.Parameters.AddWithValue("$k", e.Kind);
        using SqliteDataReader r = cmd.ExecuteReader();
        return r.Read() ? (r.GetString(0), r.GetInt64(1)) : (null, 0L);
    }

    private void RawInsert(NostrEvent e, SqliteTransaction tx)
    {
        using (SqliteCommand cmd = _db.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandText = """
                INSERT INTO events (id, pubkey, created_at, kind, content, tags, sig, d_tag, expiration)
                VALUES ($id, $pubkey, $created, $kind, $content, $tags, $sig, $d, $exp)
                """;
            cmd.Parameters.AddWithValue("$id", e.Id);
            cmd.Parameters.AddWithValue("$pubkey", e.Pubkey);
            cmd.Parameters.AddWithValue("$created", e.CreatedAt);
            cmd.Parameters.AddWithValue("$kind", e.Kind);
            cmd.Parameters.AddWithValue("$content", e.Content);
            cmd.Parameters.AddWithValue("$tags", JsonSerializer.Serialize(e.Tags, NostrEvent.JsonOptions));
            cmd.Parameters.AddWithValue("$sig", e.Sig);
            cmd.Parameters.AddWithValue("$d", e.DTag);
            cmd.Parameters.AddWithValue("$exp", (object?)e.Expiration ?? DBNull.Value);
            cmd.ExecuteNonQuery();
        }

        var seen = new HashSet<string>();
        foreach (string[] t in e.Tags)
        {
            if (t.Length < 2) continue;
            string name = t[0];
            if (name.Length != 1 || !char.IsAsciiLetter(name[0])) continue;
            string key = name + " " + t[1];
            if (!seen.Add(key)) continue;
            using SqliteCommand cmd = _db.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = "INSERT INTO tags (event_id, tag, value) VALUES ($e, $t, $v)";
            cmd.Parameters.AddWithValue("$e", e.Id);
            cmd.Parameters.AddWithValue("$t", name);
            cmd.Parameters.AddWithValue("$v", t[1]);
            cmd.ExecuteNonQuery();
        }
    }

    private void DeleteById(string id, SqliteTransaction tx)
    {
        using SqliteCommand cmd = _db.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "DELETE FROM events WHERE id = $id"; // tags cascade
        cmd.Parameters.AddWithValue("$id", id);
        cmd.ExecuteNonQuery();
    }

    /// <summary>Apply a NIP-09 deletion request (kind 5).</summary>
    public void ApplyDeletion(NostrEvent e)
    {
        lock (_gate)
        {
            using SqliteTransaction tx = _db.BeginTransaction();
            try
            {
                foreach (string[] t in e.Tags)
                {
                    if (t.Length >= 2 && t[0] == "e")
                    {
                        if (OwnedBy(t[1], e.Pubkey, tx)) DeleteById(t[1], tx);
                        RecordDeletion(t[1], e.Pubkey, e.CreatedAt, tx);
                    }
                    else if (t.Length >= 2 && t[0] == "a")
                    {
                        string[] parts = t[1].Split(':');
                        if (parts.Length >= 2 && parts[1] == e.Pubkey && int.TryParse(parts[0], out int kind))
                        {
                            string d = parts.Length >= 3 ? string.Join(":", parts[2..]) : "";
                            using SqliteCommand cmd = _db.CreateCommand();
                            cmd.Transaction = tx;
                            cmd.CommandText =
                                "DELETE FROM events WHERE pubkey = $p AND kind = $k AND d_tag = $d AND created_at <= $c";
                            cmd.Parameters.AddWithValue("$p", e.Pubkey);
                            cmd.Parameters.AddWithValue("$k", kind);
                            cmd.Parameters.AddWithValue("$d", d);
                            cmd.Parameters.AddWithValue("$c", e.CreatedAt);
                            cmd.ExecuteNonQuery();
                        }
                        RecordDeletion(t[1], e.Pubkey, e.CreatedAt, tx);
                    }
                }
                tx.Commit();
            }
            catch
            {
                tx.Rollback();
                throw;
            }
        }
    }

    private bool OwnedBy(string id, string pubkey, SqliteTransaction tx)
    {
        using SqliteCommand cmd = _db.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "SELECT pubkey FROM events WHERE id = $id";
        cmd.Parameters.AddWithValue("$id", id);
        return cmd.ExecuteScalar() is string p && p == pubkey;
    }

    private void RecordDeletion(string target, string pubkey, long createdAt, SqliteTransaction tx)
    {
        using SqliteCommand cmd = _db.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            INSERT INTO deletions (target, pubkey, created_at) VALUES ($t, $p, $c)
            ON CONFLICT(target) DO UPDATE SET created_at = MAX(created_at, excluded.created_at)
            """;
        cmd.Parameters.AddWithValue("$t", target);
        cmd.Parameters.AddWithValue("$p", pubkey);
        cmd.Parameters.AddWithValue("$c", createdAt);
        cmd.ExecuteNonQuery();
    }

    /// <summary>Remove expired events (NIP-40). Returns the number deleted.</summary>
    public int PurgeExpired(long now)
    {
        lock (_gate)
        {
            using SqliteCommand cmd = _db.CreateCommand();
            cmd.CommandText = "DELETE FROM events WHERE expiration IS NOT NULL AND expiration <= $now";
            cmd.Parameters.AddWithValue("$now", now);
            return cmd.ExecuteNonQuery();
        }
    }

    /// <summary>Query stored events for a single filter, newest first.</summary>
    public List<NostrEvent> Query(Filter filter, int hardLimit)
    {
        lock (_gate)
        {
            (string sql, List<object> ps) = BuildQuery(filter, hardLimit, countOnly: false);
            using SqliteCommand cmd = _db.CreateCommand();
            cmd.CommandText = sql;
            BindParams(cmd, ps);
            var events = new List<NostrEvent>();
            using SqliteDataReader r = cmd.ExecuteReader();
            while (r.Read())
                events.Add(ReadEvent(r));
            return events;
        }
    }

    /// <summary>COUNT matching events for a filter (NIP-45).</summary>
    public long Count(Filter filter, int hardLimit)
    {
        lock (_gate)
        {
            (string sql, List<object> ps) = BuildQuery(filter, hardLimit, countOnly: true);
            using SqliteCommand cmd = _db.CreateCommand();
            cmd.CommandText = sql;
            BindParams(cmd, ps);
            return Convert.ToInt64(cmd.ExecuteScalar());
        }
    }

    private static void BindParams(SqliteCommand cmd, List<object> ps)
    {
        for (int i = 0; i < ps.Count; i++)
            cmd.Parameters.AddWithValue("$p" + i, ps[i]);
    }

    private static NostrEvent ReadEvent(SqliteDataReader r) => new()
    {
        Id = r.GetString(0),
        Pubkey = r.GetString(1),
        CreatedAt = r.GetInt64(2),
        Kind = r.GetInt32(3),
        Content = r.GetString(4),
        Tags = JsonSerializer.Deserialize<string[][]>(r.GetString(5)) ?? [],
        Sig = r.GetString(6),
    };

    private static (string, List<object>) BuildQuery(Filter f, int hardLimit, bool countOnly)
    {
        var where = new List<string>();
        var ps = new List<object>();

        void InClause(string column, IEnumerable<object> values)
        {
            var names = new List<string>();
            foreach (object v in values)
            {
                names.Add("$p" + ps.Count);
                ps.Add(v);
            }
            where.Add($"{column} IN ({string.Join(", ", names)})");
        }

        if (f.Ids is not null)
        {
            if (f.Ids.Count == 0) return Impossible(countOnly);
            InClause("id", f.Ids.Cast<object>());
        }
        if (f.Authors is not null)
        {
            if (f.Authors.Count == 0) return Impossible(countOnly);
            InClause("pubkey", f.Authors.Cast<object>());
        }
        if (f.Kinds is not null)
        {
            if (f.Kinds.Count == 0) return Impossible(countOnly);
            InClause("kind", f.Kinds.Cast<object>());
        }
        if (f.Since is not null)
        {
            where.Add("created_at >= $p" + ps.Count);
            ps.Add(f.Since.Value);
        }
        if (f.Until is not null)
        {
            where.Add("created_at <= $p" + ps.Count);
            ps.Add(f.Until.Value);
        }

        foreach ((string name, List<string> values) in f.TagFilters)
        {
            if (values.Count == 0) return Impossible(countOnly);
            string tagParam = "$p" + ps.Count;
            ps.Add(name);
            var valNames = new List<string>();
            foreach (string v in values)
            {
                valNames.Add("$p" + ps.Count);
                ps.Add(v);
            }
            where.Add($"id IN (SELECT event_id FROM tags WHERE tag = {tagParam} AND value IN ({string.Join(", ", valNames)}))");
        }

        if (!string.IsNullOrEmpty(f.Search))
        {
            where.Add("LOWER(content) LIKE $p" + ps.Count);
            string term = f.Search.ToLowerInvariant().Replace("%", "").Replace("_", "");
            ps.Add("%" + term + "%");
        }

        string whereSql = where.Count > 0 ? "WHERE " + string.Join(" AND ", where) : "";

        if (countOnly)
            return ($"SELECT COUNT(*) FROM events {whereSql}", ps);

        int limit = Math.Min(f.Limit ?? hardLimit, hardLimit);
        ps.Add(limit);
        string sql = $"""
            SELECT id, pubkey, created_at, kind, content, tags, sig
            FROM events {whereSql}
            ORDER BY created_at DESC, id ASC
            LIMIT $p{ps.Count - 1}
            """;
        return (sql, ps);
    }

    private static (string, List<object>) Impossible(bool countOnly) =>
        (countOnly ? "SELECT 0" : "SELECT id, pubkey, created_at, kind, content, tags, sig FROM events WHERE 0",
         new List<object>());

    public void Dispose() => _db.Dispose();
}
