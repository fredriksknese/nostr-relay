using System.Collections.Concurrent;
using System.Text.Json;

namespace NostrRelay;

/// <summary>Core relay: connection registry, subscriptions and NIP-01 message handling.</summary>
public sealed class Relay
{
    private readonly ConcurrentDictionary<string, Connection> _connections = new();
    private readonly Store _store;
    private readonly Config _cfg;
    private readonly Management _mgmt;

    public Relay(Store store, Config cfg, Management mgmt)
    {
        _store = store;
        _cfg = cfg;
        _mgmt = mgmt;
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

        // created_at bounds, advertised in the NIP-11 limitation block.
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

        // NIP-86 moderation. These lists are held in memory, so checking them here is cheap.
        if (_mgmt.IsPubkeyBanned(e.Pubkey))
        {
            await conn.SendAsync(["OK", e.Id, false, "blocked: this pubkey is banned from this relay"]);
            return;
        }
        if (!_mgmt.IsPubkeyAllowed(e.Pubkey))
        {
            await conn.SendAsync(["OK", e.Id, false, "blocked: this relay only accepts events from allowed pubkeys"]);
            return;
        }
        if (!_mgmt.IsKindAllowed(e.Kind))
        {
            await conn.SendAsync(["OK", e.Id, false, $"blocked: this relay does not accept kind {e.Kind}"]);
            return;
        }
        if (_mgmt.IsEventBanned(e.Id))
        {
            await conn.SendAsync(["OK", e.Id, false, "blocked: this event is banned from this relay"]);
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

        // NIP-62 request to vanish. Honoured only when the request names this relay, so a
        // copy broadcast at some other relay does not wipe an account here by accident.
        if (e.IsVanishRequest)
        {
            if (!AddressedToThisRelay(e))
            {
                await conn.SendAsync(["OK", e.Id, false,
                    "invalid: request to vanish has no relay tag for this relay"]);
                return;
            }
            try
            {
                await _store.ApplyVanishAsync(e);
            }
            catch (Exception ex)
            {
                await conn.SendAsync(["OK", e.Id, false, $"error: {ex.Message}"]);
                return;
            }
        }

        // Ephemeral events are broadcast but never stored (NIP-01).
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

    /// <summary>
    /// NIP-62: does a request to vanish name this relay? A <c>relay</c> tag of
    /// <c>ALL_RELAYS</c> names every relay at once.
    /// </summary>
    private bool AddressedToThisRelay(NostrEvent e)
    {
        foreach (string[] t in e.Tags)
        {
            if (t.Length < 2 || t[0] != "relay") continue;
            if (t[1] == "ALL_RELAYS" || Auth.UrlsMatch(t[1], _cfg.RelayUrl)) return true;
        }
        return false;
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
        bool hasMore = false;
        foreach (Filter f in filters)
        {
            Page page = await _store.QueryAsync(f, _cfg.MaxLimit);
            hasMore |= page.HasMore;
            foreach (NostrEvent e in page.Events)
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

        // End of stored events (NIP-01), with the NIP-67 completeness hint: "more" if any
        // filter was truncated, "finish" when the client has seen everything we hold.
        await conn.SendAsync(["EOSE", subId, new[] { hasMore ? "more" : "finish" }]);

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
        string? hll = null;
        int filterCount = root.GetArrayLength() - 2;
        for (int i = 2; i < root.GetArrayLength(); i++)
        {
            Filter? f = Filter.Parse(root[i]);
            if (f is null)
            {
                await conn.SendAsync(["CLOSED", subId, "invalid: malformed filter"]);
                return;
            }

            // A HyperLogLog is only meaningful for one eligible filter: the register layout
            // is derived from that filter's first tag, so sketches over different filters
            // cannot be combined into one answer.
            int? offset = filterCount == 1 ? Hll.Offset(f) : null;
            if (offset is not null)
            {
                List<string> pubkeys = await _store.PubkeysAsync(f);
                total += pubkeys.Count;
                hll = Hll.Compute(pubkeys, offset.Value);
            }
            else
            {
                total += await _store.CountAsync(f, _cfg.MaxLimit);
            }
        }

        var response = new Dictionary<string, object> { ["count"] = total };
        if (hll is not null) response["hll"] = hll;
        await conn.SendAsync(["COUNT", subId, response]);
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
