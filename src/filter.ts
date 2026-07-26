// Nostr REQ filters (NIP-01, NIP-12 generic tag queries, NIP-45, NIP-50 search).

import type { NostrEvent } from "./event.ts";

export interface Filter {
  ids?: string[];
  authors?: string[];
  kinds?: number[];
  since?: number;
  until?: number;
  limit?: number;
  search?: string; // NIP-50
  // Generic single-letter tag filters, e.g. `#e`, `#p`, `#a`, `#t` ...
  [key: `#${string}`]: string[] | undefined;
}

const HEX64 = /^[0-9a-f]{64}$/;

/** Validate and normalise a raw filter object. Returns null if malformed. */
export function parseFilter(raw: unknown): Filter | null {
  if (typeof raw !== "object" || raw === null) return null;
  const obj = raw as Record<string, unknown>;
  const filter: Filter = {};

  if (obj.ids !== undefined) {
    if (!isStringArray(obj.ids)) return null;
    filter.ids = obj.ids.filter((v) => HEX64.test(v));
    // A filter with only invalid ids can never match: keep the (empty) array.
  }
  if (obj.authors !== undefined) {
    if (!isStringArray(obj.authors)) return null;
    filter.authors = obj.authors.filter((v) => HEX64.test(v));
  }
  if (obj.kinds !== undefined) {
    if (!Array.isArray(obj.kinds)) return null;
    if (!obj.kinds.every((k) => typeof k === "number" && Number.isInteger(k))) {
      return null;
    }
    filter.kinds = obj.kinds as number[];
  }
  if (obj.since !== undefined) {
    if (typeof obj.since !== "number") return null;
    filter.since = Math.floor(obj.since);
  }
  if (obj.until !== undefined) {
    if (typeof obj.until !== "number") return null;
    filter.until = Math.floor(obj.until);
  }
  if (obj.limit !== undefined) {
    if (typeof obj.limit !== "number" || obj.limit < 0) return null;
    filter.limit = Math.floor(obj.limit);
  }
  if (obj.search !== undefined) {
    if (typeof obj.search !== "string") return null;
    filter.search = obj.search;
  }

  for (const [key, value] of Object.entries(obj)) {
    if (key.length === 2 && key.startsWith("#")) {
      if (!isStringArray(value)) return null;
      filter[key as `#${string}`] = value;
    }
  }
  return filter;
}

function isStringArray(v: unknown): v is string[] {
  return Array.isArray(v) && v.every((x) => typeof x === "string");
}

/** Does an event satisfy a single filter? Used for live subscriptions. */
export function matchFilter(filter: Filter, e: NostrEvent): boolean {
  if (filter.ids && !filter.ids.includes(e.id)) return false;
  if (filter.authors && !filter.authors.includes(e.pubkey)) return false;
  if (filter.kinds && !filter.kinds.includes(e.kind)) return false;
  if (filter.since !== undefined && e.created_at < filter.since) return false;
  if (filter.until !== undefined && e.created_at > filter.until) return false;

  for (const [key, values] of Object.entries(filter)) {
    if (key.length === 2 && key.startsWith("#") && Array.isArray(values)) {
      const name = key[1];
      const present = e.tags
        .filter((t) => t[0] === name)
        .map((t) => t[1]);
      if (!values.some((v) => present.includes(v))) return false;
    }
  }

  if (filter.search !== undefined && filter.search !== "") {
    if (!e.content.toLowerCase().includes(filter.search.toLowerCase())) {
      return false;
    }
  }
  return true;
}

/** Does an event match at least one filter in the set? */
export function matchAny(filters: Filter[], e: NostrEvent): boolean {
  return filters.some((f) => matchFilter(f, e));
}
