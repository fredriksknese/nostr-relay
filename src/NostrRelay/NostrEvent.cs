using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace NostrRelay;

/// <summary>A Nostr event (NIP-01).</summary>
public sealed class NostrEvent
{
    [JsonPropertyName("id")] public string Id { get; set; } = "";
    [JsonPropertyName("pubkey")] public string Pubkey { get; set; } = "";
    [JsonPropertyName("created_at")] public long CreatedAt { get; set; }
    [JsonPropertyName("kind")] public int Kind { get; set; }
    [JsonPropertyName("tags")] public string[][] Tags { get; set; } = [];
    [JsonPropertyName("content")] public string Content { get; set; } = "";
    [JsonPropertyName("sig")] public string Sig { get; set; } = "";

    // ---- Kind classification (NIP-01) ----

    public bool IsEphemeral => Kind >= 20000 && Kind < 30000;
    public bool IsReplaceable => Kind == 0 || Kind == 3 || (Kind >= 10000 && Kind < 20000);
    public bool IsAddressable => Kind >= 30000 && Kind < 40000; // parameterized replaceable

    /// <summary>NIP-62 request to vanish.</summary>
    public bool IsVanishRequest => Kind == 62;

    /// <summary>
    /// Kinds carrying a private message addressed to the <c>p</c>-tagged pubkey: the legacy
    /// NIP-04 direct message, and the NIP-17 seal and gift wrap. NIP-62 asks relays to drop
    /// these along with the vanishing pubkey's own events.
    /// </summary>
    public bool IsDirectMessage => Kind is 4 or 13 or 1059;

    /// <summary>First value of the given tag, or null.</summary>
    public string? FirstTag(string name)
    {
        foreach (string[] t in Tags)
            if (t.Length >= 1 && t[0] == name)
                return t.Length >= 2 ? t[1] : "";
        return null;
    }

    /// <summary>The <c>d</c> tag used to address replaceable events (defaults to "").</summary>
    public string DTag => FirstTag("d") ?? "";

    /// <summary>NIP-40 expiration timestamp, if present and valid.</summary>
    public long? Expiration
    {
        get
        {
            string? v = FirstTag("expiration");
            return v is not null && long.TryParse(v, out long n) ? n : null;
        }
    }

    /// <summary>NIP-70: an event is "protected" when it carries a <c>["-"]</c> tag.</summary>
    public bool IsProtected => Tags.Any(t => t.Length >= 1 && t[0] == "-");

    /// <summary>Difficulty committed to by a NIP-13 <c>nonce</c> tag, if any.</summary>
    public int? CommittedPow
    {
        get
        {
            foreach (string[] t in Tags)
                if (t.Length >= 3 && t[0] == "nonce" && int.TryParse(t[2], out int n))
                    return n;
            return null;
        }
    }

    // ---- Validation & verification ----

    private static bool IsHex(string s, int len)
    {
        if (s.Length != len) return false;
        foreach (char c in s)
            if (c is not (>= '0' and <= '9') and not (>= 'a' and <= 'f'))
                return false;
        return true;
    }

    /// <summary>Basic shape validation for an incoming event.</summary>
    public bool HasValidShape()
    {
        if (!IsHex(Id, 64) || !IsHex(Pubkey, 64) || !IsHex(Sig, 128)) return false;
        if (CreatedAt < 0 || Kind < 0) return false;
        if (Content is null || Tags is null) return false;
        foreach (string[] t in Tags)
            if (t is null)
                return false;
        return true;
    }

    /// <summary>Canonical serialization used to compute the event id (NIP-01).</summary>
    public string Serialize()
    {
        var sb = new StringBuilder();
        sb.Append("[0,");
        AppendJsonString(sb, Pubkey);
        sb.Append(',').Append(CreatedAt).Append(',').Append(Kind).Append(',');
        sb.Append('[');
        for (int i = 0; i < Tags.Length; i++)
        {
            if (i > 0) sb.Append(',');
            sb.Append('[');
            for (int j = 0; j < Tags[i].Length; j++)
            {
                if (j > 0) sb.Append(',');
                AppendJsonString(sb, Tags[i][j]);
            }
            sb.Append(']');
        }
        sb.Append("],");
        AppendJsonString(sb, Content);
        sb.Append(']');
        return sb.ToString();
    }

    /// <summary>Compute the canonical event id.</summary>
    public string ComputeId()
    {
        byte[] hash = Crypto.Sha256(Encoding.UTF8.GetBytes(Serialize()));
        return Crypto.ToHex(hash);
    }

    /// <summary>Verify id integrity and schnorr signature.</summary>
    public bool Verify() => ComputeId() == Id && Crypto.VerifySignature(Id, Pubkey, Sig);

    /// <summary>Escape a string exactly as required by the NIP-01 id serialization.</summary>
    private static void AppendJsonString(StringBuilder sb, string s)
    {
        sb.Append('"');
        foreach (char c in s)
        {
            switch (c)
            {
                case '"': sb.Append("\\\""); break;
                case '\\': sb.Append("\\\\"); break;
                case '\n': sb.Append("\\n"); break;
                case '\r': sb.Append("\\r"); break;
                case '\t': sb.Append("\\t"); break;
                case '\b': sb.Append("\\b"); break;
                case '\f': sb.Append("\\f"); break;
                default:
                    if (c < 0x20)
                        sb.Append("\\u").Append(((int)c).ToString("x4"));
                    else
                        sb.Append(c);
                    break;
            }
        }
        sb.Append('"');
    }

    public static readonly JsonSerializerOptions JsonOptions = new()
    {
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };
}
