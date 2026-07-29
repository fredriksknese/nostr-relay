using System.Numerics;
using System.Security.Cryptography;
using NostrRelay.Secp256k1;

namespace NostrRelay.Tests;

/// <summary>
/// Differential tests for the 4x64-bit field arithmetic behind BIP-340.
///
/// The limb code is where a carry or borrow bug would hide, and such a bug would not
/// necessarily break the BIP-340 vectors — it could stay dormant until some unlucky input made
/// the relay accept a forged signature. So every operation is checked against
/// <see cref="BigInteger"/>, which is obviously correct if slow, over both random values and the
/// boundary cases that actually exercise the carry paths.
/// </summary>
public sealed class FieldTests
{
    private static readonly BigInteger P =
        (BigInteger.One << 256) - (BigInteger.One << 32) - 977;

    [Fact]
    public void AgreesWithBigIntegerOnRandomValues()
    {
        for (int i = 0; i < 3000; i++)
            AssertAllOperations(RandomElement(), RandomElement());
    }

    [Fact]
    public void AgreesWithBigIntegerOnBoundaryValues()
    {
        // The values that actually drive carries, borrows and the conditional final subtraction.
        BigInteger[] interesting =
        [
            0,
            1,
            2,
            P - 1,
            P - 2,
            (P - 1) / 2,
            BigInteger.One << 255,
            (BigInteger.One << 64) - 1,   // limb boundaries
            BigInteger.One << 64,
            (BigInteger.One << 128) - 1,
            BigInteger.One << 128,
            (BigInteger.One << 192) - 1,
            BigInteger.One << 192,
            0x1000003D1,                  // the fold constant itself
            0x1000003D0,
            0x1000003D2,
        ];

        foreach (BigInteger a in interesting)
            foreach (BigInteger b in interesting)
                AssertAllOperations(a, b);
    }

    private static void AssertAllOperations(BigInteger a, BigInteger b)
    {
        Fe fa = ToFe(a);
        Fe fb = ToFe(b);
        string what = $"a={a:X}, b={b:X}";

        Assert.Equal((a + b) % P, From(Fe.Add(fa, fb)));
        Assert.Equal(Mod(a - b), From(Fe.Sub(fa, fb)));
        Assert.Equal(a * b % P, From(Fe.Mul(fa, fb)));
        Assert.Equal(a * a % P, From(Fe.Sqr(fa)));
        Assert.Equal(Mod(-a), From(Fe.Negate(fa)));
        Assert.Equal(a * 2 % P, From(Fe.Times2(fa)));
        Assert.Equal(a * 3 % P, From(Fe.Times3(fa)));
        Assert.Equal(a * 4 % P, From(Fe.Times4(fa)));
        Assert.Equal(a * 8 % P, From(Fe.Times8(fa)));

        Assert.True(fa.IsEven == a.IsEven, what);
        Assert.True(fa.IsZero == a.IsZero, what);
        Assert.True(fa == ToFe(a), what);
        Assert.True((fa == fb) == (a == b), what);

        // Zero has no inverse; Fermat's little theorem yields 0, the conventional answer.
        Assert.Equal(a.IsZero ? 0 : BigInteger.ModPow(a, P - 2, P), From(Fe.Inverse(fa)));
        Assert.Equal(BigInteger.ModPow(a, (P + 1) / 4, P), From(Fe.Sqrt(fa)));
    }

    [Fact]
    public void InverseUndoesMultiplication()
    {
        for (int i = 0; i < 200; i++)
        {
            BigInteger a = RandomElement();
            if (a.IsZero) continue;

            Fe fa = ToFe(a);
            Assert.Equal(BigInteger.One, From(Fe.Mul(fa, Fe.Inverse(fa))));
        }
    }

    [Fact]
    public void SqrtRecognisesResiduesAndNonResidues()
    {
        int residues = 0;
        for (int i = 0; i < 400; i++)
        {
            BigInteger a = RandomElement();
            Fe root = Fe.Sqrt(ToFe(a));

            // Where a root exists, squaring it must return the input.
            if (From(Fe.Sqr(root)) == a)
            {
                residues++;
                Assert.Equal(a, BigInteger.ModPow(From(root), 2, P));
            }
        }

        // About half of random values are quadratic residues. This mostly guards against a
        // Sqrt that degenerated into returning its input or a constant.
        Assert.InRange(residues, 120, 280);
    }

    [Fact]
    public void RejectsValuesAtOrAboveTheFieldSize()
    {
        Assert.False(Fe.TryFromBytes(Bytes(P), out _));
        Assert.False(Fe.TryFromBytes(Bytes(P + 1), out _));
        Assert.False(Fe.TryFromBytes(Bytes((BigInteger.One << 256) - 1), out _));

        Assert.True(Fe.TryFromBytes(Bytes(P - 1), out _));
        Assert.True(Fe.TryFromBytes(Bytes(0), out _));

        // Wrong length is refused rather than silently padded.
        Assert.False(Fe.TryFromBytes(new byte[31], out _));
        Assert.False(Fe.TryFromBytes(new byte[33], out _));
    }

    [Fact]
    public void RoundTripsThroughBytes()
    {
        for (int i = 0; i < 500; i++)
        {
            BigInteger a = RandomElement();
            Assert.Equal(a, From(ToFe(a)));
        }
    }

    // ---- Helpers ----

    private static BigInteger Mod(BigInteger v) => ((v % P) + P) % P;

    private static BigInteger RandomElement() =>
        new BigInteger(RandomNumberGenerator.GetBytes(32), isUnsigned: true, isBigEndian: true) % P;

    private static Fe ToFe(BigInteger value)
    {
        Assert.True(Fe.TryFromBytes(Bytes(value), out Fe fe), $"{value:X} should be a field element");
        return fe;
    }

    private static BigInteger From(Fe value)
    {
        Span<byte> buffer = stackalloc byte[32];
        value.ToBytes32(buffer);
        return new BigInteger(buffer, isUnsigned: true, isBigEndian: true);
    }

    private static byte[] Bytes(BigInteger value)
    {
        var padded = new byte[32];
        byte[] raw = value.ToByteArray(isUnsigned: true, isBigEndian: true);
        if (raw.Length > 32) return raw[^32..]; // only ever for the deliberate out-of-range cases
        raw.CopyTo(padded, 32 - raw.Length);
        return padded;
    }
}
