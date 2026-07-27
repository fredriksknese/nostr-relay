using System.Security.Cryptography;
using NBitcoin.Secp256k1;

namespace NostrRelay;

/// <summary>SHA-256 and BIP-340 schnorr verification helpers (NIP-01).</summary>
public static class Crypto
{
    public static byte[] Sha256(ReadOnlySpan<byte> data) =>
        System.Security.Cryptography.SHA256.HashData(data);

    public static string ToHex(ReadOnlySpan<byte> bytes) => Convert.ToHexStringLower(bytes);

    public static bool TryFromHex(string hex, int expectedLen, out byte[] bytes)
    {
        bytes = [];
        if (hex.Length != expectedLen * 2) return false;
        try
        {
            bytes = Convert.FromHexString(hex);
            return true;
        }
        catch (FormatException)
        {
            return false;
        }
    }

    /// <summary>Verify a BIP-340 schnorr signature. All arguments are hex strings.</summary>
    public static bool VerifySignature(string idHex, string pubkeyHex, string sigHex)
    {
        if (!TryFromHex(pubkeyHex, 32, out byte[] pub)) return false;
        if (!TryFromHex(sigHex, 64, out byte[] sig)) return false;
        if (!TryFromHex(idHex, 32, out byte[] msg)) return false;

        if (!ECXOnlyPubKey.TryCreate(pub, Context.Instance, out ECXOnlyPubKey? pubKey) || pubKey is null)
            return false;
        if (!SecpSchnorrSignature.TryCreate(sig, out SecpSchnorrSignature? signature) || signature is null)
            return false;

        return pubKey.SigVerifyBIP340(signature, msg);
    }
}
