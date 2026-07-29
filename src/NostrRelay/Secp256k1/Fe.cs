using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.CompilerServices;

namespace NostrRelay.Secp256k1;

/// <summary>
/// An element of the secp256k1 prime field, where <c>p = 2^256 - 2^32 - 977</c>.
///
/// Four 64-bit limbs, least significant first, held in a struct so that field arithmetic —
/// which runs a few thousand times per signature — allocates nothing at all. Values are always
/// canonical: every operation returns a result in <c>[0, p)</c>.
///
/// Reduction leans on p sitting just below 2^256: since <c>2^256 ≡ 2^32 + 977 (mod p)</c>, the
/// high half of a 512-bit product folds back down with a multiply-and-add instead of a division.
///
/// None of this is constant-time, which is sound only because the relay exclusively verifies,
/// over data that is public by construction. See <see cref="Schnorr.TrySign"/>.
/// </summary>
internal readonly struct Fe : IEquatable<Fe>
{
    // p, limb by limb.
    private const ulong P0 = 0xFFFFFFFEFFFFFC2FUL;
    private const ulong P1 = 0xFFFFFFFFFFFFFFFFUL;
    private const ulong P2 = 0xFFFFFFFFFFFFFFFFUL;
    private const ulong P3 = 0xFFFFFFFFFFFFFFFFUL;

    /// <summary>2^256 mod p — the factor anything above the low 256 bits folds down by.</summary>
    private const ulong Fold = 0x1000003D1UL; // 2^32 + 977

    private readonly ulong _l0, _l1, _l2, _l3;

    private Fe(ulong l0, ulong l1, ulong l2, ulong l3)
    {
        _l0 = l0;
        _l1 = l1;
        _l2 = l2;
        _l3 = l3;
    }

    public static readonly Fe Zero = new(0, 0, 0, 0);
    public static readonly Fe One = new(1, 0, 0, 0);

    /// <summary>p as a <see cref="BigInteger"/>, for the places that still speak in scalars.</summary>
    public static readonly BigInteger P =
        (BigInteger.One << 256) - (BigInteger.One << 32) - 977;

    public static Fe FromUInt64(ulong value) => new(value, 0, 0, 0);

    public bool IsZero => (_l0 | _l1 | _l2 | _l3) == 0;

    public bool IsEven => (_l0 & 1) == 0;

    // ---- Addition and subtraction ----

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Fe Add(in Fe a, in Fe b)
    {
        UInt128 c = (UInt128)a._l0 + b._l0;
        ulong r0 = (ulong)c; c >>= 64;
        c += (UInt128)a._l1 + b._l1;
        ulong r1 = (ulong)c; c >>= 64;
        c += (UInt128)a._l2 + b._l2;
        ulong r2 = (ulong)c; c >>= 64;
        c += (UInt128)a._l3 + b._l3;
        ulong r3 = (ulong)c;

        // Both inputs are below p, so the sum is below 2p: one subtraction is always enough.
        return CanonicalizeBelow2P(r0, r1, r2, r3, (ulong)(c >> 64));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Fe Sub(in Fe a, in Fe b)
    {
        UInt128 d = (UInt128)a._l0 - b._l0;
        ulong r0 = (ulong)d; ulong borrow = (ulong)(d >> 64) & 1;
        d = (UInt128)a._l1 - b._l1 - borrow;
        ulong r1 = (ulong)d; borrow = (ulong)(d >> 64) & 1;
        d = (UInt128)a._l2 - b._l2 - borrow;
        ulong r2 = (ulong)d; borrow = (ulong)(d >> 64) & 1;
        d = (UInt128)a._l3 - b._l3 - borrow;
        ulong r3 = (ulong)d; borrow = (ulong)(d >> 64) & 1;

        if (borrow != 0) AddP(ref r0, ref r1, ref r2, ref r3);
        return new Fe(r0, r1, r2, r3);
    }

    /// <summary>p itself — not a canonical element, only ever the left operand of a negation.</summary>
    private static readonly Fe Modulus = new(P0, P1, P2, P3);

    // p - a needs no borrow for a in (0, p), and p - 0 would be the non-canonical p.
    public static Fe Negate(in Fe a) => a.IsZero ? Zero : Sub(Modulus, a);

    public static Fe Times2(in Fe a) => Add(a, a);
    public static Fe Times3(in Fe a) => Add(Times2(a), a);
    public static Fe Times4(in Fe a) => Times2(Times2(a));
    public static Fe Times8(in Fe a) => Times2(Times4(a));

    // ---- Multiplication ----

    public static Fe Mul(in Fe a, in Fe b)
    {
        Span<ulong> t = stackalloc ulong[8];
        Multiply256(a, b, t);
        return Reduce512(t);
    }

    public static Fe Sqr(in Fe a) => Mul(a, a);

    /// <summary>Schoolbook 4x4 limb multiply into eight limbs.</summary>
    private static void Multiply256(in Fe a, in Fe b, Span<ulong> t)
    {
        ReadOnlySpan<ulong> av = [a._l0, a._l1, a._l2, a._l3];
        ReadOnlySpan<ulong> bv = [b._l0, b._l1, b._l2, b._l3];

        for (int i = 0; i < 4; i++)
        {
            ulong carry = 0;
            for (int j = 0; j < 4; j++)
            {
                // Cannot overflow: (2^64-1)^2 + 2(2^64-1) is still under 2^128.
                UInt128 acc = ((UInt128)av[i] * bv[j]) + t[i + j] + carry;
                t[i + j] = (ulong)acc;
                carry = (ulong)(acc >> 64);
            }
            t[i + 4] = carry;
        }
    }

    /// <summary>Fold a 512-bit product back into the field.</summary>
    private static Fe Reduce512(ReadOnlySpan<ulong> t)
    {
        // High half times Fold, giving five limbs (the top one under 2^33).
        UInt128 c = (UInt128)t[4] * Fold;
        ulong m0 = (ulong)c; c >>= 64;
        c += (UInt128)t[5] * Fold;
        ulong m1 = (ulong)c; c >>= 64;
        c += (UInt128)t[6] * Fold;
        ulong m2 = (ulong)c; c >>= 64;
        c += (UInt128)t[7] * Fold;
        ulong m3 = (ulong)c;
        ulong m4 = (ulong)(c >> 64);

        // Add the low half back on.
        UInt128 s = (UInt128)t[0] + m0;
        ulong r0 = (ulong)s; s >>= 64;
        s += (UInt128)t[1] + m1;
        ulong r1 = (ulong)s; s >>= 64;
        s += (UInt128)t[2] + m2;
        ulong r2 = (ulong)s; s >>= 64;
        s += (UInt128)t[3] + m3;
        ulong r3 = (ulong)s;
        ulong r4 = m4 + (ulong)(s >> 64);

        // One more fold; r4 is tiny, so r4 * Fold spans at most two limbs.
        UInt128 d = (UInt128)r4 * Fold;
        s = (UInt128)r0 + (ulong)d;
        r0 = (ulong)s; s >>= 64;
        s += (UInt128)r1 + (ulong)(d >> 64);
        r1 = (ulong)s; s >>= 64;
        s += r2;
        r2 = (ulong)s; s >>= 64;
        s += r3;
        r3 = (ulong)s;

        return CanonicalizeBelow2P(r0, r1, r2, r3, (ulong)(s >> 64));
    }

    // ---- Exponentiation ----

    private static readonly byte[] InverseExponent = ExponentBytes(P - 2);
    private static readonly byte[] SqrtExponent = ExponentBytes((P + 1) / 4);

    /// <summary>Modular inverse by Fermat's little theorem: a^(p-2).</summary>
    public static Fe Inverse(in Fe a) => Pow(a, InverseExponent);

    /// <summary>
    /// A candidate square root. p ≡ 3 (mod 4), so it is a^((p+1)/4); the caller squares it back
    /// to find out whether the input was actually a quadratic residue.
    /// </summary>
    public static Fe Sqrt(in Fe a) => Pow(a, SqrtExponent);

    /// <summary>
    /// Square-and-multiply over a fixed public exponent. Deliberately the plain algorithm rather
    /// than a hand-tuned addition chain: it runs once per signature, so the few microseconds it
    /// costs buy an implementation with nothing subtle to get wrong.
    /// </summary>
    private static Fe Pow(in Fe a, byte[] exponentBigEndian)
    {
        Fe result = One;
        foreach (byte b in exponentBigEndian)
        {
            for (int bit = 7; bit >= 0; bit--)
            {
                result = Sqr(result);
                if (((b >> bit) & 1) != 0) result = Mul(result, a);
            }
        }
        return result;
    }

    private static byte[] ExponentBytes(BigInteger value)
    {
        var bytes = new byte[32];
        if (!value.TryWriteBytes(bytes, out int written, isUnsigned: true, isBigEndian: true))
            throw new InvalidOperationException("exponent does not fit in 32 bytes");

        // Right-align, since TryWriteBytes omits leading zeros.
        if (written == 32) return bytes;
        var padded = new byte[32];
        bytes.AsSpan(0, written).CopyTo(padded.AsSpan(32 - written));
        return padded;
    }

    // ---- Conversions ----

    /// <summary>Read a big-endian 32-byte value. False if it is not a valid field element.</summary>
    public static bool TryFromBytes(ReadOnlySpan<byte> bigEndian, out Fe value)
    {
        value = Zero;
        if (bigEndian.Length != 32) return false;

        ulong l3 = BinaryPrimitives.ReadUInt64BigEndian(bigEndian[..8]);
        ulong l2 = BinaryPrimitives.ReadUInt64BigEndian(bigEndian[8..16]);
        ulong l1 = BinaryPrimitives.ReadUInt64BigEndian(bigEndian[16..24]);
        ulong l0 = BinaryPrimitives.ReadUInt64BigEndian(bigEndian[24..32]);

        if (AtLeastP(l0, l1, l2, l3)) return false; // out of range, not merely unreduced

        value = new Fe(l0, l1, l2, l3);
        return true;
    }

    public void ToBytes32(Span<byte> destination)
    {
        BinaryPrimitives.WriteUInt64BigEndian(destination[..8], _l3);
        BinaryPrimitives.WriteUInt64BigEndian(destination[8..16], _l2);
        BinaryPrimitives.WriteUInt64BigEndian(destination[16..24], _l1);
        BinaryPrimitives.WriteUInt64BigEndian(destination[24..32], _l0);
    }

    // ---- Equality ----

    public bool Equals(Fe other) =>
        _l0 == other._l0 && _l1 == other._l1 && _l2 == other._l2 && _l3 == other._l3;

    public override bool Equals(object? obj) => obj is Fe other && Equals(other);

    public override int GetHashCode() => HashCode.Combine(_l0, _l1, _l2, _l3);

    public static bool operator ==(in Fe a, in Fe b) => a.Equals(b);
    public static bool operator !=(in Fe a, in Fe b) => !a.Equals(b);

    // ---- Limb helpers ----

    /// <summary>Bring a value known to be below 2p into <c>[0, p)</c>.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Fe CanonicalizeBelow2P(ulong r0, ulong r1, ulong r2, ulong r3, ulong carry)
    {
        // A carry out of the top limb means the value is at least 2^256, hence above p.
        if (carry != 0 || AtLeastP(r0, r1, r2, r3))
            SubtractP(ref r0, ref r1, ref r2, ref r3);
        return new Fe(r0, r1, r2, r3);
    }

    private static bool AtLeastP(ulong l0, ulong l1, ulong l2, ulong l3)
    {
        if (l3 != P3) return l3 > P3;
        if (l2 != P2) return l2 > P2;
        if (l1 != P1) return l1 > P1;
        return l0 >= P0;
    }

    /// <summary>
    /// Wrapping subtraction of p. When the value carried out of 2^256 this is exactly right:
    /// <c>(2^256 + r) - p</c> wraps to <c>r + (2^256 - p)</c>, which is the fold constant.
    /// </summary>
    private static void SubtractP(ref ulong r0, ref ulong r1, ref ulong r2, ref ulong r3)
    {
        UInt128 d = (UInt128)r0 - P0;
        r0 = (ulong)d; ulong borrow = (ulong)(d >> 64) & 1;
        d = (UInt128)r1 - P1 - borrow;
        r1 = (ulong)d; borrow = (ulong)(d >> 64) & 1;
        d = (UInt128)r2 - P2 - borrow;
        r2 = (ulong)d; borrow = (ulong)(d >> 64) & 1;
        d = (UInt128)r3 - P3 - borrow;
        r3 = (ulong)d;
    }

    private static void AddP(ref ulong r0, ref ulong r1, ref ulong r2, ref ulong r3)
    {
        UInt128 c = (UInt128)r0 + P0;
        r0 = (ulong)c; c >>= 64;
        c += (UInt128)r1 + P1;
        r1 = (ulong)c; c >>= 64;
        c += (UInt128)r2 + P2;
        r2 = (ulong)c; c >>= 64;
        c += (UInt128)r3 + P3;
        r3 = (ulong)c;
    }
}
