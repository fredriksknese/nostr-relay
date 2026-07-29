using NostrRelay;

namespace NostrRelay.Tests;

/// <summary>Retention: dropping stored events older than the configured age.</summary>
public sealed class RetentionTests : IAsyncLifetime
{
    private string _dbPath = null!;
    private Store _store = null!;

    public async Task InitializeAsync()
    {
        _dbPath = Path.Combine(Path.GetTempPath(), $"nostr-retention-{Guid.NewGuid():N}.db");
        _store = await Store.CreateAsync(_dbPath);
    }

    public async Task DisposeAsync()
    {
        await _store.CloseAsync();
        foreach (string f in new[] { _dbPath, _dbPath + "-wal", _dbPath + "-shm" })
        {
            try { if (File.Exists(f)) File.Delete(f); } catch { /* locked */ }
        }
    }

    [Fact]
    public async Task PurgeRemovesOnlyEventsBeforeTheCutoff()
    {
        var signer = new Signer();
        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();

        NostrEvent old = signer.Make(1, "old", [["t", "gone"]], now - 7200);
        NostrEvent onCutoff = signer.Make(1, "on-cutoff", createdAt: now - 3600);
        NostrEvent recent = signer.Make(1, "recent", createdAt: now - 60);
        foreach (NostrEvent e in new[] { old, onCutoff, recent })
            Assert.True((await _store.InsertAsync(e)).Stored);

        Assert.Equal(1, await _store.PurgeOlderThanAsync(now - 3600));

        Page remaining = await _store.QueryAsync(new Filter(), 100);
        Assert.Equal(["recent", "on-cutoff"], remaining.Events.Select(e => e.Content).ToArray());

        // Tag rows for the purged event go with it.
        var tagged = new Filter();
        tagged.TagFilters["t"] = ["gone"];
        Assert.Equal(0L, await _store.CountAsync(tagged, 100));
    }

    [Fact]
    public async Task PurgeIsANoOpWhenNothingIsOldEnough()
    {
        var signer = new Signer();
        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        Assert.True((await _store.InsertAsync(signer.Make(1, "fresh", createdAt: now))).Stored);

        Assert.Equal(0, await _store.PurgeOlderThanAsync(now - 86400));
        Assert.Single((await _store.QueryAsync(new Filter(), 100)).Events);
    }
}
