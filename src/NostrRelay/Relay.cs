using System.Collections.Concurrent;
using System.Text.Json;

namespace NostrRelay;

/// <summary>Core relay: connection registry, subscriptions and NIP-01 message handling.</summary>
public sealed class Relay
{
    private readonly ConcurrentDictionary<string, Connection> _connections = new();
    private readonly Store _store;
    private readonly Config _cfg;

    public Relay(Store store, Config cfg)
    {
        _store = store;
        _cfg = cfg;
    }

    private static long Now() => DateTimeOffset.UtcNow.ToUnixTimeSeconds();

    public async Task<Connection> AddConnectionAsync(System.Net.WebSockets.WebSocket ws)
    {
        var conn = new Connection(ws);
        _connections[conn.Id] = conn;
        // NIP-42: offer an auth challenge immediately.
        await conn.SendAsync(["AUTH", conn.Challenge]);
        return conn;
    }

    public void RemoveConnection(Connection conn)
    {
        _connections.TryRemove(conn.Id, out _);
        conn.Dispose();
    }

    /// <summary>Handle one raw text frame from a client.</summary>
    public async Task HandleMessageAsync(Connection conn, string data)
    {
        if (data.Length > _cfg.MaxMessageBytes)
        {
            await conn.SendAsync(["NOTICE", "message too large"]);
            return;
        }

        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(data);
        }
        catch (JsonException)
        {
            await conn.SendAsync(["NOTICE", "invalid: malformed JSON"]);
            return;
        }

        using (doc)
        {
            JsonElement root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Array || root.GetArrayLength() == 0 ||
                root[0].ValueKind != JsonValueKind.String)
            {
                await conn.SendAsync(["NOTICE", "invalid: message must be a JSON array"]);
                return;
            }

            switch (root[0].GetString())
            {
                case "EVENT":
                    await HandleEventAsync(conn, root);
                    break;
                case "REQ":
                    await HandleReqAsync(conn, root);
                    break;
                case "COUNT":
                    await HandleCountAsync(conn, root);
                    break;
                case "CLOSE":
                    HandleClose(conn, root);
                    break;
                case "AUTH":
                    await HandleAuthAsync(conn, root);
                    break;
                default:
                    await conn.SendAsync(["NOTICE", $"invalid: unknown message type {root[0].GetString()}"]);
                    break;
            }
        }
    }

    // ---- EVENT ----

    private static NostrEvent? Deserialize(JsonElement el)
    {
        if (el.ValueKind != JsonValueKind.Object) return null;
        try
        {
            return el.Deserialize<NostrEvent>(NostrEvent.JsonOptions);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private async Task HandleEventAsync(Connection conn, JsonElement root)
    {
        if (root.GetArrayLength() < 2)
        {
            await conn.SendAsync(["OK", "", false, "invalid: missing event"]);
            return;
        }

        NostrEvent? maybe = Deserialize(root[1]);
        if (maybe is null || !maybe.HasValidShape())
        {
            string id = root[1].ValueKind == JsonValueKind.Object &&
                        root[1].TryGetProperty("id", out JsonElement idEl) &&
                        idEl.ValueKind == JsonValueKind.String
                ? idEl.GetString()!
                : "";
            await conn.SendAsync(["OK", id, false, "invalid: malformed event"]);
            return;
        }

        NostrEvent e = maybe;
        long now = Now();

        if (JsonSerializer.Serialize(e, NostrEvent.JsonOptions).Length > _cfg.MaxEventBytes)
        {
            await conn.SendAsync(["OK", e.Id, false, "invalid: event exceeds size limit"]);
            return;
        }
        if (e.Content.Length > _cfg.MaxContentLength)
        {
            await conn.SendAsync(["OK", e.Id, false, "invalid: content too long"]);
            return;
        }

        // NIP-22 created_at bounds.
        if (_cfg.CreatedAtUpperDelta > 0 && e.CreatedAt > now + _cfg.CreatedAtUpperDelta)
        {
            await conn.SendAsync(["OK", e.Id, false, "invalid: event created_at is too far in the future"]);
            return;
        }
        if (_cfg.CreatedAtLowerDelta > 0 && e.CreatedAt < now - _cfg.CreatedAtLowerDelta)
        {
            await conn.SendAsync(["OK", e.Id, false, "invalid: event created_at is too far in the past"]);
            return;
        }

        if (!e.Verify())
        {
            await conn.SendAsync(["OK", e.Id, false, "invalid: id or signature is wrong"]);
            return;
        }

        // NIP-13 proof of work.
        if (_cfg.MinPowDifficulty > 0)
        {
            int achieved = LeadingZeroBits(e.Id);
            int? committed = e.CommittedPow;
            if (achieved < _cfg.MinPowDifficulty || (committed is not null && achieved < committed))
            {
                await conn.SendAsync(["OK", e.Id, false,
                    $"pow: difficulty {achieved} is below required {_cfg.MinPowDifficulty}"]);
                return;
            }
        }

        // NIP-42 write authentication.
        if (_cfg.AuthRequiredForWrite && conn.AuthedPubkey is null)
        {
            await conn.SendAsync(["OK", e.Id, false, "auth-required: authentication required to publish"]);
            return;
        }

        // NIP-70 protected events.
        if (e.IsProtected)
        {
            if (conn.AuthedPubkey is null)
            {
                await conn.SendAsync(["OK", e.Id, false,
                    "auth-required: this event may only be published by its author"]);
                return;
            }
            if (conn.AuthedPubkey != e.Pubkey)
            {
                await conn.SendAsync(["OK", e.Id, false,
                    "blocked: only the author may publish this protected event"]);
                return;
            }
        }

        // NIP-09 deletion request.
        if (e.Kind == 5)
        {
            try
            {
                await _store.ApplyDeletionAsync(e);
            }
            catch (Exception ex)
            {
                await conn.SendAsync(["OK", e.Id, false, $"error: {ex.Message}"]);
                return;
            }
        }

        // NIP-16 ephemeral events are broadcast but never stored.
        if (e.IsEphemeral)
        {
            await conn.SendAsync(["OK", e.Id, true, ""]);
            await BroadcastAsync(e);
            return;
        }

        try
        {
            (bool stored, string reason) = await _store.InsertAsync(e);
            if (!stored)
            {
                bool ok = reason.StartsWith("duplicate");
                await conn.SendAsync(["OK", e.Id, ok, reason]);
                return;
            }
        }
        catch (Exception ex)
        {
            await conn.SendAsync(["OK", e.Id, false, $"error: {ex.Message}"]);
            return;
        }

        await conn.SendAsync(["OK", e.Id, true, ""]);
        await BroadcastAsync(e);
    }

    /// <summary>Fan out a newly accepted event to all matching live subscriptions.</summary>
    private async Task BroadcastAsync(NostrEvent e)
    {
        foreach (Connection conn in _connections.Values)
        {
            foreach (Subscription sub in conn.Subscriptions.Values)
            {
                if (sub.Filters.Any(f => f.Matches(e)))
                    await conn.SendAsync(["EVENT", sub.Id, e]);
            }
        }
    }

    // ---- REQ ----

    private async Task HandleReqAsync(Connection conn, JsonElement root)
    {
        if (root.GetArrayLength() < 2 || root[1].ValueKind != JsonValueKind.String)
        {
            await conn.SendAsync(["NOTICE", "invalid: bad subscription id"]);
            return;
        }
        string subId = root[1].GetString()!;
        if (subId.Length == 0 || subId.Length > 64)
        {
            await conn.SendAsync(["NOTICE", "invalid: bad subscription id"]);
            return;
        }

        int filterCount = root.GetArrayLength() - 2;
        if (filterCount <= 0)
        {
            await conn.SendAsync(["CLOSED", subId, "invalid: no filters provided"]);
            return;
        }
        if (filterCount > _cfg.MaxFilters)
        {
            await conn.SendAsync(["CLOSED", subId, "invalid: too many filters"]);
            return;
        }

        var filters = new List<Filter>();
        for (int i = 2; i < root.GetArrayLength(); i++)
        {
            Filter? f = Filter.Parse(root[i]);
            if (f is null)
            {
                await conn.SendAsync(["CLOSED", subId, "invalid: malformed filter"]);
                return;
            }
            filters.Add(f);
        }

        // NIP-42 read authentication.
        if (_cfg.AuthRequiredForRead && conn.AuthedPubkey is null)
        {
            await conn.SendAsync(["CLOSED", subId, "auth-required: authentication required to read"]);
            return;
        }

        if (!conn.Subscriptions.ContainsKey(subId) && conn.Subscriptions.Count >= _cfg.MaxSubscriptions)
        {
            await conn.SendAsync(["CLOSED", subId, "invalid: subscription limit reached"]);
            return;
        }

        // Deliver stored events (newest first), de-duplicated across filters.
        long now = Now();
        var seen = new HashSet<string>();
        var collected = new List<NostrEvent>();
        foreach (Filter f in filters)
        {
            foreach (NostrEvent e in await _store.QueryAsync(f, _cfg.MaxLimit))
            {
                if (!seen.Add(e.Id)) continue;
                long? exp = e.Expiration;
                if (exp is not null && exp <= now) continue; // hide expired (NIP-40)
                collected.Add(e);
            }
        }
        collected.Sort((a, b) =>
            a.CreatedAt != b.CreatedAt
                ? b.CreatedAt.CompareTo(a.CreatedAt)
                : string.CompareOrdinal(a.Id, b.Id));
        foreach (NostrEvent e in collected)
            await conn.SendAsync(["EVENT", subId, e]);

        // NIP-15 end of stored events.
        await conn.SendAsync(["EOSE", subId]);

        conn.Subscriptions[subId] = new Subscription(subId, filters);
    }

    // ---- COUNT (NIP-45) ----

    private async Task HandleCountAsync(Connection conn, JsonElement root)
    {
        if (root.GetArrayLength() < 2 || root[1].ValueKind != JsonValueKind.String)
        {
            await conn.SendAsync(["NOTICE", "invalid: bad subscription id"]);
            return;
        }
        string subId = root[1].GetString()!;

        if (_cfg.AuthRequiredForRead && conn.AuthedPubkey is null)
        {
            await conn.SendAsync(["CLOSED", subId, "auth-required: authentication required to read"]);
            return;
        }

        long total = 0;
        for (int i = 2; i < root.GetArrayLength(); i++)
        {
            Filter? f = Filter.Parse(root[i]);
            if (f is null)
            {
                await conn.SendAsync(["CLOSED", subId, "invalid: malformed filter"]);
                return;
            }
            total += await _store.CountAsync(f, _cfg.MaxLimit);
        }
        await conn.SendAsync(["COUNT", subId, new Dictionary<string, long> { ["count"] = total }]);
    }

    // ---- CLOSE ----

    private static void HandleClose(Connection conn, JsonElement root)
    {
        if (root.GetArrayLength() >= 2 && root[1].ValueKind == JsonValueKind.String)
            conn.Subscriptions.TryRemove(root[1].GetString()!, out _);
    }

    // ---- AUTH (NIP-42) ----

    private async Task HandleAuthAsync(Connection conn, JsonElement root)
    {
        NostrEvent? e = root.GetArrayLength() >= 2 ? Deserialize(root[1]) : null;
        if (e is null || !e.HasValidShape())
        {
            await conn.SendAsync(["OK", "", false, "invalid: malformed auth event"]);
            return;
        }

        (string? pubkey, string? error) = Auth.Validate(e, conn.Challenge, _cfg.RelayUrl, Now());
        if (error is not null)
        {
            await conn.SendAsync(["OK", e.Id, false, error]);
            return;
        }
        conn.AuthedPubkey = pubkey;
        await conn.SendAsync(["OK", e.Id, true, ""]);
    }

    // ---- NIP-13 ----

    private static int LeadingZeroBits(string hex)
    {
        int count = 0;
        foreach (char c in hex)
        {
            int nibble = Convert.ToInt32(c.ToString(), 16);
            if (nibble == 0)
            {
                count += 4;
                continue;
            }
            count += System.Numerics.BitOperations.LeadingZeroCount((uint)nibble) - 28;
            break;
        }
        return count;
    }
}
