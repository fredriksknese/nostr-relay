# nostr-relay

A [Nostr](https://github.com/nostr-protocol/nostr) relay backed by SQLite,
written in **C# on .NET 11**. It uses ASP.NET Core for the HTTP/WebSocket
transport and the pure-managed `NBitcoin.Secp256k1` library for BIP-340
schnorr signature verification.

Storage is handled by the [sqlite-net](https://github.com/praeclarum/sqlite-net)
source (`SQLite.cs` + `SQLiteAsync.cs`), **vendored directly** into
[`src/NostrRelay/Vendor/SQLiteNet`](src/NostrRelay/Vendor/SQLiteNet) rather than
referenced as a NuGet package. It runs against the SQLite library the operating
system already ships (`winsqlite3.dll` on Windows, the system `libsqlite3` on
Linux/macOS), so there is **no SQLite NuGet dependency** — the only package
reference is `NBitcoin.Secp256k1`.

> Originally prototyped in TypeScript; this repository is the C# port.

## Features

- Full [NIP-01](https://github.com/nostr-protocol/nips/blob/master/01.md)
  relay message flow: `EVENT`, `REQ`, `CLOSE`, `EOSE`, `OK`, `NOTICE`,
  `CLOSED`, `AUTH`, `COUNT`.
- Schnorr signature and event-id verification (BIP-340).
- Replaceable, addressable (parameterized replaceable) and ephemeral event
  semantics.
- Generic single-letter tag indexing and queries.
- Event deletion, expiration, proof-of-work enforcement, authentication,
  counts, and content search.

## Supported NIPs

| NIP | Title | How it is supported |
|----:|-------|---------------------|
| 01 | Basic protocol flow | Core relay message handling, filters, subscriptions |
| 02 | Follow list | Stored as a replaceable event (kind 3) |
| 04 | Encrypted direct messages | Stored and served |
| 09 | Event deletion | `kind 5` deletes the author's referenced `e`/`a` events and blocks their return |
| 11 | Relay information document | Served on `GET /` with `Accept: application/nostr+json` |
| 12 | Generic tag queries | `#e`, `#p`, `#t`, … indexed and queryable |
| 13 | Proof of work | Optional minimum difficulty enforcement (`MIN_POW_DIFFICULTY`) |
| 15 | End of stored events | `EOSE` sent after the stored batch |
| 16 | Event treatment | Replaceable / ephemeral handling |
| 17 | Private direct messages | Stored and served |
| 20 | Command results | `OK` messages with human-readable reasons |
| 22 | `created_at` limits | Configurable past/future bounds |
| 23 | Long-form content | Stored and served |
| 25 | Reactions | Stored and served |
| 28 | Public chat | Stored and served |
| 33 | Parameterized replaceable events | Addressed by `(pubkey, kind, d-tag)` |
| 40 | Expiration timestamp | Expired events hidden and periodically purged |
| 42 | Authentication | `AUTH` challenge/response; optional read/write gating |
| 45 | Event counts | `COUNT` message |
| 50 | Search capability | `search` filter over event content |
| 59 | Gift wrap | Stored and served |
| 65 | Relay list metadata | Stored and served |
| 70 | Protected events | `["-"]`-tagged events require the author to be authenticated |

> NIPs that only define client behaviour or event kinds (e.g. reactions,
> long-form, gift wrap) are "supported" in that their events are stored and
> served like any other event; the table notes where the **relay** enforces
> specific behaviour.

## Requirements

- [.NET SDK 11](https://dotnet.microsoft.com/download) (see [`global.json`](global.json)).
- A system SQLite library: `winsqlite3.dll` (bundled with Windows 10 1607+ and
  Windows 11) or `libsqlite3` (typically present on Linux/macOS). The vendored
  sqlite-net code P/Invokes this via a
  [`DllImportResolver`](src/NostrRelay/NativeSqlite.cs).

## Quick start

```bash
dotnet run --project src/NostrRelay
```

The relay listens on `ws://0.0.0.0:7777` by default. Point any Nostr client at
it, or fetch the NIP-11 document:

```bash
curl -H "Accept: application/nostr+json" http://localhost:7777/
```

### Configuration

All configuration is via environment variables (see [`.env.example`](.env.example)).
Common ones:

| Variable | Default | Description |
|----------|---------|-------------|
| `PORT` | `7777` | Listen port |
| `HOST` | `0.0.0.0` | Listen address |
| `DB_PATH` | `nostr-relay.db` | SQLite database file |
| `RELAY_NAME` | `sqlite-nostr-relay` | NIP-11 name |
| `MIN_POW_DIFFICULTY` | `0` | Require NIP-13 PoW (0 = off) |
| `AUTH_REQUIRED_FOR_READ` | `false` | Require NIP-42 auth to `REQ`/`COUNT` |
| `AUTH_REQUIRED_FOR_WRITE` | `false` | Require NIP-42 auth to publish |
| `CREATED_AT_UPPER_DELTA` | `900` | Reject events this many seconds in the future |

## Testing

```bash
dotnet test
```

The suite starts a real relay in-process and drives it over a genuine
`ClientWebSocket`, covering the protocol flow, signature rejection, replaceable
/ addressable / ephemeral handling, deletion, tag queries, `COUNT`, search and
the NIP-42 auth challenge.

## Project layout

```
src/NostrRelay/
  Program.cs      Entry point: reads config, starts the host
  RelayHost.cs    ASP.NET Core host: NIP-11 endpoint + WebSocket serving loop
  Relay.cs        Connection registry, subscriptions, message routing
  Connection.cs   Per-connection state and serialized sends
  Store.cs        Storage via sqlite-net (SQLiteAsyncConnection) + filter → SQL
  NativeSqlite.cs DllImportResolver mapping "sqlite3" → the OS SQLite library
  NostrEvent.cs   Event model, validation, id serialization, verification
  Filter.cs       Filter parsing and in-memory matching (live subscriptions)
  Crypto.cs       SHA-256 and BIP-340 schnorr verification
  Auth.cs         NIP-42 challenge/response validation
  Nip11.cs        Relay information document
  Config.cs       Environment configuration
  Vendor/SQLiteNet/  Vendored sqlite-net source (MIT), used for storage
tests/NostrRelay.Tests/
  RelayTests.cs   End-to-end WebSocket tests
  RelayFixture.cs Test host + WebSocket client helpers
  Signer.cs       Test key pair / event signer
```

Events are stored in an `events` table with a companion `tags` table for
indexed single-letter tag lookups. A `deletions` table records deleted event
ids and addresses so re-broadcasts are rejected (NIP-09). Replaceable and
addressable events are collapsed to their newest version on insert.

## Third-party code

This repository vendors [sqlite-net](https://github.com/praeclarum/sqlite-net)
by Krueger Systems, Inc., which is licensed under the MIT License. The original
copyright and license header is retained at the top of each vendored file in
[`src/NostrRelay/Vendor/SQLiteNet`](src/NostrRelay/Vendor/SQLiteNet). The MIT
license applies to that code independently of the license below.

## License

The original code in this repository is proprietary — **All Rights Reserved**.
See [LICENSE](LICENSE). No permission is granted to use, copy, modify, or
distribute it. (This does not affect the separately-licensed vendored code noted
above.)
