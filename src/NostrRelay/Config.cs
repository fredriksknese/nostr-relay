using System.Globalization;
using System.Text;

namespace NostrRelay;

/// <summary>Thrown when the command line cannot be interpreted.</summary>
public sealed class ConfigException(string message) : Exception(message);

/// <summary>Runtime configuration, populated from command-line arguments and environment variables.</summary>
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

    // NIP-86 relay management API: comma-separated admin pubkeys (empty disables the API)
    public string RelayAdmins { get; init; } = "";

    // Limits (NIP-11 limitation)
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

    // Retention: discard stored events older than this many seconds (0 = keep forever)
    public long MaxEventAgeSeconds { get; init; } = 0;

    private enum Kind { Str, Num, Bool }

    /// <summary>A single setting, addressable as a command-line option or an environment variable.</summary>
    private sealed record Option(
        string Env, string Cli, Kind Kind, string Default, string Help, string? Alias = null);

    private static readonly Option[] Options =
    [
        new("HOST", "--host", Kind.Str, "0.0.0.0", "Listen address"),
        new("PORT", "--port", Kind.Num, "7777", "Listen port", "-p"),
        new("DB_PATH", "--db-path", Kind.Str, "nostr-relay.db", "SQLite database file", "-d"),

        new("RELAY_NAME", "--relay-name", Kind.Str, "sqlite-nostr-relay", "NIP-11 name"),
        new("RELAY_DESCRIPTION", "--relay-description", Kind.Str, "A Nostr relay backed by SQLite.",
            "NIP-11 description"),
        new("RELAY_BANNER", "--relay-banner", Kind.Str, "", "NIP-11 banner URL"),
        new("RELAY_ICON", "--relay-icon", Kind.Str, "", "NIP-11 icon URL"),
        new("RELAY_PUBKEY", "--relay-pubkey", Kind.Str, "", "NIP-11 operator pubkey (hex)"),
        new("RELAY_CONTACT", "--relay-contact", Kind.Str, "", "NIP-11 operator contact"),
        new("RELAY_URL", "--relay-url", Kind.Str, "ws://localhost:<port>",
            "Public relay URL (also the NIP-42 AUTH relay)"),

        new("RELAY_ADMINS", "--relay-admins", Kind.Str, "",
            "NIP-86 admin pubkeys, comma separated (empty disables the API)"),

        new("MAX_EVENT_BYTES", "--max-event-bytes", Kind.Num, "262144", "Largest accepted event"),
        new("MAX_MESSAGE_BYTES", "--max-message-bytes", Kind.Num, "524288", "Largest accepted message"),
        new("MAX_SUBSCRIPTIONS", "--max-subscriptions", Kind.Num, "32", "Subscriptions per connection"),
        new("MAX_FILTERS", "--max-filters", Kind.Num, "16", "Filters per subscription"),
        new("MAX_LIMIT", "--max-limit", Kind.Num, "5000", "Largest filter limit"),
        new("MAX_CONTENT_LENGTH", "--max-content-length", Kind.Num, "102400", "Largest event content"),
        new("CREATED_AT_LOWER_DELTA", "--created-at-lower-delta", Kind.Num, "0",
            "Reject events older than this many seconds (0 = no bound)"),
        new("CREATED_AT_UPPER_DELTA", "--created-at-upper-delta", Kind.Num, "900",
            "Reject events this many seconds in the future"),

        new("MIN_POW_DIFFICULTY", "--min-pow-difficulty", Kind.Num, "0",
            "Require NIP-13 proof of work (0 = off)"),

        new("AUTH_REQUIRED_FOR_READ", "--auth-required-for-read", Kind.Bool, "false",
            "Require NIP-42 auth to REQ/COUNT"),
        new("AUTH_REQUIRED_FOR_WRITE", "--auth-required-for-write", Kind.Bool, "false",
            "Require NIP-42 auth to publish"),

        new("CLEANUP_INTERVAL_MS", "--cleanup-interval-ms", Kind.Num, "60000",
            "NIP-40 expiration purge interval (ms)"),

        new("MAX_EVENT_AGE_SECONDS", "--max-event-age-seconds", Kind.Num, "0",
            "Delete stored events older than this many seconds (0 = keep forever)"),
    ];

    /// <summary>Configuration from the environment alone.</summary>
    public static Config FromEnvironment() => Parse([]);

    /// <summary>
    /// Configuration from the environment, overridden by command-line arguments.
    /// Throws <see cref="ConfigException"/> if the arguments are malformed.
    /// </summary>
    public static Config Parse(string[] args)
    {
        Dictionary<string, string> cli = ParseArgs(args);

        int port = (int)Num("PORT", 7777);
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

            RelayAdmins = Str("RELAY_ADMINS", ""),

            MaxEventBytes = (int)Num("MAX_EVENT_BYTES", 262144),
            MaxMessageBytes = (int)Num("MAX_MESSAGE_BYTES", 524288),
            MaxSubscriptions = (int)Num("MAX_SUBSCRIPTIONS", 32),
            MaxFilters = (int)Num("MAX_FILTERS", 16),
            MaxLimit = (int)Num("MAX_LIMIT", 5000),
            MaxContentLength = (int)Num("MAX_CONTENT_LENGTH", 102400),
            CreatedAtLowerDelta = Num("CREATED_AT_LOWER_DELTA", 0),
            CreatedAtUpperDelta = Num("CREATED_AT_UPPER_DELTA", 900),

            MinPowDifficulty = (int)Num("MIN_POW_DIFFICULTY", 0),

            AuthRequiredForRead = Bool("AUTH_REQUIRED_FOR_READ", false),
            AuthRequiredForWrite = Bool("AUTH_REQUIRED_FOR_WRITE", false),

            CleanupIntervalMs = (int)Num("CLEANUP_INTERVAL_MS", 60000),

            MaxEventAgeSeconds = Num("MAX_EVENT_AGE_SECONDS", 0),
        };

        // Command line wins over the environment, which wins over the built-in default.
        string Str(string env, string fallback)
        {
            if (cli.TryGetValue(env, out string? v)) return v;
            string? e = Environment.GetEnvironmentVariable(env);
            return string.IsNullOrEmpty(e) ? fallback : e;
        }

        long Num(string env, long fallback)
        {
            if (cli.TryGetValue(env, out string? v))
            {
                return long.TryParse(v, NumberStyles.Integer, CultureInfo.InvariantCulture, out long n)
                    ? n
                    : throw new ConfigException($"{Find(env).Cli}: '{v}' is not an integer");
            }
            string? e = Environment.GetEnvironmentVariable(env);
            return long.TryParse(e, NumberStyles.Integer, CultureInfo.InvariantCulture, out long m) ? m : fallback;
        }

        bool Bool(string env, bool fallback)
        {
            if (cli.TryGetValue(env, out string? v))
            {
                return TryBool(v, out bool b)
                    ? b
                    : throw new ConfigException($"{Find(env).Cli}: '{v}' is not a boolean");
            }
            string? e = Environment.GetEnvironmentVariable(env);
            if (string.IsNullOrEmpty(e)) return fallback;
            return TryBool(e, out bool c) && c;
        }
    }

    /// <summary>True if the arguments ask for the usage text rather than a relay.</summary>
    public static bool IsHelpRequested(string[] args) =>
        args.Any(a => a is "-h" or "--help" or "-?" or "/?");

    /// <summary>Reduces the arguments to a map of environment-variable name → raw value.</summary>
    private static Dictionary<string, string> ParseArgs(string[] args)
    {
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        for (int i = 0; i < args.Length; i++)
        {
            string arg = args[i];
            if (arg is "-h" or "--help" or "-?" or "/?") continue;
            if (arg.Length == 0 || arg[0] != '-')
                throw new ConfigException($"unexpected argument '{arg}'");

            string name = arg;
            string? value = null;
            int eq = arg.IndexOf('=');
            if (eq > 0)
            {
                name = arg[..eq];
                value = arg[(eq + 1)..];
            }

            Option opt = TryFind(name)
                ?? throw new ConfigException($"unknown option '{name}'");

            if (value is null)
            {
                // A bare boolean flag means "on" unless followed by an explicit value.
                if (opt.Kind == Kind.Bool)
                    value = i + 1 < args.Length && TryBool(args[i + 1], out _) ? args[++i] : "true";
                else if (i + 1 < args.Length)
                    value = args[++i];
                else
                    throw new ConfigException($"option '{name}' requires a value");
            }

            values[opt.Env] = value;
        }
        return values;
    }

    private static Option? TryFind(string cli) =>
        Options.FirstOrDefault(o =>
            string.Equals(o.Cli, cli, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(o.Alias, cli, StringComparison.Ordinal));

    private static Option Find(string env) => Options.First(o => o.Env == env);

    private static bool TryBool(string value, out bool result)
    {
        switch (value.ToLowerInvariant())
        {
            case "1" or "true" or "yes" or "on": result = true; return true;
            case "0" or "false" or "no" or "off": result = false; return true;
            default: result = false; return false;
        }
    }

    /// <summary>Usage text listing every option, its environment variable and its default.</summary>
    public static string Usage()
    {
        var sb = new StringBuilder();
        sb.AppendLine("nostr-relay — a Nostr relay backed by SQLite");
        sb.AppendLine();
        sb.AppendLine("Usage: NostrRelay [options]");
        sb.AppendLine();
        sb.AppendLine("Every option can also be set with the environment variable shown in");
        sb.AppendLine("brackets; a command-line option overrides the environment.");
        sb.AppendLine();
        sb.AppendLine("Options:");

        const string Help = "-h, --help";
        int width = Math.Max(Help.Length, Options.Max(o => Flags(o).Length));
        foreach (Option o in Options)
        {
            sb.Append("  ").Append(Flags(o).PadRight(width)).Append("  ").Append(o.Help);
            sb.Append(" [").Append(o.Env);
            if (o.Default.Length > 0) sb.Append(", default: ").Append(o.Default);
            sb.AppendLine("]");
        }
        sb.Append("  ").Append(Help.PadRight(width)).AppendLine("  Show this help and exit");
        return sb.ToString();

        static string Flags(Option o) =>
            o.Alias is null ? o.Cli + Value(o) : $"{o.Alias}, {o.Cli}{Value(o)}";

        static string Value(Option o) => o.Kind switch
        {
            Kind.Num => " <n>",
            Kind.Bool => " [true|false]",
            _ => " <value>",
        };
    }
}
