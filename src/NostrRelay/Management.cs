namespace NostrRelay;

/// <summary>
/// The relay state the NIP-86 management API can change: moderation lists, and the parts of
/// the NIP-11 document an operator may want to edit without a restart. Everything is held in
/// memory so the hot path (accepting an event) never touches the database, and written
/// through to the <see cref="Store"/> so it survives one.
/// </summary>
public sealed class Management
{
    // Moderation list names, used as the `list_name` column value in the store.
    private const string BannedPubkeys = "banned_pubkeys";
    private const string AllowedPubkeys = "allowed_pubkeys";
    private const string BannedEvents = "banned_events";
    private const string AllowedKinds = "allowed_kinds";
    private const string BlockedIps = "blocked_ips";

    // Setting keys.
    private const string NameKey = "relay_name";
    private const string DescriptionKey = "relay_description";
    private const string IconKey = "relay_icon";

    private readonly Store _store;
    private readonly HashSet<string> _admins;
    private readonly Lock _gate = new();

    private Dictionary<string, string> _bannedPubkeys = new(StringComparer.Ordinal);
    private Dictionary<string, string> _allowedPubkeys = new(StringComparer.Ordinal);
    private Dictionary<string, string> _bannedEvents = new(StringComparer.Ordinal);
    private Dictionary<string, string> _blockedIps = new(StringComparer.Ordinal);
    private HashSet<int> _allowedKinds = [];

    private string _name;
    private string _description;
    private string _icon;

    private Management(Store store, Config cfg)
    {
        _store = store;
        _admins = new HashSet<string>(
            cfg.RelayAdmins.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(p => p.ToLowerInvariant()),
            StringComparer.Ordinal);
        _name = cfg.Name;
        _description = cfg.Description;
        _icon = cfg.Icon;
    }

    public static async Task<Management> CreateAsync(Store store, Config cfg)
    {
        var mgmt = new Management(store, cfg);
        await mgmt.ReloadAsync();
        return mgmt;
    }

    /// <summary>True when at least one admin pubkey is configured; otherwise NIP-86 is off.</summary>
    public bool ApiEnabled => _admins.Count > 0;

    public bool IsAdmin(string pubkey) => _admins.Contains(pubkey.ToLowerInvariant());

    // ---- Queries on the hot path ----

    public bool IsPubkeyBanned(string pubkey)
    {
        lock (_gate) return _bannedPubkeys.ContainsKey(pubkey);
    }

    /// <summary>An empty allow list means "everyone"; a non-empty one turns it into a whitelist.</summary>
    public bool IsPubkeyAllowed(string pubkey)
    {
        lock (_gate) return _allowedPubkeys.Count == 0 || _allowedPubkeys.ContainsKey(pubkey);
    }

    public bool IsEventBanned(string id)
    {
        lock (_gate) return _bannedEvents.ContainsKey(id);
    }

    /// <summary>As with pubkeys, an empty allowed-kinds list accepts every kind.</summary>
    public bool IsKindAllowed(int kind)
    {
        lock (_gate) return _allowedKinds.Count == 0 || _allowedKinds.Contains(kind);
    }

    public bool IsIpBlocked(string? ip)
    {
        if (ip is null) return false;
        lock (_gate) return _blockedIps.ContainsKey(ip);
    }

    // ---- Relay identity (NIP-11) ----

    public string Name { get { lock (_gate) return _name; } }
    public string Description { get { lock (_gate) return _description; } }
    public string Icon { get { lock (_gate) return _icon; } }

    // ---- Mutations ----

    public Task BanPubkeyAsync(string pubkey, string reason) => AddAsync(BannedPubkeys, pubkey, reason);
    public Task UnbanPubkeyAsync(string pubkey) => RemoveAsync(BannedPubkeys, pubkey);
    public List<(string Item, string Reason)> ListBannedPubkeys() => Snapshot(() => _bannedPubkeys);

    public Task AllowPubkeyAsync(string pubkey, string reason) => AddAsync(AllowedPubkeys, pubkey, reason);
    public Task UnallowPubkeyAsync(string pubkey) => RemoveAsync(AllowedPubkeys, pubkey);
    public List<(string Item, string Reason)> ListAllowedPubkeys() => Snapshot(() => _allowedPubkeys);

    /// <summary>Ban an event and drop the stored copy, so the ban is not merely advisory.</summary>
    public async Task BanEventAsync(string id, string reason)
    {
        await _store.DeleteEventAsync(id);
        await AddAsync(BannedEvents, id, reason);
    }

    public Task AllowEventAsync(string id) => RemoveAsync(BannedEvents, id);
    public List<(string Item, string Reason)> ListBannedEvents() => Snapshot(() => _bannedEvents);

    public Task AllowKindAsync(int kind) => AddAsync(AllowedKinds, kind.ToString(), "");
    public Task DisallowKindAsync(int kind) => RemoveAsync(AllowedKinds, kind.ToString());

    public List<int> ListAllowedKinds()
    {
        lock (_gate) return _allowedKinds.Order().ToList();
    }

    public Task BlockIpAsync(string ip, string reason) => AddAsync(BlockedIps, ip, reason);
    public Task UnblockIpAsync(string ip) => RemoveAsync(BlockedIps, ip);
    public List<(string Item, string Reason)> ListBlockedIps() => Snapshot(() => _blockedIps);

    public async Task SetNameAsync(string value)
    {
        await _store.SetSettingAsync(NameKey, value);
        lock (_gate) _name = value;
    }

    public async Task SetDescriptionAsync(string value)
    {
        await _store.SetSettingAsync(DescriptionKey, value);
        lock (_gate) _description = value;
    }

    public async Task SetIconAsync(string value)
    {
        await _store.SetSettingAsync(IconKey, value);
        lock (_gate) _icon = value;
    }

    // ---- Store round trips ----

    private async Task AddAsync(string list, string item, string reason)
    {
        await _store.AddListEntryAsync(list, item, reason);
        await ReloadAsync();
    }

    private async Task RemoveAsync(string list, string item)
    {
        await _store.RemoveListEntryAsync(list, item);
        await ReloadAsync();
    }

    private async Task ReloadAsync()
    {
        Dictionary<string, string> banned = await LoadAsync(BannedPubkeys);
        Dictionary<string, string> allowed = await LoadAsync(AllowedPubkeys);
        Dictionary<string, string> events = await LoadAsync(BannedEvents);
        Dictionary<string, string> ips = await LoadAsync(BlockedIps);
        Dictionary<string, string> kinds = await LoadAsync(AllowedKinds);
        Dictionary<string, string> settings = await _store.SettingsAsync();

        lock (_gate)
        {
            _bannedPubkeys = banned;
            _allowedPubkeys = allowed;
            _bannedEvents = events;
            _blockedIps = ips;
            _allowedKinds = kinds.Keys
                .Select(k => int.TryParse(k, out int n) ? n : (int?)null)
                .OfType<int>()
                .ToHashSet();

            // A setting only overrides the configured value once it has actually been set.
            if (settings.TryGetValue(NameKey, out string? name)) _name = name;
            if (settings.TryGetValue(DescriptionKey, out string? desc)) _description = desc;
            if (settings.TryGetValue(IconKey, out string? icon)) _icon = icon;
        }
    }

    private async Task<Dictionary<string, string>> LoadAsync(string list) =>
        (await _store.ListEntriesAsync(list))
        .ToDictionary(r => r.Item, r => r.Reason, StringComparer.Ordinal);

    private List<(string Item, string Reason)> Snapshot(Func<Dictionary<string, string>> pick)
    {
        lock (_gate) return pick().Select(kv => (kv.Key, kv.Value)).OrderBy(r => r.Key).ToList();
    }
}
