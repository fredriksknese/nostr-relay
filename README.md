# sqlite-nostr-relay

A [Nostr](https://github.com/nostr-protocol/nostr) relay backed by SQLite,
written in TypeScript for Node.js. It has **no native dependencies** — it uses
the built-in [`node:sqlite`](https://nodejs.org/api/sqlite.html) module for
storage and runs `.ts` files directly via Node's built-in type stripping.

## Features

- Full [NIP-01](https://github.com/nostr-protocol/nips/blob/master/01.md)
  relay message flow: `EVENT`, `REQ`, `CLOSE`, `EOSE`, `OK`, `NOTICE`,
  `CLOSED`, `AUTH`, `COUNT`.
- Schnorr signature and event-id verification using
  [`@noble/curves`](https://github.com/paulmillr/noble-curves) (audited, pure JS).
- Replaceable, addressable (parameterized replaceable) and ephemeral event
  semantics.
- Generic single-letter tag indexing and queries.
- Event deletion, expiration, proof-of-work enforcement, authentication,
  counts, and full-text-ish content search.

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

- Node.js **>= 22.5** (developed and tested on Node 24). `node:sqlite` and
  TypeScript type stripping are used, so no build step or native toolchain is
  required.

## Quick start

```bash
npm install
npm start
```

The relay listens on `ws://0.0.0.0:7777` by default. Point any Nostr client at
it, or try it from the command line:

```bash
# Fetch the NIP-11 relay information document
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
npm test        # spawns the relay and drives it over a real WebSocket
npm run typecheck
```

## Architecture

```
src/
  index.ts    HTTP server (NIP-11 + health) and WebSocket upgrade
  relay.ts    Connection state, subscriptions, message routing
  db.ts       SQLite schema and filter → SQL querying
  event.ts    Event model, validation, schnorr verification, kind rules
  filter.ts   Filter parsing and in-memory matching (live subscriptions)
  auth.ts     NIP-42 challenge/response validation
  nip11.ts    Relay information document
  config.ts   Environment configuration
```

Events are stored in an `events` table with a companion `tags` table for
indexed single-letter tag lookups. A `deletions` table records deleted event
ids and addresses so re-broadcasts are rejected (NIP-09). Replaceable and
addressable events are collapsed to their newest version on insert.

## License

[MIT](LICENSE)
