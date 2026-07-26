// Central runtime configuration, read from environment variables.

function num(name: string, fallback: number): number {
  const v = process.env[name];
  if (v === undefined || v === "") return fallback;
  const n = Number(v);
  return Number.isFinite(n) ? n : fallback;
}

function str(name: string, fallback: string): string {
  const v = process.env[name];
  return v === undefined || v === "" ? fallback : v;
}

function bool(name: string, fallback: boolean): boolean {
  const v = process.env[name];
  if (v === undefined || v === "") return fallback;
  return /^(1|true|yes|on)$/i.test(v);
}

export interface Config {
  host: string;
  port: number;
  dbPath: string;

  // NIP-11 relay information document
  name: string;
  description: string;
  banner: string;
  icon: string;
  pubkey: string;
  contact: string;
  relayUrl: string;

  // Limits (NIP-11 `limitation`, NIP-22)
  maxEventBytes: number;
  maxMessageBytes: number;
  maxSubscriptions: number;
  maxFilters: number;
  maxLimit: number;
  maxContentLength: number;
  createdAtLowerDelta: number; // seconds into the past allowed
  createdAtUpperDelta: number; // seconds into the future allowed

  // NIP-13 Proof of Work
  minPowDifficulty: number;

  // NIP-42 Authentication
  authRequiredForRead: boolean;
  authRequiredForWrite: boolean;

  // NIP-40 expiration cleanup interval (ms)
  cleanupIntervalMs: number;
}

export function loadConfig(): Config {
  const port = num("PORT", 7777);
  const host = str("HOST", "0.0.0.0");
  return {
    host,
    port,
    dbPath: str("DB_PATH", "nostr-relay.db"),

    name: str("RELAY_NAME", "sqlite-nostr-relay"),
    description: str(
      "RELAY_DESCRIPTION",
      "A Nostr relay backed by SQLite.",
    ),
    banner: str("RELAY_BANNER", ""),
    icon: str("RELAY_ICON", ""),
    pubkey: str("RELAY_PUBKEY", ""),
    contact: str("RELAY_CONTACT", ""),
    relayUrl: str("RELAY_URL", `ws://localhost:${port}`),

    maxEventBytes: num("MAX_EVENT_BYTES", 262144),
    maxMessageBytes: num("MAX_MESSAGE_BYTES", 524288),
    maxSubscriptions: num("MAX_SUBSCRIPTIONS", 32),
    maxFilters: num("MAX_FILTERS", 16),
    maxLimit: num("MAX_LIMIT", 5000),
    maxContentLength: num("MAX_CONTENT_LENGTH", 102400),
    createdAtLowerDelta: num("CREATED_AT_LOWER_DELTA", 0), // 0 = no lower bound
    createdAtUpperDelta: num("CREATED_AT_UPPER_DELTA", 900), // 15 min into future

    minPowDifficulty: num("MIN_POW_DIFFICULTY", 0),

    authRequiredForRead: bool("AUTH_REQUIRED_FOR_READ", false),
    authRequiredForWrite: bool("AUTH_REQUIRED_FOR_WRITE", false),

    cleanupIntervalMs: num("CLEANUP_INTERVAL_MS", 60000),
  };
}
