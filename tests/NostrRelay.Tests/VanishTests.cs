using System.Text.Json;
using NostrRelay;

namespace NostrRelay.Tests;

/// <summary>NIP-62: requests to vanish, over a real relay.</summary>
public sealed class VanishTests(RelayFixture fixture) : IClassFixture<RelayFixture>
{
    private string Url => fixture.Url;

    [Fact]
    public async Task RemovesEverythingTheAuthorWroteBeforeTheRequest_Nip62()
    {
        var signer = new Signer();
        var bystander = new Signer();
        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();

        NostrEvent mine = signer.Make(1, "erase me", createdAt: now - 60);
        NostrEvent theirs = bystander.Make(1, "not mine", createdAt: now - 60);
        await Client.PublishAsync(Url, mine);
        await Client.PublishAsync(Url, theirs);

        JsonElement ok = await Client.PublishAsync(Url, Vanish(signer, Url, now));
        Assert.True(ok[2].GetBoolean(), ok[3].GetString());

        Assert.Empty(await Client.CollectAsync(Url, new { ids = new[] { mine.Id } }));
        Assert.Single(await Client.CollectAsync(Url, new { ids = new[] { theirs.Id } }));
    }

    [Fact]
    public async Task BlocksTheSameEventFromComingBack_Nip62()
    {
        var signer = new Signer();
        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();

        NostrEvent gone = signer.Make(1, "gone for good", createdAt: now - 60);
        await Client.PublishAsync(Url, gone);
        await Client.PublishAsync(Url, Vanish(signer, Url, now));

        JsonElement ok = await Client.PublishAsync(Url, gone);
        Assert.False(ok[2].GetBoolean());
        Assert.StartsWith("blocked:", ok[3].GetString());
        Assert.Empty(await Client.CollectAsync(Url, new { ids = new[] { gone.Id } }));
    }

    [Fact]
    public async Task DropsPrivateMessagesAddressedToTheVanishingPubkey_Nip62()
    {
        var signer = new Signer();
        var sender = new Signer();
        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();

        // A gift wrap somebody else wrote, addressed to the pubkey that is about to vanish.
        NostrEvent wrap = sender.Make(1059, "sealed", [["p", signer.PublicKey]], now - 60);
        await Client.PublishAsync(Url, wrap);
        Assert.Single(await Client.CollectAsync(Url, new { ids = new[] { wrap.Id } }));

        await Client.PublishAsync(Url, Vanish(signer, Url, now));

        Assert.Empty(await Client.CollectAsync(Url, new { ids = new[] { wrap.Id } }));
    }

    [Fact]
    public async Task AcceptsARequestAimedAtEveryRelay_Nip62()
    {
        var signer = new Signer();
        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();

        NostrEvent mine = signer.Make(1, "everywhere", createdAt: now - 60);
        await Client.PublishAsync(Url, mine);

        JsonElement ok = await Client.PublishAsync(Url, Vanish(signer, "ALL_RELAYS", now));
        Assert.True(ok[2].GetBoolean(), ok[3].GetString());
        Assert.Empty(await Client.CollectAsync(Url, new { ids = new[] { mine.Id } }));
    }

    [Fact]
    public async Task IgnoresARequestAimedAtSomeOtherRelay_Nip62()
    {
        var signer = new Signer();
        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();

        NostrEvent mine = signer.Make(1, "keep me", createdAt: now - 60);
        await Client.PublishAsync(Url, mine);

        JsonElement ok = await Client.PublishAsync(Url, Vanish(signer, "wss://somewhere.example", now));
        Assert.False(ok[2].GetBoolean());
        Assert.Single(await Client.CollectAsync(Url, new { ids = new[] { mine.Id } }));
    }

    [Fact]
    public async Task RejectsARequestWithNoRelayTagAtAll_Nip62()
    {
        var signer = new Signer();
        JsonElement ok = await Client.PublishAsync(Url, signer.Make(62, "please"));
        Assert.False(ok[2].GetBoolean());
    }

    private static NostrEvent Vanish(Signer signer, string relay, long createdAt) =>
        signer.Make(62, "delete everything", [["relay", relay]], createdAt);
}
