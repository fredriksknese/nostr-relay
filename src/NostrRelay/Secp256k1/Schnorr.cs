using System.Numerics;
using System.Security.Cryptography;
using System.Text;

namespace NostrRelay.Secp256k1;

/// <summary>
/// BIP-340 schnorr signatures over secp256k1 — the scheme Nostr uses for event signatures
/// (NIP-01). Public keys and the r component are 32-byte x-only coordinates; signatures are
/// the 64 bytes <c>r ‖ s</c>. Messages may be any length, though Nostr only ever signs a
/// 32-byte event id.
/// </summary>
public static class Schnorr
{
    private static readonly byte[] ChallengeTag = TagHash("BIP0340/challenge");
    private static readonly byte[] AuxTag = TagHash("BIP0340/aux");
    private static readonly byte[] NonceTag = TagHash("BIP0340/nonce");

    /// <summary>
    /// Verify a signature. Every input is untrusted, so malformed lengths, an x coordinate that
    /// is not on the curve, and out-of-range r or s all simply return false.
    /// </summary>
    public static bool Verify(ReadOnlySpan<byte> message, ReadOnlySpan<byte> publicKey, ReadOnlySpan<byte> signature)
    {
        if (publicKey.Length != 32 || signature.Length != 64) return false;

        // TryFromBytes rejects anything at or above the field size, covering both the
        // out-of-range public key and the out-of-range r.
        if (!Fe.TryFromBytes(publicKey, out Fe px)) return false;
        if (Curve.LiftX(px) is not Point p) return false;

        if (!Fe.TryFromBytes(signature[..32], out Fe r)) return false;

        BigInteger s = ToScalar(signature[32..]);
        if (s >= Curve.N) return false;

        BigInteger e = Challenge(signature[..32], publicKey, message);

        // R = s·G - e·P, computed as s·G + (n - e)·P.
        PointJ computed = Curve.Add(
            Curve.MultiplyGenerator(s),
            Curve.Multiply(p, Curve.N - e));

        // Infinity has no x coordinate and no parity, so it fails rather than defaulting to zero.
        if (!Curve.TryToAffine(computed, out Fe rx, out Fe ry)) return false;
        return ry.IsEven && rx == r;
    }

    /// <summary>
    /// Sign a message, writing 64 bytes into <paramref name="signature"/>. False if the secret
    /// key is out of range, or in the negligible case of a zero nonce.
    ///
    /// This runs on <see cref="Field"/>, which is not constant-time, so it is meant for tests
    /// and tooling. The relay itself never signs anything — nothing on its hot path handles a
    /// secret key — and production signing belongs in a client or a signer device.
    /// </summary>
    public static bool TrySign(
        ReadOnlySpan<byte> message, ReadOnlySpan<byte> secretKey, ReadOnlySpan<byte> auxRandom,
        Span<byte> signature)
    {
        if (secretKey.Length != 32 || auxRandom.Length != 32 || signature.Length != 64) return false;

        BigInteger d0 = ToScalar(secretKey);
        if (d0.IsZero || d0 >= Curve.N) return false;

        if (!Curve.TryToAffine(Curve.MultiplyGenerator(d0), out Fe px, out Fe py))
            return false;

        // The x-only public key commits to even y, so a key whose y is odd signs with -d.
        BigInteger d = py.IsEven ? d0 : Curve.N - d0;

        Span<byte> publicKey = stackalloc byte[32];
        px.ToBytes32(publicKey);
        Span<byte> secret = stackalloc byte[32];
        Curve.WriteScalar(d, secret);

        // Mask the key with the auxiliary randomness before deriving the nonce, so a bad RNG
        // degrades to deterministic signing rather than leaking the key.
        byte[] masked = TaggedHash(AuxTag, auxRandom);
        for (int i = 0; i < 32; i++) masked[i] ^= secret[i];

        BigInteger k0 = ToScalar(TaggedHash(NonceTag, masked, publicKey, message)) % Curve.N;
        if (k0.IsZero) return false;

        if (!Curve.TryToAffine(Curve.MultiplyGenerator(k0), out Fe rx, out Fe ry))
            return false;
        BigInteger k = ry.IsEven ? k0 : Curve.N - k0;

        Span<byte> rBytes = stackalloc byte[32];
        rx.ToBytes32(rBytes);

        BigInteger e = Challenge(rBytes, publicKey, message);
        rBytes.CopyTo(signature);
        Curve.WriteScalar((k + (e * d)) % Curve.N, signature[32..]);
        return true;
    }

    /// <summary>Derive the 32-byte x-only public key for a secret key.</summary>
    public static bool TryGetPublicKey(ReadOnlySpan<byte> secretKey, Span<byte> publicKey)
    {
        if (secretKey.Length != 32 || publicKey.Length != 32) return false;

        BigInteger d = ToScalar(secretKey);
        if (d.IsZero || d >= Curve.N) return false;

        if (!Curve.TryToAffine(Curve.MultiplyGenerator(d), out Fe x, out _)) return false;
        x.ToBytes32(publicKey);
        return true;
    }

    private static BigInteger Challenge(
        ReadOnlySpan<byte> r, ReadOnlySpan<byte> publicKey, ReadOnlySpan<byte> message) =>
        ToScalar(TaggedHash(ChallengeTag, r, publicKey, message)) % Curve.N;

    /// <summary>Read a big-endian value as a scalar, which unlike a field element is not range-checked.</summary>
    private static BigInteger ToScalar(ReadOnlySpan<byte> bigEndian) =>
        new(bigEndian, isUnsigned: true, isBigEndian: true);

    // ---- BIP-340 tagged hashing ----

    /// <summary>SHA256(tag), the prefix a tagged hash repeats twice.</summary>
    private static byte[] TagHash(string tag) => SHA256.HashData(Encoding.UTF8.GetBytes(tag));

    private static byte[] TaggedHash(byte[] tag, ReadOnlySpan<byte> data)
    {
        using IncrementalHash sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        sha.AppendData(tag);
        sha.AppendData(tag);
        sha.AppendData(data);
        return sha.GetHashAndReset();
    }

    private static byte[] TaggedHash(byte[] tag, ReadOnlySpan<byte> a, ReadOnlySpan<byte> b, ReadOnlySpan<byte> c)
    {
        using IncrementalHash sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        sha.AppendData(tag);
        sha.AppendData(tag);
        sha.AppendData(a);
        sha.AppendData(b);
        sha.AppendData(c);
        return sha.GetHashAndReset();
    }
}
