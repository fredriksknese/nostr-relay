namespace NostrRelay;

/// <summary>NIP-11: Relay Information Document.</summary>
public static class Nip11
{
    public const string SoftwareUrl = "https://github.com/fredriksknese/nostr-relay";
    public const string SoftwareVersion = "1.0.0";

    // NIPs whose relay-side behaviour is implemented here. Client-only NIPs are
    // implicitly supported because their events are stored and served.
    //
    // Nothing deprecated or unrecommended is advertised: NIP-04 (superseded by NIP-17) and
    // NIP-28 (superseded by NIP-29) are gone, as are NIP-12/16/20/33, which no longer exist
    // as separate NIPs since they were folded into NIP-01. NIP-15 and NIP-22 were reassigned
    // to unrelated specifications after the numbers this relay used to claim them for
    // (end-of-stored-events and created_at limits) moved into NIP-01 and NIP-11.
    public static readonly int[] SupportedNips =
    [
        1, 2, 9, 11, 13, 17, 23, 25, 40, 42, 45, 50, 59, 62, 65, 67, 70, 86, 98,
    ];

    public static object Build(Config cfg, Management mgmt) => new
    {
        name = mgmt.Name,
        description = mgmt.Description,
        banner = string.IsNullOrEmpty(cfg.Banner) ? null : cfg.Banner,
        icon = string.IsNullOrEmpty(mgmt.Icon) ? null : mgmt.Icon,
        pubkey = string.IsNullOrEmpty(cfg.Pubkey) ? null : cfg.Pubkey,
        contact = string.IsNullOrEmpty(cfg.Contact) ? null : cfg.Contact,
        supported_nips = SupportedNips,
        software = SoftwareUrl,
        version = SoftwareVersion,
        // Omitted entirely when retention is unlimited, which NIP-11 treats as the default.
        retention = cfg.MaxEventAgeSeconds > 0
            ? new object[] { new { time = cfg.MaxEventAgeSeconds } }
            : null,
        limitation = new
        {
            max_message_length = cfg.MaxMessageBytes,
            max_subscriptions = cfg.MaxSubscriptions,
            max_filters = cfg.MaxFilters,
            max_limit = cfg.MaxLimit,
            max_event_tags = 10000,
            max_content_length = cfg.MaxContentLength,
            min_pow_difficulty = cfg.MinPowDifficulty,
            auth_required = cfg.AuthRequiredForRead || cfg.AuthRequiredForWrite,
            payment_required = false,
            restricted_writes = cfg.AuthRequiredForWrite,
            created_at_lower_limit = cfg.CreatedAtLowerDelta == 0 ? (long?)null : cfg.CreatedAtLowerDelta,
            created_at_upper_limit = cfg.CreatedAtUpperDelta == 0 ? (long?)null : cfg.CreatedAtUpperDelta,
        },
    };
}
