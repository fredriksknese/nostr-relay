using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using NostrRelay;

namespace NostrRelay.Tests;

/// <summary>Starts a real relay on a free port for the duration of a test class.</summary>
public sealed class RelayFixture : IAsyncLifetime
{
    private WebApplication _app = null!;
    private string _dbPath = null!;
    public string Url { get; private set; } = null!;

    public async Task InitializeAsync()
    {
        int port = FreePort();
        Url = $"ws://127.0.0.1:{port}";
        _dbPath = Path.Combine(Path.GetTempPath(), $"nostr-test-{Guid.NewGuid():N}.db");

        var cfg = new Config
        {
            Host = "127.0.0.1",
            Port = port,
            DbPath = _dbPath,
            RelayUrl = Url,
        };
        _app = await RelayHost.CreateAsync(cfg);
        await _app.StartAsync();
    }

    public async Task DisposeAsync()
    {
        await _app.StopAsync();
        await _app.DisposeAsync();
        foreach (string f in new[] { _dbPath, _dbPath + "-wal", _dbPath + "-shm" })
        {
            try { if (File.Exists(f)) File.Delete(f); } catch { /* locked */ }
        }
    }

    private static int FreePort()
    {
        var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        int port = ((IPEndPoint)l.LocalEndpoint).Port;
        l.Stop();
        return port;
    }
}

/// <summary>WebSocket client helpers used by the tests.</summary>
public static class Client
{
    private static CancellationToken Timeout(int ms = 5000) =>
        new CancellationTokenSource(ms).Token;

    public static async Task<ClientWebSocket> ConnectAsync(string url)
    {
        var ws = new ClientWebSocket();
        await ws.ConnectAsync(new Uri(url), Timeout());
        return ws;
    }

    public static async Task SendAsync(ClientWebSocket ws, params object?[] message)
    {
        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(message, NostrEvent.JsonOptions);
        await ws.SendAsync(bytes, WebSocketMessageType.Text, true, Timeout());
    }

    public static async Task<JsonElement> ReceiveAsync(ClientWebSocket ws)
    {
        using var ms = new MemoryStream();
        var buf = new byte[16 * 1024];
        WebSocketReceiveResult r;
        CancellationToken ct = Timeout();
        do
        {
            r = await ws.ReceiveAsync(buf, ct);
            ms.Write(buf, 0, r.Count);
        } while (!r.EndOfMessage);
        return JsonDocument.Parse(Encoding.UTF8.GetString(ms.GetBuffer(), 0, (int)ms.Length))
            .RootElement.Clone();
    }

    /// <summary>Read messages until one of the given type arrives, then return it.</summary>
    public static async Task<JsonElement> WaitForAsync(ClientWebSocket ws, string type)
    {
        while (true)
        {
            JsonElement m = await ReceiveAsync(ws);
            if (m[0].GetString() == type) return m;
        }
    }

    /// <summary>Publish an event and return the OK message.</summary>
    public static async Task<JsonElement> PublishAsync(string url, NostrEvent e)
    {
        using ClientWebSocket ws = await ConnectAsync(url);
        await SendAsync(ws, "EVENT", e);
        return await WaitForAsync(ws, "OK");
    }

    /// <summary>Run a REQ and collect all events up to EOSE.</summary>
    public static async Task<List<JsonElement>> CollectAsync(string url, object filter)
    {
        using ClientWebSocket ws = await ConnectAsync(url);
        await SendAsync(ws, "REQ", "sub-" + Guid.NewGuid().ToString("N")[..8], filter);
        var events = new List<JsonElement>();
        while (true)
        {
            JsonElement m = await ReceiveAsync(ws);
            string? type = m[0].GetString();
            if (type == "EVENT") events.Add(m[2].Clone());
            else if (type == "EOSE") break;
        }
        return events;
    }
}
