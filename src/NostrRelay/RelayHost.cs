using System.Net.WebSockets;
using System.Text;
using System.Text.Json;

namespace NostrRelay;

/// <summary>Builds the ASP.NET Core host: NIP-11 HTTP endpoint plus the WebSocket relay.</summary>
public static class RelayHost
{
    public static async Task<WebApplication> CreateAsync(Config cfg)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls($"http://{cfg.Host}:{cfg.Port}");
        builder.Logging.AddSimpleConsole(o => o.SingleLine = true);

        Store store = await Store.CreateAsync(cfg.DbPath);
        var relay = new Relay(store, cfg);

        WebApplication app = builder.Build();
        app.UseWebSockets();

        // NIP-40: periodically purge expired events.
        var cleanup = new Timer(async _ =>
        {
            try { await store.PurgeExpiredAsync(DateTimeOffset.UtcNow.ToUnixTimeSeconds()); }
            catch (Exception ex) { app.Logger.LogError(ex, "cleanup error"); }
        }, null, cfg.CleanupIntervalMs, cfg.CleanupIntervalMs);

        app.Lifetime.ApplicationStopping.Register(() =>
        {
            cleanup.Dispose();
            store.CloseAsync().GetAwaiter().GetResult();
        });

        app.Run(async context =>
        {
            if (context.WebSockets.IsWebSocketRequest)
            {
                using WebSocket ws = await context.WebSockets.AcceptWebSocketAsync();
                await ServeSocketAsync(relay, ws, cfg, context.RequestAborted);
                return;
            }

            string accept = context.Request.Headers.Accept.ToString();
            if (context.Request.Path == "/" && accept.Contains("application/nostr+json"))
            {
                context.Response.ContentType = "application/nostr+json";
                context.Response.Headers.AccessControlAllowOrigin = "*";
                context.Response.Headers.AccessControlAllowHeaders = "*";
                context.Response.Headers.AccessControlAllowMethods = "GET, OPTIONS";
                await context.Response.WriteAsync(
                    JsonSerializer.Serialize(Nip11.Build(cfg), NostrEvent.JsonOptions));
                return;
            }

            if (context.Request.Path == "/health")
            {
                await context.Response.WriteAsync("ok");
                return;
            }

            context.Response.ContentType = "text/plain";
            await context.Response.WriteAsync(
                $"{cfg.Name}\n\n{cfg.Description}\n\nConnect a Nostr client to {cfg.RelayUrl}\n");
        });

        return app;
    }

    private static async Task ServeSocketAsync(Relay relay, WebSocket ws, Config cfg, CancellationToken ct)
    {
        Connection conn = await relay.AddConnectionAsync(ws);
        var buffer = new byte[16 * 1024];
        try
        {
            while (ws.State == WebSocketState.Open && !ct.IsCancellationRequested)
            {
                using var ms = new MemoryStream();
                WebSocketReceiveResult result;
                bool tooLarge = false;
                do
                {
                    result = await ws.ReceiveAsync(buffer, ct);
                    if (result.MessageType == WebSocketMessageType.Close)
                    {
                        await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "bye", ct);
                        return;
                    }
                    if (result.MessageType == WebSocketMessageType.Binary)
                    {
                        await conn.SendAsync(["NOTICE", "invalid: binary frames are not supported"], ct);
                        tooLarge = true; // drain and discard this message
                        continue;
                    }
                    ms.Write(buffer, 0, result.Count);
                    if (ms.Length > cfg.MaxMessageBytes) tooLarge = true;
                } while (!result.EndOfMessage);

                if (tooLarge)
                {
                    await conn.SendAsync(["NOTICE", "message too large"], ct);
                    continue;
                }

                string text = Encoding.UTF8.GetString(ms.GetBuffer(), 0, (int)ms.Length);
                await relay.HandleMessageAsync(conn, text);
            }
        }
        catch (OperationCanceledException) { /* shutting down */ }
        catch (WebSocketException) { /* client dropped */ }
        finally
        {
            relay.RemoveConnection(conn);
        }
    }
}
