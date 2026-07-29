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
        Management mgmt = await Management.CreateAsync(store, cfg);
        var relay = new Relay(store, cfg, mgmt);

        WebApplication app = builder.Build();
        app.UseWebSockets();

        // Periodically purge expired events (NIP-40) and, when retention is
        // configured, anything older than the retention window.
        var cleanup = new Timer(async _ =>
        {
            try
            {
                long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                await store.PurgeExpiredAsync(now);
                if (cfg.MaxEventAgeSeconds > 0)
                    await store.PurgeOlderThanAsync(now - cfg.MaxEventAgeSeconds);
            }
            catch (Exception ex) { app.Logger.LogError(ex, "cleanup error"); }
        }, null, cfg.CleanupIntervalMs, cfg.CleanupIntervalMs);

        app.Lifetime.ApplicationStopping.Register(() =>
        {
            cleanup.Dispose();
            store.CloseAsync().GetAwaiter().GetResult();
        });

        app.Run(async context =>
        {
            // NIP-86 blocklist. /health stays reachable so a load balancer is never fenced out.
            if (context.Request.Path != "/health" &&
                mgmt.IsIpBlocked(context.Connection.RemoteIpAddress?.ToString()))
            {
                context.Response.StatusCode = StatusCodes.Status403Forbidden;
                return;
            }

            if (context.WebSockets.IsWebSocketRequest)
            {
                using WebSocket ws = await context.WebSockets.AcceptWebSocketAsync();
                await ServeSocketAsync(relay, ws, cfg, context.RequestAborted);
                return;
            }

            // NIP-86 relay management API, which shares the relay's own URL and is told
            // apart from a NIP-11 fetch by its method and content type.
            if (Nip86.Matches(context.Request))
            {
                await Nip86.HandleAsync(context, mgmt);
                return;
            }

            string accept = context.Request.Headers.Accept.ToString();
            if (context.Request.Path == "/" && accept.Contains("application/nostr+json"))
            {
                context.Response.ContentType = "application/nostr+json";
                context.Response.Headers.AccessControlAllowOrigin = "*";
                context.Response.Headers.AccessControlAllowHeaders = "*";
                context.Response.Headers.AccessControlAllowMethods = "GET, POST, OPTIONS";
                await context.Response.WriteAsync(
                    JsonSerializer.Serialize(Nip11.Build(cfg, mgmt), NostrEvent.JsonOptions));
                return;
            }

            if (context.Request.Path == "/health")
            {
                await context.Response.WriteAsync("ok");
                return;
            }

            context.Response.ContentType = "text/plain";
            await context.Response.WriteAsync(
                $"{mgmt.Name}\n\n{mgmt.Description}\n\nConnect a Nostr client to {cfg.RelayUrl}\n");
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
