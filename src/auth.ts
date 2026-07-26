// NIP-42: authentication of clients to relays.

import { type NostrEvent, firstTag, verifyEvent } from "./event.ts";

const AUTH_KIND = 22242;
const MAX_AUTH_AGE_SECONDS = 600;

/**
 * Validate a kind 22242 authentication event against the challenge we issued.
 * Returns the authenticated pubkey, or an error string.
 */
export function validateAuth(
  e: NostrEvent,
  expectedChallenge: string,
  relayUrl: string,
  now: number,
): { pubkey: string } | { error: string } {
  if (e.kind !== AUTH_KIND) {
    return { error: "invalid: not a kind 22242 auth event" };
  }
  if (!verifyEvent(e)) {
    return { error: "invalid: bad signature on auth event" };
  }
  if (Math.abs(now - e.created_at) > MAX_AUTH_AGE_SECONDS) {
    return { error: "invalid: auth event timestamp out of range" };
  }
  const challenge = firstTag(e, "challenge");
  if (challenge !== expectedChallenge) {
    return { error: "invalid: auth challenge mismatch" };
  }
  const relay = firstTag(e, "relay");
  if (relay === undefined || !relaysMatch(relay, relayUrl)) {
    return { error: "invalid: auth relay mismatch" };
  }
  return { pubkey: e.pubkey };
}

/** Compare relay URLs ignoring trailing slashes and scheme differences. */
function relaysMatch(a: string, b: string): boolean {
  return normaliseRelay(a) === normaliseRelay(b);
}

function normaliseRelay(url: string): string {
  return url
    .trim()
    .replace(/^http/i, "ws") // tolerate http(s) vs ws(s)
    .replace(/\/+$/, "")
    .toLowerCase();
}
