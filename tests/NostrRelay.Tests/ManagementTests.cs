using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using NostrRelay;

namespace NostrRelay.Tests;

/// <summary>
/// NIP-86 relay management over HTTP, authorized with NIP-98. Runs its own host because the
/// API is only reachable once an admin pubkey is configured, which has to be known up front.
/// </summary>
public sealed class ManagementTests : IAsyncLifetime
{
    private WebApplication _app = null!;
    private string _dbPath = null!;
    private HttpClient _http = null!;
    private Signer _admin = null!;

    private string _httpUrl = null!;
    private string _wsUrl = null!;

    public async Task InitializeAsync()
    {
        _admin = new Signer();

        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();

        _httpUrl = $"http://127.0.0.1:{port}/";
        _wsUrl = $"ws://127.0.0.1:{port}";
        _dbPath = Path.Combine(Path.GetTempPath(), $"nostr-mgmt-{Guid.NewGuid():N}.db");

        _app = await RelayHost.CreateAsync(new Config
        {
            Host = "127.0.0.1",
            Port = port,
            DbPath = _dbPath,
            RelayUrl = _wsUrl,
            RelayAdmins = _admin.PublicKey,
        });
        await _app.StartAsync();
        _http = new HttpClient();
    }

    public async Task DisposeAsync()
    {
        _http.Dispose();
        await _app.StopAsync();
        await _app.DisposeAsync();
        foreach (string f in new[] { _dbPath, _dbPath + "-wal", _dbPath + "-shm" })
        {
            try { if (File.Exists(f)) File.Delete(f); } catch { /* locked */ }
        }
    }

    [Fact]
    public async Task ListsOnlyTheMethodsTheRelayImplements_Nip86()
    {
        JsonElement result = await CallAsync(_admin, "supportedmethods");
        string[] methods = result.EnumerateArray().Select(m => m.GetString()!).ToArray();

        Assert.Contains("banpubkey", methods);
        Assert.Contains("changerelayname", methods);
        // Role management belongs to NIP-43 membership, which this relay does not implement.
        Assert.DoesNotContain("createrole", methods);
    }

    [Fact]
    public async Task BannedPubkeyCanNoLongerPublish_Nip86()
    {
        var offender = new Signer();
        Assert.True((await Client.PublishAsync(_wsUrl, offender.Make(1, "before")))[2].GetBoolean());

        await CallAsync(_admin, "banpubkey", offender.PublicKey, "spam");

        JsonElement ok = await Client.PublishAsync(_wsUrl, offender.Make(1, "after"));
        Assert.False(ok[2].GetBoolean());
        Assert.StartsWith("blocked:", ok[3].GetString());

        JsonElement listed = await CallAsync(_admin, "listbannedpubkeys");
        Assert.Contains(listed.EnumerateArray(), r =>
            r.GetProperty("pubkey").GetString() == offender.PublicKey &&
            r.GetProperty("reason").GetString() == "spam");

        // And unbanning lets them back in.
        await CallAsync(_admin, "unbanpubkey", offender.PublicKey);
        Assert.True((await Client.PublishAsync(_wsUrl, offender.Make(1, "readmitted")))[2].GetBoolean());
    }

    [Fact]
    public async Task BanningAnEventRemovesItAndKeepsItOut_Nip86()
    {
        var author = new Signer();
        NostrEvent ev = author.Make(1, "banned content");
        await Client.PublishAsync(_wsUrl, ev);

        await CallAsync(_admin, "banevent", ev.Id, "abuse");

        Assert.Empty(await Client.CollectAsync(_wsUrl, new { ids = new[] { ev.Id } }));
        Assert.False((await Client.PublishAsync(_wsUrl, ev))[2].GetBoolean());
    }

    [Fact]
    public async Task AllowedKindsBecomeAWhitelistOnceSet_Nip86()
    {
        var author = new Signer();
        await CallAsync(_admin, "allowkind", 1);
        try
        {
            Assert.True((await Client.PublishAsync(_wsUrl, author.Make(1, "permitted")))[2].GetBoolean());

            JsonElement ok = await Client.PublishAsync(_wsUrl, author.Make(30023, "long form", [["d", "x"]]));
            Assert.False(ok[2].GetBoolean());
            Assert.Contains("30023", ok[3].GetString());

            JsonElement kinds = await CallAsync(_admin, "listallowedkinds");
            Assert.Equal([1], kinds.EnumerateArray().Select(k => k.GetInt32()).ToArray());
        }
        finally
        {
            // An empty list means "every kind" again, so the other tests are unaffected.
            await CallAsync(_admin, "disallowkind", 1);
        }
    }

    [Fact]
    public async Task RenamingTheRelayShowsUpInTheNip11Document_Nip86()
    {
        await CallAsync(_admin, "changerelayname", "renamed relay");
        await CallAsync(_admin, "changerelaydescription", "a new description");

        using var request = new HttpRequestMessage(HttpMethod.Get, _httpUrl);
        request.Headers.Add("Accept", "application/nostr+json");
        using HttpResponseMessage response = await _http.SendAsync(request);

        using JsonDocument doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal("renamed relay", doc.RootElement.GetProperty("name").GetString());
        Assert.Equal("a new description", doc.RootElement.GetProperty("description").GetString());
    }

    [Fact]
    public async Task RejectsANonAdminPubkey_Nip98()
    {
        var stranger = new Signer();
        using HttpResponseMessage response = await PostAsync(stranger, "listbannedpubkeys");
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task RejectsAMissingAuthorizationHeader_Nip98()
    {
        using var content = new StringContent("""{"method":"listbannedpubkeys","params":[]}""");
        content.Headers.ContentType = new("application/nostr+json+rpc");
        using HttpResponseMessage response = await _http.PostAsync(_httpUrl, content);
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task RejectsAnAuthorizationEventWhosePayloadHashIsWrong_Nip98()
    {
        byte[] body = Body("listbannedpubkeys");
        // Signed over a different body than the one actually sent.
        string header = AuthHeader(_admin, Body("listallowedpubkeys"));

        using var content = new ByteArrayContent(body);
        content.Headers.ContentType = new("application/nostr+json+rpc");
        using var request = new HttpRequestMessage(HttpMethod.Post, _httpUrl) { Content = content };
        request.Headers.Add("Authorization", header);

        using HttpResponseMessage response = await _http.SendAsync(request);
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task ReportsUnknownMethodsInTheBodyRatherThanTheStatus_Nip86()
    {
        using HttpResponseMessage response = await PostAsync(_admin, "definitelynotamethod");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        using JsonDocument doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Contains("definitelynotamethod", doc.RootElement.GetProperty("error").GetString());
    }

    // ---- Request helpers ----

    /// <summary>Make a management call and return its <c>result</c>, asserting it succeeded.</summary>
    private async Task<JsonElement> CallAsync(Signer signer, string method, params object[] parameters)
    {
        using HttpResponseMessage response = await PostAsync(signer, method, parameters);
        string body = await response.Content.ReadAsStringAsync();
        Assert.True(response.IsSuccessStatusCode, body);

        JsonElement root = JsonDocument.Parse(body).RootElement.Clone();
        Assert.False(root.TryGetProperty("error", out JsonElement err), err.ToString());
        return root.GetProperty("result");
    }

    private async Task<HttpResponseMessage> PostAsync(Signer signer, string method, params object[] parameters)
    {
        byte[] body = Body(method, parameters);
        using var content = new ByteArrayContent(body);
        content.Headers.ContentType = new("application/nostr+json+rpc");

        using var request = new HttpRequestMessage(HttpMethod.Post, _httpUrl) { Content = content };
        request.Headers.Add("Authorization", AuthHeader(signer, body));
        return await _http.SendAsync(request);
    }

    private static byte[] Body(string method, params object[] parameters) =>
        JsonSerializer.SerializeToUtf8Bytes(
            new { method, @params = parameters }, NostrEvent.JsonOptions);

    /// <summary>A NIP-98 event over the request, with the payload tag NIP-86 insists on.</summary>
    private string AuthHeader(Signer signer, byte[] body)
    {
        NostrEvent e = signer.Make(Nip98.HttpAuthKind, "",
        [
            ["u", _httpUrl],
            ["method", "POST"],
            ["payload", Crypto.ToHex(Crypto.Sha256(body))],
        ]);
        return "Nostr " + Convert.ToBase64String(
            JsonSerializer.SerializeToUtf8Bytes(e, NostrEvent.JsonOptions));
    }
}
