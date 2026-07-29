namespace NostrRelay;

/// <summary>NIP-42: authentication of clients to relays.</summary>
public static class Auth
{
    private const int AuthKind = 22242;
    private const long MaxAuthAgeSeconds = 600;

    /// <summary>
    /// Validate a kind 22242 auth event against the issued challenge.
    /// Returns the authenticated pubkey, or an error message.
    /// </summary>
    public static (string? Pubkey, string? Error) Validate(
        NostrEvent e, string expectedChallenge, string relayUrl, long now)
    {
        if (e.Kind != AuthKind)
            return (null, "invalid: not a kind 22242 auth event");
        if (!e.Verify())
            return (null, "invalid: bad signature on auth event");
        if (Math.Abs(now - e.CreatedAt) > MaxAuthAgeSeconds)
            return (null, "invalid: auth event timestamp out of range");
        if (e.FirstTag("challenge") != expectedChallenge)
            return (null, "invalid: auth challenge mismatch");

        string? relay = e.FirstTag("relay");
        if (relay is null || !UrlsMatch(relay, relayUrl))
            return (null, "invalid: auth relay mismatch");

        return (e.Pubkey, null);
    }

    /// <summary>
    /// Compare two relay URLs the way clients write them: the transport is interchangeable
    /// (a relay reached over <c>https</c> is the same one as over <c>wss</c>) and a trailing
    /// slash is not significant.
    /// </summary>
    public static bool UrlsMatch(string a, string b) => Normalise(a) == Normalise(b);

    private static string Normalise(string url)
    {
        string s = url.Trim();
        if (s.StartsWith("http", StringComparison.OrdinalIgnoreCase))
            s = "ws" + s[4..];
        return s.TrimEnd('/').ToLowerInvariant();
    }
}
