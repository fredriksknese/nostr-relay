namespace NostrRelay.Tests;

/// <summary>Command-line parsing and its precedence over the environment.</summary>
public sealed class ConfigTests
{
    [Fact]
    public void DefaultsWhenNoArguments()
    {
        // Cleared so the assertion holds on a machine that exports these itself.
        using var _ = new EnvVar("HOST", null);
        using var __ = new EnvVar("PORT", null);
        using var ___ = new EnvVar("DB_PATH", null);
        using var ____ = new EnvVar("AUTH_REQUIRED_FOR_WRITE", null);

        Config cfg = Config.Parse([]);
        Assert.Equal("0.0.0.0", cfg.Host);
        Assert.Equal(7777, cfg.Port);
        Assert.Equal("nostr-relay.db", cfg.DbPath);
        Assert.False(cfg.AuthRequiredForWrite);
    }

    [Fact]
    public void ReadsSeparateAndInlineValues()
    {
        Config cfg = Config.Parse(["--port", "9001", "--db-path=/tmp/relay.db", "--host", "127.0.0.1"]);
        Assert.Equal(9001, cfg.Port);
        Assert.Equal("/tmp/relay.db", cfg.DbPath);
        Assert.Equal("127.0.0.1", cfg.Host);
    }

    [Fact]
    public void ReadsShortAliases()
    {
        Config cfg = Config.Parse(["-p", "9002", "-d", "relay.db"]);
        Assert.Equal(9002, cfg.Port);
        Assert.Equal("relay.db", cfg.DbPath);
    }

    [Fact]
    public void BareBooleanFlagIsTrue()
    {
        Config cfg = Config.Parse(["--auth-required-for-write"]);
        Assert.True(cfg.AuthRequiredForWrite);
        Assert.False(cfg.AuthRequiredForRead);
    }

    [Theory]
    [InlineData("true", true)]
    [InlineData("false", false)]
    [InlineData("1", true)]
    [InlineData("off", false)]
    [InlineData("YES", true)]
    public void BooleanFlagTakesExplicitValue(string value, bool expected)
    {
        Assert.Equal(expected, Config.Parse(["--auth-required-for-read", value]).AuthRequiredForRead);
        Assert.Equal(expected, Config.Parse([$"--auth-required-for-read={value}"]).AuthRequiredForRead);
    }

    [Fact]
    public void RelayUrlDefaultFollowsThePortArgument()
    {
        Assert.Equal("ws://localhost:9003", Config.Parse(["--port", "9003"]).RelayUrl);
        Assert.Equal("wss://relay.example", Config.Parse(["--relay-url", "wss://relay.example"]).RelayUrl);
    }

    [Fact]
    public void ArgumentsOverrideTheEnvironment()
    {
        using var _ = new EnvVar("PORT", "9500");
        using var __ = new EnvVar("RELAY_NAME", "from-env");

        Assert.Equal(9500, Config.Parse([]).Port);
        Assert.Equal("from-env", Config.Parse([]).Name);

        Config cfg = Config.Parse(["--port", "9600"]);
        Assert.Equal(9600, cfg.Port);
        Assert.Equal("from-env", cfg.Name); // untouched settings still come from the environment
    }

    [Theory]
    [InlineData("--port", "abc")]        // not a number
    [InlineData("--auth-required-for-read", "maybe")]
    public void RejectsUnparseableValues(string option, string value)
    {
        Assert.Throws<ConfigException>(() => Config.Parse([$"{option}={value}"]));
    }

    [Fact]
    public void RetentionIsDisabledUnlessAskedFor()
    {
        using var _ = new EnvVar("MAX_EVENT_AGE_SECONDS", null);

        Assert.Equal(0, Config.Parse([]).MaxEventAgeSeconds);
        Assert.Equal(86400, Config.Parse(["--max-event-age-seconds", "86400"]).MaxEventAgeSeconds);
    }

    [Fact]
    public void RejectsUnknownOption() =>
        Assert.Throws<ConfigException>(() => Config.Parse(["--nope", "1"]));

    [Fact]
    public void RejectsMissingValue() =>
        Assert.Throws<ConfigException>(() => Config.Parse(["--port"]));

    [Fact]
    public void RejectsBareArgument() =>
        Assert.Throws<ConfigException>(() => Config.Parse(["relay.db"]));

    [Fact]
    public void RecognizesHelpFlags()
    {
        Assert.True(Config.IsHelpRequested(["--help"]));
        Assert.True(Config.IsHelpRequested(["--port", "1", "-h"]));
        Assert.False(Config.IsHelpRequested(["--port", "1"]));
        Assert.Contains("--min-pow-difficulty", Config.Usage());
    }

    /// <summary>Sets (or, with a null value, clears) an environment variable for the life of the test.</summary>
    private sealed class EnvVar : IDisposable
    {
        private readonly string _name;
        private readonly string? _previous;

        public EnvVar(string name, string? value)
        {
            _name = name;
            _previous = Environment.GetEnvironmentVariable(name);
            Environment.SetEnvironmentVariable(name, value);
        }

        public void Dispose() => Environment.SetEnvironmentVariable(_name, _previous);
    }
}
