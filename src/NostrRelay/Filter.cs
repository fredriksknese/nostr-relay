using System.Text.Json;

namespace NostrRelay;

/// <summary>A Nostr REQ filter (NIP-01, NIP-45, NIP-50).</summary>
public sealed class Filter
{
    public List<string>? Ids { get; set; }
    public List<string>? Authors { get; set; }
    public List<int>? Kinds { get; set; }
    public long? Since { get; set; }
    public long? Until { get; set; }
    public int? Limit { get; set; }
    public string? Search { get; set; }

    /// <summary>Generic single-letter tag filters, keyed by the tag letter (without '#').</summary>
    public Dictionary<string, List<string>> TagFilters { get; } = new();

    /// <summary>
    /// The tag letter of the first <c>#x</c> attribute seen while parsing. NIP-45 derives the
    /// HyperLogLog offset from it, so the order has to survive the unordered
    /// <see cref="TagFilters"/> dictionary.
    /// </summary>
    public string? FirstTagFilter { get; private set; }

    private static bool IsHex64(string s)
    {
        if (s.Length != 64) return false;
        foreach (char c in s)
            if (c is not (>= '0' and <= '9') and not (>= 'a' and <= 'f'))
                return false;
        return true;
    }

    /// <summary>Parse and validate a filter from JSON. Returns null if malformed.</summary>
    public static Filter? Parse(JsonElement el)
    {
        if (el.ValueKind != JsonValueKind.Object) return null;
        var f = new Filter();

        foreach (JsonProperty prop in el.EnumerateObject())
        {
            switch (prop.Name)
            {
                case "ids":
                    if (!TryStringList(prop.Value, out List<string> ids)) return null;
                    f.Ids = ids.Where(IsHex64).ToList();
                    break;
                case "authors":
                    if (!TryStringList(prop.Value, out List<string> authors)) return null;
                    f.Authors = authors.Where(IsHex64).ToList();
                    break;
                case "kinds":
                    if (prop.Value.ValueKind != JsonValueKind.Array) return null;
                    var kinds = new List<int>();
                    foreach (JsonElement k in prop.Value.EnumerateArray())
                    {
                        if (k.ValueKind != JsonValueKind.Number || !k.TryGetInt32(out int ki)) return null;
                        kinds.Add(ki);
                    }
                    f.Kinds = kinds;
                    break;
                case "since":
                    if (prop.Value.ValueKind != JsonValueKind.Number) return null;
                    f.Since = prop.Value.GetInt64();
                    break;
                case "until":
                    if (prop.Value.ValueKind != JsonValueKind.Number) return null;
                    f.Until = prop.Value.GetInt64();
                    break;
                case "limit":
                    if (prop.Value.ValueKind != JsonValueKind.Number || !prop.Value.TryGetInt32(out int lim) || lim < 0)
                        return null;
                    f.Limit = lim;
                    break;
                case "search":
                    if (prop.Value.ValueKind != JsonValueKind.String) return null;
                    f.Search = prop.Value.GetString();
                    break;
                default:
                    if (prop.Name.Length == 2 && prop.Name[0] == '#')
                    {
                        if (!TryStringList(prop.Value, out List<string> vals)) return null;
                        string letter = prop.Name[1].ToString();
                        f.FirstTagFilter ??= letter;
                        f.TagFilters[letter] = vals;
                    }
                    break;
            }
        }
        return f;
    }

    private static bool TryStringList(JsonElement el, out List<string> result)
    {
        result = new List<string>();
        if (el.ValueKind != JsonValueKind.Array) return false;
        foreach (JsonElement item in el.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.String) return false;
            result.Add(item.GetString()!);
        }
        return true;
    }

    /// <summary>Does an event satisfy this filter? Used for live subscriptions.</summary>
    public bool Matches(NostrEvent e)
    {
        if (Ids is not null && !Ids.Contains(e.Id)) return false;
        if (Authors is not null && !Authors.Contains(e.Pubkey)) return false;
        if (Kinds is not null && !Kinds.Contains(e.Kind)) return false;
        if (Since is not null && e.CreatedAt < Since) return false;
        if (Until is not null && e.CreatedAt > Until) return false;

        foreach ((string name, List<string> values) in TagFilters)
        {
            bool present = e.Tags.Any(t => t.Length >= 2 && t[0] == name && values.Contains(t[1]));
            if (!present) return false;
        }

        if (!string.IsNullOrEmpty(Search) &&
            !e.Content.Contains(Search, StringComparison.OrdinalIgnoreCase))
            return false;

        return true;
    }
}
