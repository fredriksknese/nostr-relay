using System.Text.Json;
using SQLite;

namespace NostrRelay;

/// <summary>
/// One page of stored events. <paramref name="HasMore"/> reports whether the relay holds
/// further events matching the filter beyond this page, which is what NIP-67 turns into
/// the <c>"more"</c> / <c>"finish"</c> hint on <c>EOSE</c>.
/// </summary>
public sealed record Page(List<NostrEvent> Events, bool HasMore);

/// <summary>
/// SQLite persistence layer built on the vendored sqlite-net async API
/// (<see cref="SQLiteAsyncConnection"/>). All access goes through the single
/// pooled connection, which sqlite-net serializes internally.
/// </summary>
public sealed class Store
{
    private readonly SQLiteAsyncConnection _db;

    private Store(SQLiteAsyncConnection db) => _db = db;

    public static async Task<Store> CreateAsync(string path)
    {
        // Point the vendored sqlite-net P/Invokes at the OS-provided SQLite.
        NativeSqlite.EnsureRegistered();

        var db = new SQLiteAsyncConnection(path);
        var store = new Store(db);
        await store.MigrateAsync();
        return store;
    }

    private async Task MigrateAsync()
    {
        // journal_mode returns a row, so it must be read as a scalar.
        await _db.ExecuteScalarAsync<string>("PRAGMA journal_mode = WAL");
        await _db.ExecuteAsync("PRAGMA synchronous = NORMAL");

        // sqlite-net compiles a single statement per call, so run each in turn.
        foreach (string stmt in Schema)
            await _db.ExecuteAsync(stmt);
    }

    private static readonly string[] Schema =
    [
        """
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
        )
        """,
        "CREATE INDEX IF NOT EXISTS idx_events_pubkey     ON events(pubkey)",
        "CREATE INDEX IF NOT EXISTS idx_events_kind       ON events(kind)",
        "CREATE INDEX IF NOT EXISTS idx_events_created_at ON events(created_at)",
        "CREATE INDEX IF NOT EXISTS idx_events_addr       ON events(pubkey, kind, d_tag)",
        "CREATE INDEX IF NOT EXISTS idx_events_expiration ON events(expiration)",
        """
        CREATE TABLE IF NOT EXISTS tags (
            event_id  TEXT NOT NULL,
            tag       TEXT NOT NULL,
            value     TEXT NOT NULL
        )
        """,
        "CREATE INDEX IF NOT EXISTS idx_tags_lookup ON tags(tag, value)",
        "CREATE INDEX IF NOT EXISTS idx_tags_event  ON tags(event_id)",
        """
        CREATE TABLE IF NOT EXISTS deletions (
            target      TEXT PRIMARY KEY,
            pubkey      TEXT NOT NULL,
            created_at  INTEGER NOT NULL
        )
        """,
        """
        CREATE TABLE IF NOT EXISTS vanishes (
            pubkey      TEXT PRIMARY KEY,
            created_at  INTEGER NOT NULL
        )
        """,
        """
        CREATE TABLE IF NOT EXISTS moderation (
            list_name  TEXT NOT NULL,
            item       TEXT NOT NULL,
            reason     TEXT NOT NULL DEFAULT '',
            PRIMARY KEY (list_name, item)
        )
        """,
        """
        CREATE TABLE IF NOT EXISTS settings (
            key    TEXT PRIMARY KEY,
            value  TEXT NOT NULL
        )
        """,
    ];

    /// <summary>Kinds whose payload is a private message addressed to a <c>p</c>-tagged pubkey.</summary>
    private const string DirectMessageKinds = "4, 13, 1059";

    // ---- Writes ----

    /// <summary>Insert an event, applying replaceable/addressable semantics.</summary>
    public async Task<(bool Stored, string Reason)> InsertAsync(NostrEvent e)
    {
        (bool Stored, string Reason) result = (false, "");
        await _db.RunInTransactionAsync(conn =>
        {
            if (HasEvent(conn, e.Id))
            {
                result = (false, "duplicate: already have this event");
                return;
            }
            if (WasDeleted(conn, e))
            {
                result = (false, "blocked: event was deleted");
                return;
            }
            if (WasVanished(conn, e))
            {
                result = (false, "blocked: this pubkey requested to vanish from this relay");
                return;
            }

            if (e.IsReplaceable || e.IsAddressable)
            {
                IdCreated? existing = FindExisting(conn, e);
                if (existing is not null)
                {
                    bool newer = e.CreatedAt > existing.CreatedAt ||
                                 (e.CreatedAt == existing.CreatedAt &&
                                  string.CompareOrdinal(e.Id, existing.Id) < 0);
                    if (!newer)
                    {
                        result = (false, "duplicate: have a newer version");
                        return;
                    }
                    DeleteById(conn, existing.Id);
                }
            }

            RawInsert(conn, e);
            result = (true, "");
        });
        return result;
    }

    /// <summary>Apply a NIP-09 deletion request (kind 5).</summary>
    public async Task ApplyDeletionAsync(NostrEvent e)
    {
        await _db.RunInTransactionAsync(conn =>
        {
            foreach (string[] t in e.Tags)
            {
                if (t.Length >= 2 && t[0] == "e")
                {
                    if (OwnedBy(conn, t[1], e.Pubkey)) DeleteById(conn, t[1]);
                    RecordDeletion(conn, t[1], e.Pubkey, e.CreatedAt);
                }
                else if (t.Length >= 2 && t[0] == "a")
                {
                    string[] parts = t[1].Split(':');
                    if (parts.Length >= 2 && parts[1] == e.Pubkey && int.TryParse(parts[0], out int kind))
                    {
                        string d = parts.Length >= 3 ? string.Join(":", parts[2..]) : "";
                        List<IdCreated> victims = conn.Query<IdCreated>(
                            "SELECT id, created_at FROM events WHERE pubkey = ? AND kind = ? AND d_tag = ? AND created_at <= ?",
                            e.Pubkey, kind, d, e.CreatedAt);
                        foreach (IdCreated v in victims) DeleteById(conn, v.Id);
                    }
                    RecordDeletion(conn, t[1], e.Pubkey, e.CreatedAt);
                }
            }
        });
    }

    /// <summary>
    /// Apply a NIP-62 request to vanish (kind 62): drop everything the author wrote before
    /// the request, along with direct messages addressed to them, and record the request so
    /// the same events cannot be re-broadcast. Returns the number deleted.
    /// </summary>
    public async Task<int> ApplyVanishAsync(NostrEvent e)
    {
        int removed = 0;
        await _db.RunInTransactionAsync(conn =>
        {
            List<IdCreated> mine = conn.Query<IdCreated>(
                "SELECT id, created_at FROM events WHERE pubkey = ? AND created_at < ?",
                e.Pubkey, e.CreatedAt);
            // NIP-62 also asks relays to drop private messages addressed to the pubkey,
            // which were written by somebody else and so are not covered above.
            List<IdCreated> addressed = conn.Query<IdCreated>(
                $"""
                SELECT id, created_at FROM events
                WHERE kind IN ({DirectMessageKinds}) AND created_at < ?
                  AND id IN (SELECT event_id FROM tags WHERE tag = 'p' AND value = ?)
                """,
                e.CreatedAt, e.Pubkey);

            var victims = new HashSet<string>(mine.Select(v => v.Id));
            victims.UnionWith(addressed.Select(v => v.Id));
            foreach (string id in victims)
            {
                DeleteById(conn, id);
                removed++;
            }

            conn.Execute(
                """
                INSERT INTO vanishes (pubkey, created_at) VALUES (?, ?)
                ON CONFLICT(pubkey) DO UPDATE SET created_at = MAX(created_at, excluded.created_at)
                """,
                e.Pubkey, e.CreatedAt);
        });
        return removed;
    }

    /// <summary>Remove a single event and its tag rows (NIP-86 <c>banevent</c>).</summary>
    public Task DeleteEventAsync(string id) => _db.RunInTransactionAsync(conn => DeleteById(conn, id));

    /// <summary>Remove expired events (NIP-40). Returns the number deleted.</summary>
    public async Task<int> PurgeExpiredAsync(long now)
    {
        await _db.ExecuteAsync(
            "DELETE FROM tags WHERE event_id IN (SELECT id FROM events WHERE expiration IS NOT NULL AND expiration <= ?)",
            now);
        return await _db.ExecuteAsync(
            "DELETE FROM events WHERE expiration IS NOT NULL AND expiration <= ?", now);
    }

    /// <summary>Remove events created before <paramref name="cutoff"/>. Returns the number deleted.</summary>
    public async Task<int> PurgeOlderThanAsync(long cutoff)
    {
        await _db.ExecuteAsync(
            "DELETE FROM tags WHERE event_id IN (SELECT id FROM events WHERE created_at < ?)", cutoff);
        return await _db.ExecuteAsync("DELETE FROM events WHERE created_at < ?", cutoff);
    }

    // ---- Reads ----

    /// <summary>Query stored events for a single filter, newest first.</summary>
    public async Task<Page> QueryAsync(Filter filter, int hardLimit)
    {
        int limit = EffectiveLimit(filter, hardLimit);
        (string sql, List<object?> args) = BuildQuery(filter, limit, Shape.Events);
        List<EventRow> rows = await _db.QueryAsync<EventRow>(sql, args.ToArray());

        // BuildQuery asks for one row more than the limit; its presence is the NIP-67 hint.
        bool hasMore = rows.Count > limit;
        if (hasMore) rows.RemoveRange(limit, rows.Count - limit);
        return new Page(rows.Select(ToEvent).ToList(), hasMore);
    }

    /// <summary>COUNT matching events for a filter (NIP-45).</summary>
    public async Task<long> CountAsync(Filter filter, int hardLimit)
    {
        (string sql, List<object?> args) = BuildQuery(filter, hardLimit, Shape.Count);
        return await _db.ExecuteScalarAsync<long>(sql, args.ToArray());
    }

    /// <summary>
    /// The author of every event matching a filter, one row per event — the input to the
    /// NIP-45 HyperLogLog registers. Deliberately unlimited: an HLL over a truncated set
    /// would not be mergeable with another relay's.
    /// </summary>
    public async Task<List<string>> PubkeysAsync(Filter filter)
    {
        (string sql, List<object?> args) = BuildQuery(filter, 0, Shape.Pubkeys);
        List<PubkeyRow> rows = await _db.QueryAsync<PubkeyRow>(sql, args.ToArray());
        return rows.Select(r => r.Pubkey).ToList();
    }

    /// <summary>The number of events a filter may return, after clamping to the relay's cap.</summary>
    public static int EffectiveLimit(Filter f, int hardLimit) => Math.Min(f.Limit ?? hardLimit, hardLimit);

    // ---- NIP-86 moderation lists and mutable relay settings ----

    /// <summary>Every entry of a named moderation list, with its recorded reason.</summary>
    public async Task<List<(string Item, string Reason)>> ListEntriesAsync(string list)
    {
        List<ModerationRow> rows = await _db.QueryAsync<ModerationRow>(
            "SELECT item, reason FROM moderation WHERE list_name = ? ORDER BY item", list);
        return rows.Select(r => (r.Item, r.Reason)).ToList();
    }

    public Task AddListEntryAsync(string list, string item, string reason) => _db.ExecuteAsync(
        """
        INSERT INTO moderation (list_name, item, reason) VALUES (?, ?, ?)
        ON CONFLICT(list_name, item) DO UPDATE SET reason = excluded.reason
        """,
        list, item, reason);

    public Task RemoveListEntryAsync(string list, string item) =>
        _db.ExecuteAsync("DELETE FROM moderation WHERE list_name = ? AND item = ?", list, item);

    /// <summary>Relay settings that the NIP-86 API can change at runtime.</summary>
    public async Task<Dictionary<string, string>> SettingsAsync()
    {
        List<SettingRow> rows = await _db.QueryAsync<SettingRow>("SELECT key, value FROM settings");
        return rows.ToDictionary(r => r.Key, r => r.Value, StringComparer.Ordinal);
    }

    public Task SetSettingAsync(string key, string value) => _db.ExecuteAsync(
        """
        INSERT INTO settings (key, value) VALUES (?, ?)
        ON CONFLICT(key) DO UPDATE SET value = excluded.value
        """,
        key, value);

    public Task CloseAsync() => _db.CloseAsync();

    // ---- Synchronous helpers (run inside RunInTransactionAsync) ----

    private static bool HasEvent(SQLiteConnection conn, string id) =>
        conn.ExecuteScalar<int>("SELECT EXISTS(SELECT 1 FROM events WHERE id = ?)", id) == 1;

    private static bool WasDeleted(SQLiteConnection conn, NostrEvent e)
    {
        if (conn.ExecuteScalar<int>(
                "SELECT EXISTS(SELECT 1 FROM deletions WHERE target = ? AND pubkey = ?)",
                e.Id, e.Pubkey) == 1)
            return true;

        if (e.IsAddressable || e.IsReplaceable)
        {
            string addr = $"{e.Kind}:{e.Pubkey}:{e.DTag}";
            List<CreatedRow> rows = conn.Query<CreatedRow>(
                "SELECT created_at FROM deletions WHERE target = ? AND pubkey = ?", addr, e.Pubkey);
            if (rows.Count > 0 && e.CreatedAt <= rows[0].CreatedAt) return true;
        }
        return false;
    }

    /// <summary>
    /// NIP-62: an event is refused once its author has asked to vanish, and so is a private
    /// message addressed to somebody who has. A vanish request only covers what came before
    /// it, so the request event itself (created_at equal to the record) still gets through.
    /// </summary>
    private static bool WasVanished(SQLiteConnection conn, NostrEvent e)
    {
        if (VanishedAfter(conn, e.Pubkey, e.CreatedAt)) return true;
        if (!e.IsDirectMessage) return false;

        foreach (string[] t in e.Tags)
            if (t.Length >= 2 && t[0] == "p" && VanishedAfter(conn, t[1], e.CreatedAt))
                return true;
        return false;
    }

    private static bool VanishedAfter(SQLiteConnection conn, string pubkey, long createdAt)
    {
        List<CreatedRow> rows = conn.Query<CreatedRow>(
            "SELECT created_at FROM vanishes WHERE pubkey = ?", pubkey);
        return rows.Count > 0 && createdAt < rows[0].CreatedAt;
    }

    private static IdCreated? FindExisting(SQLiteConnection conn, NostrEvent e)
    {
        List<IdCreated> rows = e.IsAddressable
            ? conn.Query<IdCreated>(
                "SELECT id, created_at FROM events WHERE pubkey = ? AND kind = ? AND d_tag = ?",
                e.Pubkey, e.Kind, e.DTag)
            : conn.Query<IdCreated>(
                "SELECT id, created_at FROM events WHERE pubkey = ? AND kind = ?",
                e.Pubkey, e.Kind);
        return rows.Count > 0 ? rows[0] : null;
    }

    private static bool OwnedBy(SQLiteConnection conn, string id, string pubkey)
    {
        List<PubkeyRow> rows = conn.Query<PubkeyRow>("SELECT pubkey FROM events WHERE id = ?", id);
        return rows.Count > 0 && rows[0].Pubkey == pubkey;
    }

    private static void DeleteById(SQLiteConnection conn, string id)
    {
        conn.Execute("DELETE FROM events WHERE id = ?", id);
        conn.Execute("DELETE FROM tags WHERE event_id = ?", id);
    }

    private static void RecordDeletion(SQLiteConnection conn, string target, string pubkey, long createdAt) =>
        conn.Execute(
            """
            INSERT INTO deletions (target, pubkey, created_at) VALUES (?, ?, ?)
            ON CONFLICT(target) DO UPDATE SET created_at = MAX(created_at, excluded.created_at)
            """,
            target, pubkey, createdAt);

    private static void RawInsert(SQLiteConnection conn, NostrEvent e)
    {
        conn.Execute(
            """
            INSERT INTO events (id, pubkey, created_at, kind, content, tags, sig, d_tag, expiration)
            VALUES (?, ?, ?, ?, ?, ?, ?, ?, ?)
            """,
            e.Id, e.Pubkey, e.CreatedAt, e.Kind, e.Content,
            JsonSerializer.Serialize(e.Tags, NostrEvent.JsonOptions), e.Sig, e.DTag,
            e.Expiration.HasValue ? e.Expiration.Value : (object?)null);

        var seen = new HashSet<string>();
        foreach (string[] t in e.Tags)
        {
            if (t.Length < 2) continue;
            string name = t[0];
            if (name.Length != 1 || !char.IsAsciiLetter(name[0])) continue;
            if (!seen.Add(name + " " + t[1])) continue;
            conn.Execute("INSERT INTO tags (event_id, tag, value) VALUES (?, ?, ?)", e.Id, name, t[1]);
        }
    }

    // ---- Query builder (positional '?' placeholders for sqlite-net) ----

    /// <summary>What a filter query should project: whole events, a count, or authors.</summary>
    private enum Shape { Events, Count, Pubkeys }

    private static (string, List<object?>) BuildQuery(Filter f, int limit, Shape shape)
    {
        var where = new List<string>();
        var args = new List<object?>();

        void InClause(string column, IEnumerable<object?> values)
        {
            var marks = new List<string>();
            foreach (object? v in values)
            {
                marks.Add("?");
                args.Add(v);
            }
            where.Add($"{column} IN ({string.Join(", ", marks)})");
        }

        if (f.Ids is not null)
        {
            if (f.Ids.Count == 0) return Impossible(shape);
            InClause("id", f.Ids);
        }
        if (f.Authors is not null)
        {
            if (f.Authors.Count == 0) return Impossible(shape);
            InClause("pubkey", f.Authors);
        }
        if (f.Kinds is not null)
        {
            if (f.Kinds.Count == 0) return Impossible(shape);
            InClause("kind", f.Kinds.Cast<object?>());
        }
        if (f.Since is not null)
        {
            where.Add("created_at >= ?");
            args.Add(f.Since.Value);
        }
        if (f.Until is not null)
        {
            where.Add("created_at <= ?");
            args.Add(f.Until.Value);
        }

        foreach ((string name, List<string> values) in f.TagFilters)
        {
            if (values.Count == 0) return Impossible(shape);
            var marks = new List<string>();
            args.Add(name);
            foreach (string v in values)
            {
                marks.Add("?");
                args.Add(v);
            }
            where.Add($"id IN (SELECT event_id FROM tags WHERE tag = ? AND value IN ({string.Join(", ", marks)}))");
        }

        if (!string.IsNullOrEmpty(f.Search))
        {
            where.Add("LOWER(content) LIKE ?");
            args.Add("%" + f.Search.ToLowerInvariant().Replace("%", "").Replace("_", "") + "%");
        }

        string whereSql = where.Count > 0 ? "WHERE " + string.Join(" AND ", where) : "";

        if (shape == Shape.Count)
            return ($"SELECT COUNT(*) FROM events {whereSql}", args);
        if (shape == Shape.Pubkeys)
            return ($"SELECT pubkey FROM events {whereSql}", args);

        // One row beyond the limit, so the caller can tell whether more remain (NIP-67).
        args.Add(limit + 1);
        string sql = $"""
            SELECT id, pubkey, created_at, kind, content, tags, sig
            FROM events {whereSql}
            ORDER BY created_at DESC, id ASC
            LIMIT ?
            """;
        return (sql, args);
    }

    private static (string, List<object?>) Impossible(Shape shape) =>
        (shape switch
         {
             Shape.Count => "SELECT 0",
             Shape.Pubkeys => "SELECT pubkey FROM events WHERE 0",
             _ => "SELECT id, pubkey, created_at, kind, content, tags, sig FROM events WHERE 0",
         },
         new List<object?>());

    private static NostrEvent ToEvent(EventRow r) => new()
    {
        Id = r.Id,
        Pubkey = r.Pubkey,
        CreatedAt = r.CreatedAt,
        Kind = r.Kind,
        Content = r.Content,
        Tags = JsonSerializer.Deserialize<string[][]>(r.Tags) ?? [],
        Sig = r.Sig,
    };

    // ---- Row-mapping POCOs for sqlite-net's Query<T> ----

    private sealed class EventRow
    {
        [Column("id")] public string Id { get; set; } = "";
        [Column("pubkey")] public string Pubkey { get; set; } = "";
        [Column("created_at")] public long CreatedAt { get; set; }
        [Column("kind")] public int Kind { get; set; }
        [Column("content")] public string Content { get; set; } = "";
        [Column("tags")] public string Tags { get; set; } = "[]";
        [Column("sig")] public string Sig { get; set; } = "";
    }

    private sealed class IdCreated
    {
        [Column("id")] public string Id { get; set; } = "";
        [Column("created_at")] public long CreatedAt { get; set; }
    }

    private sealed class CreatedRow
    {
        [Column("created_at")] public long CreatedAt { get; set; }
    }

    private sealed class PubkeyRow
    {
        [Column("pubkey")] public string Pubkey { get; set; } = "";
    }

    private sealed class ModerationRow
    {
        [Column("item")] public string Item { get; set; } = "";
        [Column("reason")] public string Reason { get; set; } = "";
    }

    private sealed class SettingRow
    {
        [Column("key")] public string Key { get; set; } = "";
        [Column("value")] public string Value { get; set; } = "";
    }
}
