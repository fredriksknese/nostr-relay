using System.Security.Cryptography;
using NBitcoin.Secp256k1;
using NostrRelay;

namespace NostrRelay.Tests;

/// <summary>A test-only key pair that can produce validly signed Nostr events.</summary>
public sealed class Signer
{
    private readonly ECPrivKey _priv;
    public string PublicKey { get; }

    public Signer()
    {
        ECPrivKey? priv = null;
        while (priv is null)
        {
            byte[] seed = RandomNumberGenerator.GetBytes(32);
            ECPrivKey.TryCreate(seed, Context.Instance, out priv);
        }
        _priv = priv;

        Span<byte> pub = stackalloc byte[32];
        _priv.CreateXOnlyPubKey().WriteToSpan(pub);
        PublicKey = Convert.ToHexStringLower(pub);
    }

    public NostrEvent Make(int kind, string content = "", string[][]? tags = null, long? createdAt = null)
    {
        var e = new NostrEvent
        {
            Pubkey = PublicKey,
            CreatedAt = createdAt ?? DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
            Kind = kind,
            Tags = tags ?? [],
            Content = content,
        };
        e.Id = e.ComputeId();

        byte[] msg = Convert.FromHexString(e.Id);
        SecpSchnorrSignature sig = _priv.SignBIP340(msg);
        Span<byte> sigBytes = stackalloc byte[64];
        sig.WriteToSpan(sigBytes);
        e.Sig = Convert.ToHexStringLower(sigBytes);
        return e;
    }
}
