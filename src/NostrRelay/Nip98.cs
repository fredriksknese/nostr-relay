using System.Text;
using System.Text.Json;

namespace NostrRelay;

/// <summary>
/// NIP-98: authorizing an HTTP request with a signed kind 27235 event carried, base64
/// encoded, in an <c>Authorization: Nostr &lt;event&gt;</c> header.
/// </summary>
public static class Nip98
{
    public const int HttpAuthKind = 27235;

    /// <summary>How far the auth event's timestamp may sit from now, in seconds.</summary>
    private const long MaxAgeSeconds = 60;

    /// <summary>
    /// Validate an <c>Authorization</c> header against the request it accompanies. Returns
    /// the authenticated pubkey, or an error message suitable for a 401 body. NIP-86 makes
    /// the <c>payload</c> tag mandatory, hence <paramref name="requirePayload"/>.
    /// </summary>
    public static (string? Pubkey, string? Error) Validate(
        string? header, string method, string url, byte[] body, bool requirePayload, long now)
    {
        if (string.IsNullOrWhiteSpace(header))
            return (null, "missing Authorization header");

        string value = header.Trim();
        if (!value.StartsWith("Nostr ", StringComparison.OrdinalIgnoreCase))
            return (null, "Authorization scheme must be 'Nostr'");

        NostrEvent? e;
        try
        {
            byte[] json = Convert.FromBase64String(value[6..].Trim());
            e = JsonSerializer.Deserialize<NostrEvent>(json, NostrEvent.JsonOptions);
        }
        catch (Exception ex) when (ex is FormatException or JsonException)
        {
            return (null, "Authorization event is not base64-encoded JSON");
        }

        if (e is null || !e.HasValidShape())
            return (null, "malformed authorization event");
        if (e.Kind != HttpAuthKind)
            return (null, $"authorization event must be kind {HttpAuthKind}");
        if (!e.Verify())
            return (null, "bad signature on authorization event");
        if (Math.Abs(now - e.CreatedAt) > MaxAgeSeconds)
            return (null, "authorization event timestamp out of range");

        string? u = e.FirstTag("u");
        if (u is null || !Auth.UrlsMatch(u, url))
            return (null, "authorization 'u' tag does not match the request URL");

        string? m = e.FirstTag("method");
        if (m is null || !string.Equals(m, method, StringComparison.OrdinalIgnoreCase))
            return (null, "authorization 'method' tag does not match the request method");

        string? payload = e.FirstTag("payload");
        if (payload is null)
        {
            if (requirePayload) return (null, "authorization event is missing the 'payload' tag");
        }
        else if (!string.Equals(payload, Crypto.ToHex(Crypto.Sha256(body)), StringComparison.OrdinalIgnoreCase))
        {
            return (null, "authorization 'payload' tag does not match the request body");
        }

        return (e.Pubkey, null);
    }

    /// <summary>The absolute URL of a request, as the client would have put it in the <c>u</c> tag.</summary>
    public static string RequestUrl(HttpRequest request) =>
        new StringBuilder()
            .Append(request.Scheme).Append("://").Append(request.Host.Value)
            .Append(request.PathBase.Value).Append(request.Path.Value)
            .Append(request.QueryString.Value)
            .ToString();
}
