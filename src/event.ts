// Nostr event model, validation and cryptographic verification (NIP-01, NIP-13).

import { schnorr } from "@noble/curves/secp256k1";
import { sha256 } from "@noble/hashes/sha2";
import { bytesToHex } from "@noble/hashes/utils";

export interface NostrEvent {
  id: string;
  pubkey: string;
  created_at: number;
  kind: number;
  tags: string[][];
  content: string;
  sig: string;
}

const HEX64 = /^[0-9a-f]{64}$/;
const HEX128 = /^[0-9a-f]{128}$/;

/** Shape check for an incoming object claiming to be an event. */
export function isValidEventShape(e: unknown): e is NostrEvent {
  if (typeof e !== "object" || e === null) return false;
  const ev = e as Record<string, unknown>;
  if (typeof ev.id !== "string" || !HEX64.test(ev.id)) return false;
  if (typeof ev.pubkey !== "string" || !HEX64.test(ev.pubkey)) return false;
  if (typeof ev.sig !== "string" || !HEX128.test(ev.sig)) return false;
  if (typeof ev.content !== "string") return false;
  if (
    typeof ev.created_at !== "number" ||
    !Number.isInteger(ev.created_at) ||
    ev.created_at < 0
  ) {
    return false;
  }
  if (typeof ev.kind !== "number" || !Number.isInteger(ev.kind) || ev.kind < 0) {
    return false;
  }
  if (!Array.isArray(ev.tags)) return false;
  for (const tag of ev.tags) {
    if (!Array.isArray(tag)) return false;
    for (const item of tag) {
      if (typeof item !== "string") return false;
    }
  }
  return true;
}

/** Compute the canonical event id per NIP-01. */
export function computeId(e: NostrEvent): string {
  const serialized = JSON.stringify([
    0,
    e.pubkey,
    e.created_at,
    e.kind,
    e.tags,
    e.content,
  ]);
  return bytesToHex(sha256(new TextEncoder().encode(serialized)));
}

/** Verify id integrity and schnorr signature. */
export function verifyEvent(e: NostrEvent): boolean {
  if (computeId(e) !== e.id) return false;
  try {
    return schnorr.verify(e.sig, e.id, e.pubkey);
  } catch {
    return false;
  }
}

// ---- Kind classification (NIP-01, NIP-16, NIP-33) ----

export function isEphemeral(kind: number): boolean {
  return kind >= 20000 && kind < 30000;
}

export function isReplaceable(kind: number): boolean {
  return kind === 0 || kind === 3 || (kind >= 10000 && kind < 20000);
}

export function isAddressable(kind: number): boolean {
  // "Parameterized replaceable" events (NIP-33), keyed by their `d` tag.
  return kind >= 30000 && kind < 40000;
}

/** First value of the given single-letter (or any) tag, or undefined. */
export function firstTag(e: NostrEvent, name: string): string | undefined {
  for (const t of e.tags) {
    if (t[0] === name) return t[1] ?? "";
  }
  return undefined;
}

/** The `d` tag value used to address replaceable events (defaults to ""). */
export function dTagValue(e: NostrEvent): string {
  return firstTag(e, "d") ?? "";
}

/** NIP-40 expiration timestamp, if present. */
export function expirationTimestamp(e: NostrEvent): number | null {
  const v = firstTag(e, "expiration");
  if (v === undefined) return null;
  const n = Number(v);
  return Number.isFinite(n) ? n : null;
}

/** NIP-70: an event is "protected" when it carries a `["-"]` tag. */
export function isProtected(e: NostrEvent): boolean {
  return e.tags.some((t) => t[0] === "-");
}

// ---- NIP-13 Proof of Work ----

/** Count leading zero bits of a 64-char hex id. */
export function leadingZeroBits(hex: string): number {
  let count = 0;
  for (const ch of hex) {
    const nibble = parseInt(ch, 16);
    if (nibble === 0) {
      count += 4;
      continue;
    }
    // 32 - clz on a 4-bit value: number of leading zeros in the nibble.
    count += Math.clz32(nibble) - 28;
    break;
  }
  return count;
}

/**
 * Difficulty committed to by a NIP-13 `nonce` tag, if any. The commitment is
 * the third element of the nonce tag; the achieved difficulty must be >= it.
 */
export function committedPow(e: NostrEvent): number | null {
  for (const t of e.tags) {
    if (t[0] === "nonce" && t[2] !== undefined) {
      const n = Number(t[2]);
      if (Number.isFinite(n)) return n;
    }
  }
  return null;
}
