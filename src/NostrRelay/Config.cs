namespace NostrRelay;

/// <summary>Runtime configuration, populated from environment variables.</summary>
public sealed class Config
{
    public string Host { get; init; } = "0.0.0.0";
    public int Port { get; init; } = 7777;
    public string DbPath { get; init; } = "nostr-relay.db";

    // NIP-11 relay information document
    public string Name { get; init; } = "sqlite-nostr-relay";
    public string Description { get; init; } = "A Nostr relay backed by SQLite.";
    public string Banner { get; init; } = "";
    public string Icon { get; init; } = "";
    public string Pubkey { get; init; } = "";
    public string Contact { get; init; } = "";
    public string RelayUrl { get; init; } = "ws://localhost:7777";

    // Limits (NIP-11 limitation / NIP-22)
    public int MaxEventBytes { get; init; } = 262144;
    public int MaxMessageBytes { get; init; } = 524288;
    public int MaxSubscriptions { get; init; } = 32;
    public int MaxFilters { get; init; } = 16;
    public int MaxLimit { get; init; } = 5000;
    public int MaxContentLength { get; init; } = 102400;
    public long CreatedAtLowerDelta { get; init; } = 0;   // 0 = no lower bound
    public long CreatedAtUpperDelta { get; init; } = 900; // 15 min into future

    // NIP-13 Proof of Work
    public int MinPowDifficulty { get; init; } = 0;

    // NIP-42 Authentication
    public bool AuthRequiredForRead { get; init; } = false;
    public bool AuthRequiredForWrite { get; init; } = false;

    // NIP-40 expiration purge interval
    public int CleanupIntervalMs { get; init; } = 60000;

    public static Config FromEnvironment()
    {
        int port = Num("PORT", 7777);
        return new Config
        {
            Host = Str("HOST", "0.0.0.0"),
            Port = port,
            DbPath = Str("DB_PATH", "nostr-relay.db"),

            Name = Str("RELAY_NAME", "sqlite-nostr-relay"),
            Description = Str("RELAY_DESCRIPTION", "A Nostr relay backed by SQLite."),
            Banner = Str("RELAY_BANNER", ""),
            Icon = Str("RELAY_ICON", ""),
            Pubkey = Str("RELAY_PUBKEY", ""),
            Contact = Str("RELAY_CONTACT", ""),
            RelayUrl = Str("RELAY_URL", $"ws://localhost:{port}"),

            MaxEventBytes = Num("MAX_EVENT_BYTES", 262144),
            MaxMessageBytes = Num("MAX_MESSAGE_BYTES", 524288),
            MaxSubscriptions = Num("MAX_SUBSCRIPTIONS", 32),
            MaxFilters = Num("MAX_FILTERS", 16),
            MaxLimit = Num("MAX_LIMIT", 5000),
            MaxContentLength = Num("MAX_CONTENT_LENGTH", 102400),
            CreatedAtLowerDelta = Num("CREATED_AT_LOWER_DELTA", 0),
            CreatedAtUpperDelta = Num("CREATED_AT_UPPER_DELTA", 900),

            MinPowDifficulty = Num("MIN_POW_DIFFICULTY", 0),

            AuthRequiredForRead = Bool("AUTH_REQUIRED_FOR_READ", false),
            AuthRequiredForWrite = Bool("AUTH_REQUIRED_FOR_WRITE", false),

            CleanupIntervalMs = Num("CLEANUP_INTERVAL_MS", 60000),
        };
    }

    private static string Str(string name, string fallback)
    {
        string? v = Environment.GetEnvironmentVariable(name);
        return string.IsNullOrEmpty(v) ? fallback : v;
    }

    private static int Num(string name, int fallback)
    {
        string? v = Environment.GetEnvironmentVariable(name);
        return int.TryParse(v, out int n) ? n : fallback;
    }

    private static bool Bool(string name, bool fallback)
    {
        string? v = Environment.GetEnvironmentVariable(name);
        if (string.IsNullOrEmpty(v)) return fallback;
        return v is "1" or "true" or "yes" or "on" or "True" or "TRUE";
    }
}
