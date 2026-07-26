// Core relay: connection state, subscriptions and NIP-01 message handling.

import { randomBytes } from "node:crypto";
import type { WebSocket } from "ws";
import { validateAuth } from "./auth.ts";
import type { Config } from "./config.ts";
import type { Store } from "./db.ts";
import {
  type NostrEvent,
  committedPow,
  isEphemeral,
  isProtected,
  isValidEventShape,
  leadingZeroBits,
  verifyEvent,
} from "./event.ts";
import { type Filter, matchAny, parseFilter } from "./filter.ts";

interface Subscription {
  id: string;
  filters: Filter[];
}

/** Per-connection state. */
export class Connection {
  readonly id: string;
  readonly ws: WebSocket;
  readonly subscriptions = new Map<string, Subscription>();
  readonly challenge: string;
  authedPubkey: string | null = null;

  constructor(ws: WebSocket) {
    this.ws = ws;
    this.id = randomBytes(8).toString("hex");
    this.challenge = randomBytes(16).toString("hex");
  }

  send(msg: unknown[]): void {
    if (this.ws.readyState === this.ws.OPEN) {
      this.ws.send(JSON.stringify(msg));
    }
  }
}

export class Relay {
  private connections = new Set<Connection>();
  private readonly store: Store;
  private readonly cfg: Config;

  constructor(store: Store, cfg: Config) {
    this.store = store;
    this.cfg = cfg;
  }

  addConnection(ws: WebSocket): Connection {
    const conn = new Connection(ws);
    this.connections.add(conn);
    // NIP-42: offer an auth challenge immediately.
    conn.send(["AUTH", conn.challenge]);
    return conn;
  }

  removeConnection(conn: Connection): void {
    this.connections.delete(conn);
  }

  /** Handle one raw text frame from a client. */
  handleMessage(conn: Connection, data: string): void {
    if (data.length > this.cfg.maxMessageBytes) {
      conn.send(["NOTICE", "message too large"]);
      return;
    }
    let msg: unknown;
    try {
      msg = JSON.parse(data);
    } catch {
      conn.send(["NOTICE", "invalid: malformed JSON"]);
      return;
    }
    if (!Array.isArray(msg) || typeof msg[0] !== "string") {
      conn.send(["NOTICE", "invalid: message must be a JSON array"]);
      return;
    }

    switch (msg[0]) {
      case "EVENT":
        this.handleEvent(conn, msg[1]);
        break;
      case "REQ":
        this.handleReq(conn, msg);
        break;
      case "COUNT":
        this.handleCount(conn, msg);
        break;
      case "CLOSE":
        this.handleClose(conn, msg[1]);
        break;
      case "AUTH":
        this.handleAuth(conn, msg[1]);
        break;
      default:
        conn.send(["NOTICE", `invalid: unknown message type ${String(msg[0])}`]);
    }
  }

  // ---- EVENT ----

  private handleEvent(conn: Connection, raw: unknown): void {
    if (!isValidEventShape(raw)) {
      // We may not have an id to reference.
      const id = typeof (raw as { id?: unknown })?.id === "string"
        ? (raw as { id: string }).id
        : "";
      conn.send(["OK", id, false, "invalid: malformed event"]);
      return;
    }
    const e = raw as NostrEvent;

    const now = Math.floor(Date.now() / 1000);

    if (JSON.stringify(e).length > this.cfg.maxEventBytes) {
      return conn.send(["OK", e.id, false, "invalid: event exceeds size limit"]);
    }
    if (e.content.length > this.cfg.maxContentLength) {
      return conn.send(["OK", e.id, false, "invalid: content too long"]);
    }

    // NIP-22 created_at bounds.
    if (
      this.cfg.createdAtUpperDelta > 0 &&
      e.created_at > now + this.cfg.createdAtUpperDelta
    ) {
      return conn.send([
        "OK",
        e.id,
        false,
        "invalid: event created_at is too far in the future",
      ]);
    }
    if (
      this.cfg.createdAtLowerDelta > 0 &&
      e.created_at < now - this.cfg.createdAtLowerDelta
    ) {
      return conn.send([
        "OK",
        e.id,
        false,
        "invalid: event created_at is too far in the past",
      ]);
    }

    if (!verifyEvent(e)) {
      return conn.send(["OK", e.id, false, "invalid: id or signature is wrong"]);
    }

    // NIP-13 proof of work.
    if (this.cfg.minPowDifficulty > 0) {
      const achieved = leadingZeroBits(e.id);
      const committed = committedPow(e);
      if (
        achieved < this.cfg.minPowDifficulty ||
        (committed !== null && achieved < committed)
      ) {
        return conn.send([
          "OK",
          e.id,
          false,
          `pow: difficulty ${achieved} is below required ${this.cfg.minPowDifficulty}`,
        ]);
      }
    }

    // NIP-42 write authentication.
    if (this.cfg.authRequiredForWrite && conn.authedPubkey === null) {
      return conn.send([
        "OK",
        e.id,
        false,
        "auth-required: authentication required to publish",
      ]);
    }

    // NIP-70 protected events: only the author may publish, and only when
    // authenticated as that pubkey.
    if (isProtected(e)) {
      if (conn.authedPubkey === null) {
        return conn.send([
          "OK",
          e.id,
          false,
          "auth-required: this event may only be published by its author",
        ]);
      }
      if (conn.authedPubkey !== e.pubkey) {
        return conn.send([
          "OK",
          e.id,
          false,
          "blocked: only the author may publish this protected event",
        ]);
      }
    }

    // NIP-09 deletion request.
    if (e.kind === 5) {
      try {
        this.store.applyDeletion(e);
      } catch (err) {
        return conn.send(["OK", e.id, false, `error: ${(err as Error).message}`]);
      }
    }

    // NIP-16 ephemeral events are broadcast but never stored.
    if (isEphemeral(e.kind)) {
      this.broadcast(e);
      return conn.send(["OK", e.id, true, ""]);
    }

    try {
      const { stored, reason } = this.store.insert(e);
      if (!stored) {
        // Duplicates are still an OK-true per NIP-01 for idempotency, unless
        // the event was blocked.
        if (reason.startsWith("duplicate")) {
          conn.send(["OK", e.id, true, reason]);
        } else {
          conn.send(["OK", e.id, false, reason]);
        }
        return;
      }
    } catch (err) {
      return conn.send(["OK", e.id, false, `error: ${(err as Error).message}`]);
    }

    conn.send(["OK", e.id, true, ""]);
    this.broadcast(e);
  }

  /** Fan out a newly accepted event to all matching live subscriptions. */
  private broadcast(e: NostrEvent): void {
    for (const conn of this.connections) {
      for (const sub of conn.subscriptions.values()) {
        if (matchAny(sub.filters, e)) {
          conn.send(["EVENT", sub.id, e]);
        }
      }
    }
  }

  // ---- REQ ----

  private handleReq(conn: Connection, msg: unknown[]): void {
    const subId = msg[1];
    if (typeof subId !== "string" || subId.length === 0 || subId.length > 64) {
      return conn.send(["NOTICE", "invalid: bad subscription id"]);
    }

    const rawFilters = msg.slice(2);
    if (rawFilters.length === 0) {
      return conn.send(["CLOSED", subId, "invalid: no filters provided"]);
    }
    if (rawFilters.length > this.cfg.maxFilters) {
      return conn.send(["CLOSED", subId, "invalid: too many filters"]);
    }

    const filters: Filter[] = [];
    for (const rf of rawFilters) {
      const f = parseFilter(rf);
      if (f === null) {
        return conn.send(["CLOSED", subId, "invalid: malformed filter"]);
      }
      filters.push(f);
    }

    // NIP-42 read authentication.
    if (this.cfg.authRequiredForRead && conn.authedPubkey === null) {
      return conn.send([
        "CLOSED",
        subId,
        "auth-required: authentication required to read",
      ]);
    }

    if (
      !conn.subscriptions.has(subId) &&
      conn.subscriptions.size >= this.cfg.maxSubscriptions
    ) {
      return conn.send(["CLOSED", subId, "invalid: subscription limit reached"]);
    }

    // Deliver stored events (newest first), de-duplicated across filters.
    const now = Math.floor(Date.now() / 1000);
    const sent = new Set<string>();
    const collected: NostrEvent[] = [];
    for (const f of filters) {
      for (const e of this.store.query(f, this.cfg.maxLimit)) {
        if (sent.has(e.id)) continue;
        // Hide expired events (NIP-40) without waiting for the purge sweep.
        const exp = e.tags.find((t) => t[0] === "expiration");
        if (exp && Number(exp[1]) <= now) continue;
        sent.add(e.id);
        collected.push(e);
      }
    }
    collected.sort((a, b) => b.created_at - a.created_at || (a.id < b.id ? -1 : 1));
    for (const e of collected) conn.send(["EVENT", subId, e]);

    // NIP-15 end of stored events.
    conn.send(["EOSE", subId]);

    // Register the live subscription.
    conn.subscriptions.set(subId, { id: subId, filters });
  }

  // ---- COUNT (NIP-45) ----

  private handleCount(conn: Connection, msg: unknown[]): void {
    const subId = msg[1];
    if (typeof subId !== "string" || subId.length === 0) {
      return conn.send(["NOTICE", "invalid: bad subscription id"]);
    }
    if (this.cfg.authRequiredForRead && conn.authedPubkey === null) {
      return conn.send([
        "CLOSED",
        subId,
        "auth-required: authentication required to read",
      ]);
    }
    const rawFilters = msg.slice(2);
    let total = 0;
    for (const rf of rawFilters) {
      const f = parseFilter(rf);
      if (f === null) {
        return conn.send(["CLOSED", subId, "invalid: malformed filter"]);
      }
      total += this.store.count(f, this.cfg.maxLimit);
    }
    conn.send(["COUNT", subId, { count: total }]);
  }

  // ---- CLOSE ----

  private handleClose(conn: Connection, subId: unknown): void {
    if (typeof subId === "string") {
      conn.subscriptions.delete(subId);
    }
  }

  // ---- AUTH (NIP-42) ----

  private handleAuth(conn: Connection, raw: unknown): void {
    if (!isValidEventShape(raw)) {
      return conn.send(["OK", "", false, "invalid: malformed auth event"]);
    }
    const e = raw as NostrEvent;
    const now = Math.floor(Date.now() / 1000);
    const result = validateAuth(e, conn.challenge, this.cfg.relayUrl, now);
    if ("error" in result) {
      return conn.send(["OK", e.id, false, result.error]);
    }
    conn.authedPubkey = result.pubkey;
    conn.send(["OK", e.id, true, ""]);
  }
}
