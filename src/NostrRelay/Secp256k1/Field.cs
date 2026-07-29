using System.Numerics;

namespace NostrRelay.Secp256k1;

/// <summary>
/// Arithmetic in the secp256k1 prime field, where <c>p = 2^256 - 2^32 - 977</c>.
///
/// Values are plain <see cref="BigInteger"/>s kept canonical — every method takes and returns
/// a value in <c>[0, p)</c>. The one thing worth knowing is <see cref="Reduce"/>: because p sits
/// so close to 2^256, a 512-bit product folds down with a couple of multiply-and-add rounds
/// instead of a general division, which is what makes this fast enough to use per event.
///
/// None of this is constant-time. That is deliberate and safe for the relay, which only ever
/// verifies signatures over data that is public by construction. Do not reach for it to handle
/// a secret key in production; see the note on <see cref="Schnorr.TrySign"/>.
/// </summary>
internal static class Field
{
    /// <summary>p = 2^256 - 2^32 - 977.</summary>
    public static readonly BigInteger P =
        (BigInteger.One << 256) - (BigInteger.One << 32) - 977;

    private static readonly BigInteger Low256 = (BigInteger.One << 256) - 1;

    /// <summary>2^256 mod p, the factor the high half of a product folds down by.</summary>
    private const ulong Fold = 0x1000003D1UL; // 2^32 + 977

    private static readonly BigInteger SqrtExponent = (P + 1) / 4;
    private static readonly BigInteger InverseExponent = P - 2;

    /// <summary>Reduce a non-negative value of up to 512 bits into <c>[0, p)</c>.</summary>
    public static BigInteger Reduce(BigInteger x)
    {
        // Splitting x as hi·2^256 + lo and using 2^256 ≡ 2^32 + 977 (mod p) shrinks the value
        // by ~223 bits per round, so this settles after three or four passes.
        while (x > Low256)
            x = (x & Low256) + (x >> 256) * Fold;

        // x is now below 2^256, and p is within 2^32 + 977 of it, so one subtraction suffices.
        return x >= P ? x - P : x;
    }

    public static BigInteger Mul(BigInteger a, BigInteger b) => Reduce(a * b);

    public static BigInteger Sqr(BigInteger a) => Reduce(a * a);

    public static BigInteger Add(BigInteger a, BigInteger b)
    {
        BigInteger sum = a + b;
        return sum >= P ? sum - P : sum;
    }

    public static BigInteger Sub(BigInteger a, BigInteger b)
    {
        BigInteger diff = a - b;
        return diff.Sign < 0 ? diff + P : diff;
    }

    public static BigInteger Negate(BigInteger a) => a.IsZero ? a : P - a;

    public static BigInteger Times2(BigInteger a) => Add(a, a);
    public static BigInteger Times3(BigInteger a) => Add(Times2(a), a);
    public static BigInteger Times4(BigInteger a) => Times2(Times2(a));
    public static BigInteger Times8(BigInteger a) => Times2(Times4(a));

    /// <summary>Modular inverse by Fermat's little theorem: a^(p-2).</summary>
    public static BigInteger Inverse(BigInteger a) => BigInteger.ModPow(a, InverseExponent, P);

    /// <summary>
    /// A square root of <paramref name="a"/>, if one exists. p ≡ 3 (mod 4), so the candidate is
    /// a^((p+1)/4); the caller has to square it back to find out whether it was a residue.
    /// </summary>
    public static BigInteger Sqrt(BigInteger a) => BigInteger.ModPow(a, SqrtExponent, P);

    // ---- 256-bit conversions ----

    /// <summary>Read a big-endian unsigned integer.</summary>
    public static BigInteger FromBytes(ReadOnlySpan<byte> bytes) =>
        new(bytes, isUnsigned: true, isBigEndian: true);

    /// <summary>Write a value as exactly 32 big-endian bytes, left-padded with zeros.</summary>
    public static void ToBytes32(BigInteger value, Span<byte> destination)
    {
        destination.Clear();
        Span<byte> raw = stackalloc byte[33];
        if (!value.TryWriteBytes(raw, out int written, isUnsigned: true, isBigEndian: true))
            throw new ArgumentOutOfRangeException(nameof(value), "value does not fit in 32 bytes");
        raw[..written].CopyTo(destination[(32 - written)..]);
    }
}
