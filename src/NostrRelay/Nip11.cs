namespace NostrRelay;

/// <summary>NIP-11: Relay Information Document.</summary>
public static class Nip11
{
    public const string SoftwareUrl = "https://github.com/fredriksknese/nostr-relay";
    public const string SoftwareVersion = "1.0.0";

    // NIPs whose relay-side behaviour is implemented here. Client-only NIPs are
    // implicitly supported because their events are stored and served.
    public static readonly int[] SupportedNips =
    [
        1, 2, 4, 9, 11, 12, 13, 15, 16, 17, 20, 22, 23, 25, 28, 33, 40, 42, 45, 50, 59, 65, 70,
    ];

    public static object Build(Config cfg) => new
    {
        name = cfg.Name,
        description = cfg.Description,
        banner = string.IsNullOrEmpty(cfg.Banner) ? null : cfg.Banner,
        icon = string.IsNullOrEmpty(cfg.Icon) ? null : cfg.Icon,
        pubkey = string.IsNullOrEmpty(cfg.Pubkey) ? null : cfg.Pubkey,
        contact = string.IsNullOrEmpty(cfg.Contact) ? null : cfg.Contact,
        supported_nips = SupportedNips,
        software = SoftwareUrl,
        version = SoftwareVersion,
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
