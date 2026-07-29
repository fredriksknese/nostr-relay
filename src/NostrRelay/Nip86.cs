using System.Text.Json;

namespace NostrRelay;

/// <summary>
/// NIP-86: the relay management API. A JSON-RPC-shaped POST to the relay's own URL, carrying
/// <c>Content-Type: application/nostr+json+rpc</c> and authorized by a NIP-98 event whose
/// pubkey is one of the configured admins.
/// </summary>
public static class Nip86
{
    public const string ContentType = "application/nostr+json+rpc";

    /// <summary>
    /// The methods this relay actually implements, in the order <c>supportedmethods</c>
    /// reports them. The role and moderation-queue methods in the NIP are deliberately
    /// absent: they belong with NIP-43 membership, which the relay does not implement.
    /// </summary>
    private static readonly string[] Methods =
    [
        "supportedmethods",
        "banpubkey", "unbanpubkey", "listbannedpubkeys",
        "allowpubkey", "unallowpubkey", "listallowedpubkeys",
        "banevent", "allowevent", "listbannedevents",
        "allowkind", "disallowkind", "listallowedkinds",
        "blockip", "unblockip", "listblockedips",
        "changerelayname", "changerelaydescription", "changerelayicon",
    ];

    /// <summary>Does this request look like a management call rather than a NIP-11 fetch?</summary>
    public static bool Matches(HttpRequest request) =>
        HttpMethods.IsPost(request.Method) &&
        (request.ContentType ?? "").Contains(ContentType, StringComparison.OrdinalIgnoreCase);

    public static async Task HandleAsync(HttpContext context, Management mgmt)
    {
        context.Response.ContentType = ContentType;

        if (!mgmt.ApiEnabled)
        {
            await FailAsync(context, StatusCodes.Status404NotFound,
                "the relay management API is not enabled");
            return;
        }

        byte[] body;
        using (var ms = new MemoryStream())
        {
            await context.Request.Body.CopyToAsync(ms, context.RequestAborted);
            body = ms.ToArray();
        }

        // NIP-86 tightens NIP-98: the payload tag is mandatory here.
        (string? pubkey, string? error) = Nip98.Validate(
            context.Request.Headers.Authorization.ToString(),
            context.Request.Method,
            Nip98.RequestUrl(context.Request),
            body,
            requirePayload: true,
            DateTimeOffset.UtcNow.ToUnixTimeSeconds());

        if (error is not null)
        {
            await FailAsync(context, StatusCodes.Status401Unauthorized, error);
            return;
        }
        if (!mgmt.IsAdmin(pubkey!))
        {
            await FailAsync(context, StatusCodes.Status401Unauthorized,
                "this pubkey is not a relay administrator");
            return;
        }

        string method;
        JsonElement[] parameters;
        try
        {
            using JsonDocument doc = JsonDocument.Parse(body);
            method = doc.RootElement.TryGetProperty("method", out JsonElement m) &&
                     m.ValueKind == JsonValueKind.String
                ? m.GetString()!
                : "";
            parameters = doc.RootElement.TryGetProperty("params", out JsonElement p) &&
                         p.ValueKind == JsonValueKind.Array
                ? p.EnumerateArray().Select(e => e.Clone()).ToArray()
                : [];
        }
        catch (JsonException)
        {
            await FailAsync(context, StatusCodes.Status400BadRequest, "malformed request body");
            return;
        }

        try
        {
            object? result = await DispatchAsync(method, parameters, mgmt);
            await WriteAsync(context, new { result, error = (string?)null });
        }
        catch (Nip86Exception ex)
        {
            await WriteAsync(context, new { result = (object?)null, error = ex.Message });
        }
    }

    private static async Task<object?> DispatchAsync(string method, JsonElement[] p, Management mgmt)
    {
        switch (method)
        {
            case "supportedmethods":
                return Methods;

            case "banpubkey":
                await mgmt.BanPubkeyAsync(Pubkey(p, 0), Reason(p, 1));
                return true;
            case "unbanpubkey":
                await mgmt.UnbanPubkeyAsync(Pubkey(p, 0));
                return true;
            case "listbannedpubkeys":
                return mgmt.ListBannedPubkeys().Select(r => new { pubkey = r.Item, reason = r.Reason });

            case "allowpubkey":
                await mgmt.AllowPubkeyAsync(Pubkey(p, 0), Reason(p, 1));
                return true;
            case "unallowpubkey":
                await mgmt.UnallowPubkeyAsync(Pubkey(p, 0));
                return true;
            case "listallowedpubkeys":
                return mgmt.ListAllowedPubkeys().Select(r => new { pubkey = r.Item, reason = r.Reason });

            case "banevent":
                await mgmt.BanEventAsync(EventId(p, 0), Reason(p, 1));
                return true;
            case "allowevent":
                await mgmt.AllowEventAsync(EventId(p, 0));
                return true;
            case "listbannedevents":
                return mgmt.ListBannedEvents().Select(r => new { id = r.Item, reason = r.Reason });

            case "allowkind":
                await mgmt.AllowKindAsync(Number(p, 0));
                return true;
            case "disallowkind":
                await mgmt.DisallowKindAsync(Number(p, 0));
                return true;
            case "listallowedkinds":
                return mgmt.ListAllowedKinds();

            case "blockip":
                await mgmt.BlockIpAsync(Text(p, 0), Reason(p, 1));
                return true;
            case "unblockip":
                await mgmt.UnblockIpAsync(Text(p, 0));
                return true;
            case "listblockedips":
                return mgmt.ListBlockedIps().Select(r => new { ip = r.Item, reason = r.Reason });

            case "changerelayname":
                await mgmt.SetNameAsync(Text(p, 0));
                return true;
            case "changerelaydescription":
                await mgmt.SetDescriptionAsync(Text(p, 0));
                return true;
            case "changerelayicon":
                await mgmt.SetIconAsync(Text(p, 0));
                return true;

            default:
                throw new Nip86Exception($"unsupported method '{method}'");
        }
    }

    // ---- Parameter access ----

    private static string Text(JsonElement[] p, int i)
    {
        if (i >= p.Length || p[i].ValueKind != JsonValueKind.String)
            throw new Nip86Exception($"parameter {i} must be a string");
        return p[i].GetString()!;
    }

    /// <summary>Optional trailing reason; absent means the empty string.</summary>
    private static string Reason(JsonElement[] p, int i) =>
        i < p.Length && p[i].ValueKind == JsonValueKind.String ? p[i].GetString()! : "";

    private static int Number(JsonElement[] p, int i)
    {
        if (i >= p.Length || p[i].ValueKind != JsonValueKind.Number || !p[i].TryGetInt32(out int n))
            throw new Nip86Exception($"parameter {i} must be a number");
        return n;
    }

    private static string Pubkey(JsonElement[] p, int i) => Hex(Text(p, i), "pubkey");
    private static string EventId(JsonElement[] p, int i) => Hex(Text(p, i), "event id");

    private static string Hex(string value, string what)
    {
        string lower = value.ToLowerInvariant();
        if (lower.Length != 64 || !lower.All(c => c is (>= '0' and <= '9') or (>= 'a' and <= 'f')))
            throw new Nip86Exception($"'{value}' is not a 32-byte hex {what}");
        return lower;
    }

    // ---- Responses ----

    private static Task FailAsync(HttpContext context, int status, string message)
    {
        context.Response.StatusCode = status;
        return WriteAsync(context, new { result = (object?)null, error = message });
    }

    private static Task WriteAsync(HttpContext context, object payload) =>
        context.Response.WriteAsync(JsonSerializer.Serialize(payload, NostrEvent.JsonOptions));

    /// <summary>A method-level failure, reported in the response body rather than the status.</summary>
    private sealed class Nip86Exception(string message) : Exception(message);
}
