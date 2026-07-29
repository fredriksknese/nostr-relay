using NostrRelay;

if (Config.IsHelpRequested(args))
{
    Console.WriteLine(Config.Usage());
    return 0;
}

Config cfg;
try
{
    cfg = Config.Parse(args);
}
catch (ConfigException ex)
{
    Console.Error.WriteLine($"nostr-relay: {ex.Message}");
    Console.Error.WriteLine("Try 'nostr-relay --help' for the available options.");
    return 1;
}

WebApplication app = await RelayHost.CreateAsync(cfg);

app.Logger.LogInformation("{Name} listening on ws://{Host}:{Port}", cfg.Name, cfg.Host, cfg.Port);
app.Logger.LogInformation(
    "NIP-11 document: curl -H \"Accept: application/nostr+json\" http://{Host}:{Port}/",
    cfg.Host, cfg.Port);

await app.RunAsync();
return 0;
