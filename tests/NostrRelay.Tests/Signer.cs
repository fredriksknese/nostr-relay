using System.Security.Cryptography;
using NostrRelay;
using NostrRelay.Secp256k1;

namespace NostrRelay.Tests;

/// <summary>A test-only key pair that can produce validly signed Nostr events.</summary>
public sealed class Signer
{
    private readonly byte[] _secret;
    public string PublicKey { get; }

    public Signer()
    {
        var pubkey = new byte[32];
        do
        {
            _secret = RandomNumberGenerator.GetBytes(32);
        }
        while (!Schnorr.TryGetPublicKey(_secret, pubkey)); // reject the vanishingly rare out-of-range key

        PublicKey = Convert.ToHexStringLower(pubkey);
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

        var sig = new byte[64];
        if (!Schnorr.TrySign(Convert.FromHexString(e.Id), _secret, RandomNumberGenerator.GetBytes(32), sig))
            throw new InvalidOperationException("failed to sign test event");

        e.Sig = Convert.ToHexStringLower(sig);
        return e;
    }
}
