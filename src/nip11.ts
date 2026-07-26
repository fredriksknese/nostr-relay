// NIP-11: Relay Information Document.

import type { Config } from "./config.ts";

export const SOFTWARE_URL =
  "https://github.com/fredriksknese/nostr-relay";
export const SOFTWARE_VERSION = "1.0.0";

// NIPs whose relay-side behaviour is implemented here. Client-only NIPs are
// implicitly supported because their events are stored and served like any
// other event.
export const SUPPORTED_NIPS = [
  1, // Basic protocol flow
  2, // Follow list (kind 3, stored as replaceable)
  4, // Encrypted DMs (stored)
  9, // Event deletion
  11, // Relay information document
  12, // Generic tag queries
  13, // Proof of Work (optional enforcement)
  15, // End of stored events notice (EOSE)
  16, // Event treatment (replaceable / ephemeral)
  17, // Private direct messages (stored)
  20, // Command results (OK)
  22, // created_at limits
  23, // Long-form content (stored)
  25, // Reactions (stored)
  28, // Public chat (stored)
  33, // Parameterized replaceable events (addressable)
  40, // Expiration timestamp
  42, // Authentication of clients to relays
  45, // Event counts (COUNT)
  50, // Search capability
  59, // Gift wrap (stored)
  65, // Relay list metadata (stored)
  70, // Protected events
];

export function relayInformation(cfg: Config): Record<string, unknown> {
  return {
    name: cfg.name,
    description: cfg.description,
    banner: cfg.banner || undefined,
    icon: cfg.icon || undefined,
    pubkey: cfg.pubkey || undefined,
    contact: cfg.contact || undefined,
    supported_nips: SUPPORTED_NIPS,
    software: SOFTWARE_URL,
    version: SOFTWARE_VERSION,
    limitation: {
      max_message_length: cfg.maxMessageBytes,
      max_subscriptions: cfg.maxSubscriptions,
      max_filters: cfg.maxFilters,
      max_limit: cfg.maxLimit,
      max_event_tags: 10000,
      max_content_length: cfg.maxContentLength,
      min_pow_difficulty: cfg.minPowDifficulty,
      auth_required: cfg.authRequiredForRead || cfg.authRequiredForWrite,
      payment_required: false,
      restricted_writes: cfg.authRequiredForWrite,
      created_at_lower_limit: cfg.createdAtLowerDelta || undefined,
      created_at_upper_limit: cfg.createdAtUpperDelta || undefined,
    },
  };
}
