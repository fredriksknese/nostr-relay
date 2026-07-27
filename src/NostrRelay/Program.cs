using NostrRelay;

Config cfg = Config.FromEnvironment();
WebApplication app = await RelayHost.CreateAsync(cfg);

app.Logger.LogInformation("{Name} listening on ws://{Host}:{Port}", cfg.Name, cfg.Host, cfg.Port);
app.Logger.LogInformation(
    "NIP-11 document: curl -H \"Accept: application/nostr+json\" http://{Host}:{Port}/",
    cfg.Host, cfg.Port);

await app.RunAsync();
