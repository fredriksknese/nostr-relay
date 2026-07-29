using System.Numerics;
using System.Text;

namespace NostrRelay;

/// <summary>
/// NIP-45 HyperLogLog: a 256-register sketch built from the pubkeys of the events a COUNT
/// filter matches. Because every relay derives the same register layout from the filter
/// itself, a client can merge the sketches it gets back — taking the larger value of each
/// register — and end up with a distinct-author count across relays instead of a sum that
/// double-counts everyone.
/// </summary>
public static class Hll
{
    private const int Registers = 256;

    /// <summary>
    /// The register offset for a filter, or null when the filter carries no tag attribute
    /// and so is not eligible for HyperLogLog.
    /// </summary>
    public static int? Offset(Filter f)
    {
        if (f.FirstTagFilter is not string letter) return null;
        if (!f.TagFilters.TryGetValue(letter, out List<string>? values) || values.Count == 0) return null;

        string hex = ToHex32(values[0]);
        // Character 32 of the 64-character hex string, read as base 16, plus 8.
        return Convert.ToInt32(hex[32].ToString(), 16) + 8;
    }

    /// <summary>Build the sketch over the authors of the counted events, hex-encoded.</summary>
    public static string Compute(IEnumerable<string> pubkeys, int offset)
    {
        var registers = new byte[Registers];
        foreach (string pubkey in pubkeys)
        {
            if (!Crypto.TryFromHex(pubkey, 32, out byte[] bytes)) continue;

            int index = bytes[offset];
            int value = LeadingZeroBits(bytes, offset + 1) + 1;
            if (value > registers[index]) registers[index] = (byte)value;
        }
        return Crypto.ToHex(registers);
    }

    /// <summary>Zero bits at the front of <paramref name="bytes"/> from <paramref name="start"/> on.</summary>
    private static int LeadingZeroBits(byte[] bytes, int start)
    {
        int count = 0;
        for (int i = start; i < bytes.Length; i++)
        {
            if (bytes[i] == 0)
            {
                count += 8;
                continue;
            }
            // LeadingZeroCount works on a 32-bit word, so 24 of its zeros are padding.
            count += BitOperations.LeadingZeroCount(bytes[i]) - 24;
            break;
        }
        return count;
    }

    /// <summary>
    /// Reduce the first value of a tag filter to the 64-character hex string the offset is
    /// read from: ids and pubkeys are already in that form, an addressable coordinate
    /// contributes its pubkey, and anything else is hashed.
    /// </summary>
    private static string ToHex32(string value)
    {
        if (IsHex64(value)) return value;

        string[] parts = value.Split(':');
        if (parts.Length >= 2 && IsHex64(parts[1])) return parts[1];

        return Crypto.ToHex(Crypto.Sha256(Encoding.UTF8.GetBytes(value)));
    }

    private static bool IsHex64(string s)
    {
        if (s.Length != 64) return false;
        foreach (char c in s)
            if (c is not (>= '0' and <= '9') and not (>= 'a' and <= 'f'))
                return false;
        return true;
    }
}
