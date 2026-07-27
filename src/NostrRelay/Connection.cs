using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace NostrRelay;

public sealed record Subscription(string Id, List<Filter> Filters);

/// <summary>Per-connection state and serialized WebSocket sends.</summary>
public sealed class Connection : IDisposable
{
    public string Id { get; } = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(8));
    public string Challenge { get; } = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));
    public string? AuthedPubkey { get; set; }
    public ConcurrentDictionary<string, Subscription> Subscriptions { get; } = new();

    private readonly WebSocket _ws;
    private readonly SemaphoreSlim _sendLock = new(1, 1);

    public Connection(WebSocket ws) => _ws = ws;

    public bool IsOpen => _ws.State == WebSocketState.Open;

    /// <summary>Serialize and send a Nostr message array to the client.</summary>
    public async Task SendAsync(object?[] message, CancellationToken ct = default)
    {
        if (_ws.State != WebSocketState.Open) return;
        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(message, NostrEvent.JsonOptions);
        await _sendLock.WaitAsync(ct);
        try
        {
            if (_ws.State == WebSocketState.Open)
                await _ws.SendAsync(bytes, WebSocketMessageType.Text, endOfMessage: true, ct);
        }
        finally
        {
            _sendLock.Release();
        }
    }

    public void Dispose() => _sendLock.Dispose();
}
