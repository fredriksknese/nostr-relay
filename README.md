# nostr-relay

A [Nostr](https://github.com/nostr-protocol/nostr) relay backed by SQLite,
written in **C# on .NET 11**, with **no third-party dependencies at all** —
`src/NostrRelay/NostrRelay.csproj` has not a single `PackageReference`. ASP.NET
Core provides the HTTP/WebSocket transport; everything else is either in the box
or in this repository.

That takes two deliberate choices:

- **Storage.** The [sqlite-net](https://github.com/praeclarum/sqlite-net) source
  (`SQLite.cs` + `SQLiteAsync.cs`) is **vendored directly** into
  [`src/NostrRelay/Vendor/SQLiteNet`](src/NostrRelay/Vendor/SQLiteNet) rather
  than referenced as a package, and it runs against the SQLite library the
  operating system already ships (`winsqlite3.dll` on Windows, the system
  `libsqlite3` on Linux/macOS).
- **Cryptography.** BIP-340 schnorr signatures over secp256k1 are implemented
  from scratch in [`src/NostrRelay/Secp256k1`](src/NostrRelay/Secp256k1) —
  prime-field arithmetic, the curve group law, and signing/verification —
  replacing what used to be an `NBitcoin.Secp256k1` reference, at no measurable
  cost in verification speed. See [Cryptography](#cryptography) for how it is
  validated and what it costs.

> Originally prototyped in TypeScript; this repository is the C# port.

## Features

- Full [NIP-01](https://github.com/nostr-protocol/nips/blob/master/01.md)
  relay message flow: `EVENT`, `REQ`, `CLOSE`, `EOSE`, `OK`, `NOTICE`,
  `CLOSED`, `AUTH`, `COUNT`.
- Schnorr signature and event-id verification (BIP-340).
- Replaceable, addressable (parameterized replaceable) and ephemeral event
  semantics.
- Generic single-letter tag indexing and queries.
- Event deletion, requests to vanish, expiration, proof-of-work enforcement,
  authentication, counts, and content search.
- A moderation API: ban or allowlist pubkeys, ban events, restrict kinds,
  block addresses, and edit the relay's own NIP-11 identity at runtime.

## Supported NIPs

| NIP | Title | How it is supported |
|----:|-------|---------------------|
| 01 | Basic protocol flow | Core relay message handling, filters, subscriptions, `EOSE`, `OK` reasons, replaceable / addressable / ephemeral kinds, generic tag queries |
| 02 | Follow list | Stored as a replaceable event (kind 3) |
| 09 | Event deletion | `kind 5` deletes the author's referenced `e`/`a` events and blocks their return |
| 11 | Relay information document | Served on `GET /` with `Accept: application/nostr+json` |
| 13 | Proof of work | Optional minimum difficulty enforcement (`MIN_POW_DIFFICULTY`) |
| 17 | Private direct messages | Stored and served |
| 23 | Long-form content | Stored and served |
| 25 | Reactions | Stored and served |
| 40 | Expiration timestamp | Expired events hidden and periodically purged |
| 42 | Authentication | `AUTH` challenge/response; optional read/write gating |
| 45 | Event counts | `COUNT` message, with a mergeable HyperLogLog sketch for tag filters |
| 50 | Search capability | `search` filter over event content |
| 59 | Gift wrap | Stored and served |
| 62 | Request to vanish | `kind 62` erases the author's earlier events, and private messages addressed to them, and keeps them out |
| 65 | Relay list metadata | Stored and served |
| 67 | EOSE completeness hint | `EOSE` carries `"finish"` or `"more"` so clients need not guess from the limit |
| 70 | Protected events | `["-"]`-tagged events require the author to be authenticated |
| 86 | Relay management API | JSON-RPC over HTTP for moderation and relay settings (`RELAY_ADMINS`) |
| 98 | HTTP Auth | `Authorization: Nostr …` on the management API |

> NIPs that only define client behaviour or event kinds (e.g. reactions,
> long-form, gift wrap) are "supported" in that their events are stored and
> served like any other event; the table notes where the **relay** enforces
> specific behaviour.

### Deliberately not supported

Nothing [deprecated or unrecommended](https://nips.nostr.com/) is advertised in
the NIP-11 `supported_nips` field:

| NIP | Why not |
|----:|---------|
| 04 | Encrypted direct messages, deprecated in favour of NIP-17. Existing `kind 4` events are still stored and served — deprecation is a signal to client authors, not a reason to drop data — but the relay no longer claims the NIP. Operators who want them refused can use NIP-86 `disallowkind`. |
| 28 | Public chat, unrecommended in favour of NIP-29. |
| 12, 16, 20, 33 | No longer separate NIPs; they were folded into NIP-01, which the table above covers. |
| 15, 22 | Reassigned. The behaviour this relay used to claim them for (end of stored events, `created_at` limits) now lives in NIP-01 and the NIP-11 `limitation` block; the numbers themselves now mean Nostr Marketplace (unrecommended) and Comment. |

Two relay-side NIPs are recognised but unimplemented: **NIP-29** (relay-based
groups) and **NIP-77** (negentropy syncing). Both are large enough to be
projects of their own rather than additions, and neither is claimed anywhere.

## Cryptography

[`src/NostrRelay/Secp256k1`](src/NostrRelay/Secp256k1) implements BIP-340 in
three pieces: `Fe.cs` (the prime field mod `p = 2^256 - 2^32 - 977`, as four
64-bit limbs over `UInt128`), `Curve.cs` (the group law in Jacobian coordinates,
with a precomputed table of generator multiples), and `Schnorr.cs` (tagged
hashes, signing, verification).

**Correctness.** Two independent safety nets, both run on every build:

- All 19 official
  [BIP-340 test vectors](https://github.com/bitcoin/bips/blob/master/bip-0340/test-vectors.csv)
  in `SchnorrTests.cs`. The 8 vectors carrying a secret key are checked for
  byte-identical *signatures*, not merely for verifying, and all 11 negative
  cases are covered (point not on the curve, `r` at the field size, `s` at the
  curve order, `sG - eP` infinite, and so on).
- `FieldTests.cs` differentially fuzzes every field operation against
  `BigInteger` over thousands of random values plus the limb and carry
  boundaries. A carry bug in the limb arithmetic would not necessarily break the
  BIP-340 vectors — it could lie dormant until some unlucky input made the relay
  accept a forged signature — so the arithmetic is checked directly.

**Cost.** Verification runs at **0.34 ms**, against `NBitcoin.Secp256k1`'s
0.34 ms on the same machine — parity, roughly 2,900 signatures/sec/core, and it
parallelises freely across connections.

> **Build Release, not Debug.** In a Debug build the same verification takes
> ~7 ms, because this is struct-heavy code whose performance depends on inlining
> that Debug turns off. A packaged dependency would not have shown that, since it
> arrives pre-optimised regardless of how you build. `dotnet run -c Release`.

> **Not constant-time.** The field arithmetic makes no timing guarantees. This is
> fine for the relay, which only ever *verifies*, over data that is public by
> construction — it never holds a secret key. `Schnorr.TrySign` exists for tests
> and tooling; don't put it behind a long-lived production key.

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

Every setting can be given either as a command-line option or as an
environment variable (see [`.env.example`](.env.example)). A command-line
option overrides the environment, which overrides the built-in default.
Common ones:

| Option | Variable | Default | Description |
|--------|----------|---------|-------------|
| `-p, --port` | `PORT` | `7777` | Listen port |
| `--host` | `HOST` | `0.0.0.0` | Listen address |
| `-d, --db-path` | `DB_PATH` | `nostr-relay.db` | SQLite database file |
| `--relay-name` | `RELAY_NAME` | `sqlite-nostr-relay` | NIP-11 name |
| `--min-pow-difficulty` | `MIN_POW_DIFFICULTY` | `0` | Require NIP-13 PoW (0 = off) |
| `--relay-admins` | `RELAY_ADMINS` | *(empty)* | NIP-86 admin pubkeys, comma separated (empty = API off) |
| `--auth-required-for-read` | `AUTH_REQUIRED_FOR_READ` | `false` | Require NIP-42 auth to `REQ`/`COUNT` |
| `--auth-required-for-write` | `AUTH_REQUIRED_FOR_WRITE` | `false` | Require NIP-42 auth to publish |
| `--created-at-upper-delta` | `CREATED_AT_UPPER_DELTA` | `900` | Reject events this many seconds in the future |
| `--max-event-age-seconds` | `MAX_EVENT_AGE_SECONDS` | `0` | Delete stored events older than this (0 = keep forever) |

`--help` lists the full set:

```bash
dotnet run --project src/NostrRelay -- --help
```

Values may be written as `--port 7777` or `--port=7777`. Boolean options are
`true` when given bare, and also accept an explicit value:

```bash
dotnet run --project src/NostrRelay -- \
  --port 8080 --db-path /var/lib/nostr/relay.db \
  --relay-name "my relay" --auth-required-for-write
```

### Management API (NIP-86)

The API is off until at least one admin pubkey is configured:

```bash
dotnet run --project src/NostrRelay -- --relay-admins <hex-pubkey>[,<hex-pubkey>…]
```

It then shares the relay's own URL, told apart from a NIP-11 fetch by the method
and content type: `POST /` with `Content-Type: application/nostr+json+rpc` and a
body of `{"method": "…", "params": […]}`. Every request must carry a
[NIP-98](https://github.com/nostr-protocol/nips/blob/master/98.md) event in an
`Authorization: Nostr <base64-event>` header — including the `payload` tag,
which NIP-86 makes mandatory — signed by an admin key. Anything else gets a 401.

Implemented methods (`supportedmethods` reports exactly this list):

| Group | Methods |
|-------|---------|
| Pubkeys | `banpubkey`, `unbanpubkey`, `listbannedpubkeys`, `allowpubkey`, `unallowpubkey`, `listallowedpubkeys` |
| Events | `banevent`, `allowevent`, `listbannedevents` |
| Kinds | `allowkind`, `disallowkind`, `listallowedkinds` |
| Addresses | `blockip`, `unblockip`, `listblockedips` |
| Relay identity | `changerelayname`, `changerelaydescription`, `changerelayicon` |

The allow lists are empty by default, which means "permit everything"; adding a
single entry turns one into a whitelist. Banning an event also deletes the
stored copy and blocks its return. The role methods (`createrole`, `assignrole`,
…) and `listeventsneedingmoderation` are **not** implemented: they belong with
NIP-43 membership, which this relay does not support.

## Testing

The suite starts a real relay in-process and drives it over a genuine
`ClientWebSocket`, covering the protocol flow, signature rejection, replaceable
/ addressable / ephemeral handling, deletion, requests to vanish, tag queries,
`COUNT` (including the HyperLogLog sketch), `EOSE` hints, search, the NIP-42
auth challenge, and the NIP-86 management API over real HTTP.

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
  Crypto.cs       SHA-256 and hex helpers; the schnorr entry point the relay calls
  Secp256k1/      BIP-340 from scratch: Fe.cs, Curve.cs, Schnorr.cs
  Hll.cs          NIP-45 HyperLogLog sketch over the authors a filter matches
  Auth.cs         NIP-42 challenge/response validation
  Nip11.cs        Relay information document
  Nip86.cs        Relay management API (JSON-RPC over HTTP)
  Nip98.cs        HTTP auth: validating an Authorization: Nostr event
  Management.cs   Moderation lists + runtime relay identity, cached over the Store
  Config.cs       Command-line / environment configuration and --help text
  Vendor/SQLiteNet/  Vendored sqlite-net source (MIT), used for storage
tests/NostrRelay.Tests/
  RelayTests.cs      End-to-end WebSocket tests
  VanishTests.cs     NIP-62 requests to vanish
  ManagementTests.cs NIP-86 / NIP-98 management API over HTTP
  RetentionTests.cs  Storage-level retention purging
  ConfigTests.cs     Command-line and environment parsing
  SchnorrTests.cs    The official BIP-340 test vectors
  FieldTests.cs      Field arithmetic fuzzed against BigInteger
  RelayFixture.cs    Test host + WebSocket client helpers
  Signer.cs          Test key pair / event signer
```

Events are stored in an `events` table with a companion `tags` table for
indexed single-letter tag lookups. A `deletions` table records deleted event
ids and addresses so re-broadcasts are rejected (NIP-09), and a `vanishes`
table does the same per pubkey for NIP-62. Replaceable and addressable events
are collapsed to their newest version on insert. The `moderation` and
`settings` tables back the NIP-86 API.

## Third-party code

The **only** third-party code here is
[sqlite-net](https://github.com/praeclarum/sqlite-net) by Krueger Systems, Inc.,
which is licensed under the MIT License. The original copyright and license
header is retained at the top of each vendored file in
[`src/NostrRelay/Vendor/SQLiteNet`](src/NostrRelay/Vendor/SQLiteNet). The MIT
license applies to that code independently of the license below.

`src/NostrRelay/Secp256k1` is **not** third-party code: it is an original
implementation of BIP-340, which is a public specification. It is covered by the
license below like the rest of the original source.

## License

The original code in this repository is proprietary — **All Rights Reserved**.
See [LICENSE](LICENSE). No permission is granted to use, copy, modify, or
distribute it. (This does not affect the separately-licensed vendored code noted
above.)
