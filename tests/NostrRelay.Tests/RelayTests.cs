using System.Net.WebSockets;
using System.Text.Json;

namespace NostrRelay.Tests;

public sealed class RelayTests(RelayFixture fixture) : IClassFixture<RelayFixture>
{
    private string Url => fixture.Url;

    [Fact]
    public async Task PublishesAndRetrievesEvent_Nip01()
    {
        var signer = new Signer();
        var ev = signer.Make(1, "hello nostr");

        JsonElement ok = await Client.PublishAsync(Url, ev);
        Assert.Equal(ev.Id, ok[1].GetString());
        Assert.True(ok[2].GetBoolean(), ok[3].GetString());

        var events = await Client.CollectAsync(Url, new { ids = new[] { ev.Id } });
        Assert.Single(events);
        Assert.Equal("hello nostr", events[0].GetProperty("content").GetString());
    }

    [Fact]
    public async Task RejectsBadSignature()
    {
        var signer = new Signer();
        var ev = signer.Make(1, "tampered");
        ev.Content = "changed after signing";

        JsonElement ok = await Client.PublishAsync(Url, ev);
        Assert.False(ok[2].GetBoolean());
    }

    [Fact]
    public async Task ReplaceableKeepsLatest_Nip01()
    {
        var signer = new Signer();
        long t = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        await Client.PublishAsync(Url, signer.Make(0, "v1", createdAt: t));
        await Client.PublishAsync(Url, signer.Make(0, "v2", createdAt: t + 1));

        var events = await Client.CollectAsync(Url, new { kinds = new[] { 0 }, authors = new[] { signer.PublicKey } });
        Assert.Single(events);
        Assert.Equal("v2", events[0].GetProperty("content").GetString());
    }

    [Fact]
    public async Task AddressableKeyedByDTag_Nip01()
    {
        var signer = new Signer();
        long t = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        await Client.PublishAsync(Url, signer.Make(30000, "A", [["d", "x"]], t));
        await Client.PublishAsync(Url, signer.Make(30000, "B", [["d", "y"]], t));
        await Client.PublishAsync(Url, signer.Make(30000, "A2", [["d", "x"]], t + 1));

        var events = await Client.CollectAsync(Url, new { kinds = new[] { 30000 }, authors = new[] { signer.PublicKey } });
        var contents = events.Select(e => e.GetProperty("content").GetString()).OrderBy(s => s).ToArray();
        Assert.Equal(["A2", "B"], contents);
    }

    [Fact]
    public async Task DeletionRemovesEvent_Nip09()
    {
        var signer = new Signer();
        var ev = signer.Make(1, "delete me");
        await Client.PublishAsync(Url, ev);
        await Client.PublishAsync(Url, signer.Make(5, tags: [["e", ev.Id]]));

        var events = await Client.CollectAsync(Url, new { ids = new[] { ev.Id } });
        Assert.Empty(events);
    }

    [Fact]
    public async Task GenericTagQuery_Nip01()
    {
        var signer = new Signer();
        string topic = Guid.NewGuid().ToString("N")[..8];
        var ev = signer.Make(1, "tagged", [["t", topic]]);
        await Client.PublishAsync(Url, ev);

        var events = await Client.CollectAsync(Url, new Dictionary<string, object>
        {
            ["#t"] = new[] { topic },
        });
        Assert.Single(events);
        Assert.Equal(ev.Id, events[0].GetProperty("id").GetString());
    }

    [Fact]
    public async Task CountReturnsMatches_Nip45()
    {
        var signer = new Signer();
        string topic = Guid.NewGuid().ToString("N")[..8];
        for (int i = 0; i < 3; i++)
            await Client.PublishAsync(Url, signer.Make(1, $"n{i}", [["t", topic]]));

        using ClientWebSocket ws = await Client.ConnectAsync(Url);
        await Client.SendAsync(ws, "COUNT", "c1", new Dictionary<string, object> { ["#t"] = new[] { topic } });
        JsonElement m = await Client.WaitForAsync(ws, "COUNT");
        Assert.Equal(3, m[2].GetProperty("count").GetInt32());
    }

    [Fact]
    public async Task SearchMatchesContent_Nip50()
    {
        var signer = new Signer();
        string needle = "zebra" + Guid.NewGuid().ToString("N")[..6];
        var ev = signer.Make(1, $"the {needle} runs");
        await Client.PublishAsync(Url, ev);

        var events = await Client.CollectAsync(Url, new { search = needle });
        Assert.Single(events);
        Assert.Equal(ev.Id, events[0].GetProperty("id").GetString());
    }

    [Fact]
    public async Task EphemeralDeliveredLiveButNotStored_Nip01()
    {
        var signer = new Signer();
        var ev = signer.Make(20001, "ephemeral");

        using ClientWebSocket sub = await Client.ConnectAsync(Url);
        await Client.SendAsync(sub, "REQ", "eph", new { kinds = new[] { 20001 }, authors = new[] { signer.PublicKey } });
        await Client.WaitForAsync(sub, "EOSE");

        await Client.PublishAsync(Url, ev);

        JsonElement live = await Client.WaitForAsync(sub, "EVENT");
        Assert.Equal(ev.Id, live[2].GetProperty("id").GetString());

        var stored = await Client.CollectAsync(Url, new { kinds = new[] { 20001 }, authors = new[] { signer.PublicKey } });
        Assert.Empty(stored);
    }

    [Fact]
    public async Task AuthChallengeSentOnConnect_Nip42()
    {
        using ClientWebSocket ws = await Client.ConnectAsync(Url);
        JsonElement m = await Client.WaitForAsync(ws, "AUTH");
        Assert.False(string.IsNullOrEmpty(m[1].GetString()));
    }

    [Fact]
    public async Task EoseSaysWhenTheStoredBatchIsComplete_Nip67()
    {
        var signer = new Signer();
        string topic = Guid.NewGuid().ToString("N")[..8];
        for (int i = 0; i < 3; i++)
            await Client.PublishAsync(Url, signer.Make(1, $"n{i}", [["t", topic]]));

        var filter = new Dictionary<string, object> { ["#t"] = new[] { topic } };

        // Everything the relay holds fits in the response.
        JsonElement eose = await EoseForAsync(filter);
        Assert.Equal(["finish"], Hints(eose));

        // A limit below the number stored leaves more behind.
        filter["limit"] = 2;
        eose = await EoseForAsync(filter);
        Assert.Equal(["more"], Hints(eose));
    }

    [Fact]
    public async Task CountCarriesMergeableHyperLogLog_Nip45()
    {
        string topic = Guid.NewGuid().ToString("N")[..8];
        foreach (Signer s in new[] { new Signer(), new Signer(), new Signer() })
            await Client.PublishAsync(Url, s.Make(1, "hll", [["t", topic]]));

        using ClientWebSocket ws = await Client.ConnectAsync(Url);
        await Client.SendAsync(ws, "COUNT", "c-hll",
            new Dictionary<string, object> { ["#t"] = new[] { topic } });
        JsonElement m = await Client.WaitForAsync(ws, "COUNT");

        Assert.Equal(3, m[2].GetProperty("count").GetInt32());
        // 256 registers, one byte each.
        string hll = m[2].GetProperty("hll").GetString()!;
        Assert.Equal(512, hll.Length);
        Assert.NotEqual(new string('0', 512), hll);
    }

    [Fact]
    public async Task CountWithoutATagFilterOmitsHyperLogLog_Nip45()
    {
        var signer = new Signer();
        await Client.PublishAsync(Url, signer.Make(1, "no tags here"));

        using ClientWebSocket ws = await Client.ConnectAsync(Url);
        await Client.SendAsync(ws, "COUNT", "c-plain", new { authors = new[] { signer.PublicKey } });
        JsonElement m = await Client.WaitForAsync(ws, "COUNT");

        Assert.Equal(1, m[2].GetProperty("count").GetInt32());
        Assert.False(m[2].TryGetProperty("hll", out _));
    }

    private async Task<JsonElement> EoseForAsync(object filter)
    {
        using ClientWebSocket ws = await Client.ConnectAsync(Url);
        await Client.SendAsync(ws, "REQ", "sub-" + Guid.NewGuid().ToString("N")[..8], filter);
        return await Client.WaitForAsync(ws, "EOSE");
    }

    private static string[] Hints(JsonElement eose) =>
        eose.GetArrayLength() < 3
            ? []
            : eose[2].EnumerateArray().Select(h => h.GetString()!).ToArray();
}
