# CLAUDE.md

This file provides guidance to Claude Code (claude.ai/code) when working with code in this repository.

## Overview

A Nostr relay backed by SQLite, written in C# on .NET 11 (see `global.json` — the pinned SDK is a
preview). ASP.NET Core provides the HTTP/WebSocket transport. `README.md` has the full table of
supported NIPs.

**The relay project has no `PackageReference` at all, and it must stay that way** — that is the
point of both `Vendor/SQLiteNet/` and `Secp256k1/`. Reach for the BCL or write it here; do not add a
package to solve a problem.

The relay advertises nothing deprecated or unrecommended per <https://nips.nostr.com/>, and
`README.md` has a "Deliberately not supported" table explaining each omission — check it before
adding a NIP number to `Nip11.SupportedNips`. Note that several numbers the codebase once used were
either merged into NIP-01 (12, 16, 20, 33) or reassigned to unrelated specs (15, 22), so old
comments citing them are wrong rather than merely dated.

## Commands

There is **no solution file**, so `dotnet` commands need an explicit project path (`dotnet test`
from the repo root fails with MSB1003, despite what README.md says).

```bash
dotnet build src/NostrRelay                      # build the relay
dotnet run   --project src/NostrRelay            # run on ws://0.0.0.0:7777
dotnet run   --project src/NostrRelay -- --help  # list every option + env var + default
dotnet test  tests/NostrRelay.Tests              # full suite

# a single test / a group
dotnet test tests/NostrRelay.Tests --filter "FullyQualifiedName~RejectsBadSignature"
dotnet test tests/NostrRelay.Tests --filter "FullyQualifiedName~ConfigTests"
```

No linter or formatter is configured, and there is no `.editorconfig` — match the surrounding style.

## Architecture

Request flow: `Program.cs` (top-level statements) parses `Config`, then `RelayHost.CreateAsync`
builds the `WebApplication`, opens the `Store`, loads `Management`, constructs the `Relay`, and
starts the NIP-40 purge timer. Every HTTP request lands in one terminal `app.Run` handler that
branches: blocked IP → 403; WebSocket upgrade → `ServeSocketAsync`; `POST` with
`Content-Type: application/nostr+json+rpc` → the NIP-86 management API; `Accept:
application/nostr+json` on `/` → NIP-11 document; `/health` → `"ok"`; otherwise a plain-text banner.
`ServeSocketAsync` reassembles frames into whole text messages and hands each to
`Relay.HandleMessageAsync`, which switches on the message verb (`EVENT`, `REQ`, `COUNT`, `CLOSE`,
`AUTH`).

`RelayHost.CreateAsync(cfg)` is the seam the tests use: `RelayFixture` starts a real host on a free
port with a temp-file database and drives it over a genuine `ClientWebSocket`, so tests exercise the
whole stack rather than mocks.

Key invariants worth knowing before editing:

- **Filter evaluation is implemented twice** and the two must stay in agreement: `Store.BuildQuery`
  translates a filter to SQL for stored events, and `Filter.Matches` evaluates it in memory when
  `Relay.BroadcastAsync` fans a newly accepted event out to live subscriptions. Changing filter
  semantics means changing both.
- **`NostrEvent.Serialize()` is a hand-rolled canonical serializer** for the NIP-01 id computation.
  Its escaping rules are part of the protocol — don't replace it with `JsonSerializer`. All *wire*
  serialization, by contrast, goes through `NostrEvent.JsonOptions`.
- **Expiration (NIP-40) is enforced in two places**: expired events are filtered out at REQ time in
  `Relay.HandleReqAsync`, and physically removed by the timer calling `Store.PurgeExpiredAsync`.
- **Retention (`MAX_EVENT_AGE_SECONDS`, off by default) is purge-only**, unlike expiration: the same
  timer calls `Store.PurgeOlderThanAsync`, but nothing filters at REQ time, so events older than the
  window remain queryable until the next sweep (`CLEANUP_INTERVAL_MS`). It is a storage policy, not
  a protocol rule; the window is advertised in the NIP-11 `retention` field.
- Replaceable/addressable collapsing happens on insert inside `Store.InsertAsync`'s transaction: the
  older row is deleted, so only the newest version is ever stored. Ties break on lexicographically
  smaller id.
- `deletions` is a separate table from `events` so a NIP-09 delete also *blocks* a later
  re-broadcast of the same id/address, not just removes the row. `vanishes` does the same job for
  NIP-62, keyed by pubkey rather than by event: it blocks anything from that author (and any
  `p`-tagged private message to them) with an earlier `created_at`, so a vanish is permanent
  without needing a row per erased event.
- Tag indexing is limited to single ASCII-letter tag names (`Store.RawInsert`), matching the `#x`
  filter syntax parsed in `Filter.Parse`.
- **`Store.QueryAsync` over-fetches one row past the limit.** That extra row is the whole basis of
  the NIP-67 `"more"` / `"finish"` hint on `EOSE`; `Page.HasMore` reports it and the row is trimmed
  before the page is returned. Anything that rewrites the limit handling has to preserve this.
- **NIP-45's HyperLogLog needs the *first* `#x` attribute of the filter**, which an unordered
  `Dictionary` cannot give — hence `Filter.FirstTagFilter`, recorded during parsing. `Hll.Compute`
  runs over an unlimited pubkey projection (`Store.PubkeysAsync`) on purpose: a sketch over a
  truncated result set would not merge correctly with another relay's.
- **NIP-86 state lives in memory and is written through to SQLite**, not read per event. `Management`
  caches the `moderation` and `settings` tables and reloads wholesale after each mutation, so
  `Relay.HandleEventAsync` can check bans without a database round trip. It also owns the relay's
  *mutable* name/description/icon — `Nip11.Build` takes them from `Management`, not `Config`, since
  `changerelayname` and friends have to outlive a restart.
- The management API is disabled unless `RELAY_ADMINS` is set; NIP-86 additionally requires the
  NIP-98 `payload` tag that plain NIP-98 leaves optional (`Nip98.Validate(requirePayload: true)`).

### SQLite layer

`Vendor/SQLiteNet/` is [sqlite-net](https://github.com/praeclarum/sqlite-net) source vendored
verbatim under its own MIT license (~7.4k lines). **Treat it as read-only** — don't reformat,
refactor, or run analyzers over it; keep the license headers intact.

Consequences of that choice that show up in `Store.cs`:

- Queries use **positional `?` placeholders**, not named parameters.
- sqlite-net compiles one statement per call, so `MigrateAsync` runs each schema statement
  separately from the `Schema` array, and `PRAGMA journal_mode` must be read via
  `ExecuteScalarAsync<string>` because it returns a row.
- Results map onto small private row POCOs with `[Column("...")]` attributes rather than onto
  `NostrEvent` directly.
- There is **no SQLite native binary shipped or referenced**. `NativeSqlite.EnsureRegistered()`
  (called first thing in `Store.CreateAsync`) installs a `DllImportResolver` redirecting the
  `"sqlite3"` import to the OS library — `winsqlite3.dll` on Windows, system `libsqlite3` elsewhere.
  Anything that touches SQLite outside `Store.CreateAsync` must register the resolver first.

### Cryptography

`Secp256k1/` is a from-scratch BIP-340 implementation (`Fe` → `Curve` → `Schnorr`), not vendored
code — unlike `Vendor/SQLiteNet/`, it is ours to edit. Four things constrain changes to it:

- **`SchnorrTests.cs` (19 official BIP-340 vectors) and `FieldTests.cs` (differential fuzz against
  `BigInteger`) are the only things standing between a carry bug and silently accepting forged
  events.** Never weaken either. The 8 vectors with a secret key assert byte-identical signatures,
  so any change to nonce derivation or the challenge hash shows up immediately; the fuzz covers the
  limb arithmetic, which the vectors alone would not exercise at its boundaries.
- `Fe` holds **four 64-bit limbs and is always canonical** — every operation returns a value in
  `[0, p)`. Reduction relies on `2^256 ≡ 2^32 + 977 (mod p)`, and the conditional final subtraction
  assumes intermediate values stay below `2p`. A "loosely reduced" optimisation would break that
  invariant everywhere at once.
- **Performance depends on inlining, so Debug is ~20x slower than Release** (7ms vs 0.34ms per
  verification). That is inherent to hand-written struct arithmetic and is not a regression; don't
  benchmark in Debug and conclude something is wrong.
- `Fe` is **not constant-time**, which is sound only because the relay exclusively verifies, over
  public data, and holds no secret key. `Schnorr.TrySign` is for tests and tooling. Giving the relay
  a long-lived signing key (NIP-29 and NIP-43 both want one) invalidates that reasoning and needs a
  deliberate decision, not a quiet addition.

Scalars (mod `n`) stay `BigInteger` on purpose: there are only a handful per signature, so they are
nowhere near the hot path and the clarity is worth more than the speed.

### Configuration

`Config` reads **command line and environment only** — the `appsettings*.json` files configure ASP.NET
logging, nothing relay-specific. Precedence is CLI > environment > built-in default.

Adding a setting means touching four places, and they are easy to desynchronize:

1. the `Config` property (with its default),
2. the `Options[]` table (env name, CLI flag, kind, default *string*, help text) — this drives both
   parsing and the `--help` output,
3. the corresponding line in `Parse`'s object initializer,
4. `.env.example` and the option table in `README.md`.

Boolean options accept a bare flag (`--auth-required-for-write`) or an explicit value, and any option
accepts `--port 7777` or `--port=7777`.

## License

Original code is proprietary, All Rights Reserved (`LICENSE`); the vendored sqlite-net code is MIT
and separately licensed. Keep the third-party section of `README.md` accurate if vendored code
changes.
