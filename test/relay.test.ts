// End-to-end tests: spawn the relay and drive it over a real WebSocket.

import assert from "node:assert/strict";
import { spawn, type ChildProcess } from "node:child_process";
import { randomBytes } from "node:crypto";
import { existsSync, rmSync } from "node:fs";
import { after, before, test } from "node:test";
import { schnorr } from "@noble/curves/secp256k1";
import { sha256 } from "@noble/hashes/sha2";
import { bytesToHex } from "@noble/hashes/utils";

const PORT = 7799;
const URL = `ws://127.0.0.1:${PORT}`;
const DB = "test-relay.db";

let server: ChildProcess;

function makeEvent(
  sk: Uint8Array,
  fields: {
    kind: number;
    content?: string;
    tags?: string[][];
    created_at?: number;
  },
) {
  const pubkey = bytesToHex(schnorr.getPublicKey(sk));
  const created_at = fields.created_at ?? Math.floor(Date.now() / 1000);
  const tags = fields.tags ?? [];
  const content = fields.content ?? "";
  const serialized = JSON.stringify([0, pubkey, created_at, fields.kind, tags, content]);
  const id = bytesToHex(sha256(new TextEncoder().encode(serialized)));
  const sig = bytesToHex(schnorr.sign(id, sk));
  return { id, pubkey, created_at, kind: fields.kind, tags, content, sig };
}

/** Connect, run a request/response exchange, collecting messages until `done`. */
function session<T>(
  run: (send: (m: unknown[]) => void, done: (v: T) => void) => (msg: unknown[]) => void,
): Promise<T> {
  return new Promise((resolve, reject) => {
    const ws = new WebSocket(URL);
    const timer = setTimeout(() => {
      ws.close();
      reject(new Error("session timed out"));
    }, 5000);
    let onMessage: (msg: unknown[]) => void = () => {};
    const done = (v: T) => {
      clearTimeout(timer);
      ws.close();
      resolve(v);
    };
    const send = (m: unknown[]) => ws.send(JSON.stringify(m));
    ws.addEventListener("open", () => {
      onMessage = run(send, done);
    });
    ws.addEventListener("message", (ev) => {
      onMessage(JSON.parse(ev.data as string));
    });
    ws.addEventListener("error", () => {
      clearTimeout(timer);
      reject(new Error("websocket error"));
    });
  });
}

before(async () => {
  for (const f of [DB, `${DB}-wal`, `${DB}-shm`]) if (existsSync(f)) rmSync(f);
  server = spawn(process.execPath, ["src/index.ts"], {
    env: { ...process.env, PORT: String(PORT), DB_PATH: DB, RELAY_URL: URL },
    stdio: "ignore",
  });
  // Wait for the port to accept connections.
  for (let i = 0; i < 50; i++) {
    try {
      await session((_send, done) => {
        done(true);
        return () => {};
      });
      return;
    } catch {
      await new Promise((r) => setTimeout(r, 200));
    }
  }
  throw new Error("relay did not start");
});

after(async () => {
  await new Promise<void>((resolve) => {
    server.once("exit", () => resolve());
    server.kill();
    setTimeout(resolve, 3000);
  });
  for (const f of [DB, `${DB}-wal`, `${DB}-shm`]) {
    try {
      if (existsSync(f)) rmSync(f);
    } catch {
      // File may still be locked briefly on Windows; ignore.
    }
  }
});

test("publishes and retrieves an event (NIP-01)", async () => {
  const sk = schnorr.utils.randomPrivateKey();
  const ev = makeEvent(sk, { kind: 1, content: "hello nostr" });

  const ok = await session<unknown[]>((send, done) => {
    send(["EVENT", ev]);
    return (msg) => {
      if (msg[0] === "OK") done(msg);
    };
  });
  assert.equal(ok[1], ev.id);
  assert.equal(ok[2], true, `event rejected: ${ok[3]}`);

  const received = await session<Record<string, unknown>>((send, done) => {
    const sub = randomBytes(4).toString("hex");
    send(["REQ", sub, { ids: [ev.id] }]);
    return (msg) => {
      if (msg[0] === "EVENT") done(msg[2] as Record<string, unknown>);
      if (msg[0] === "EOSE") done({} as Record<string, unknown>);
    };
  });
  assert.equal(received.id, ev.id);
  assert.equal(received.content, "hello nostr");
});

test("rejects an event with a bad signature", async () => {
  const sk = schnorr.utils.randomPrivateKey();
  const ev = makeEvent(sk, { kind: 1, content: "tampered" });
  ev.content = "changed after signing";

  const ok = await session<unknown[]>((send, done) => {
    send(["EVENT", ev]);
    return (msg) => {
      if (msg[0] === "OK") done(msg);
    };
  });
  assert.equal(ok[2], false);
});

test("replaceable events keep only the latest (NIP-01/16)", async () => {
  const sk = schnorr.utils.randomPrivateKey();
  const t = Math.floor(Date.now() / 1000);
  const older = makeEvent(sk, { kind: 0, content: "v1", created_at: t });
  const newer = makeEvent(sk, { kind: 0, content: "v2", created_at: t + 1 });

  await publish(older);
  await publish(newer);

  const events = await collect({ kinds: [0], authors: [older.pubkey] });
  assert.equal(events.length, 1);
  assert.equal((events[0] as Record<string, unknown>).content, "v2");
});

test("addressable events are keyed by d tag (NIP-33)", async () => {
  const sk = schnorr.utils.randomPrivateKey();
  const t = Math.floor(Date.now() / 1000);
  const a = makeEvent(sk, { kind: 30000, content: "A", tags: [["d", "x"]], created_at: t });
  const b = makeEvent(sk, { kind: 30000, content: "B", tags: [["d", "y"]], created_at: t });
  const a2 = makeEvent(sk, { kind: 30000, content: "A2", tags: [["d", "x"]], created_at: t + 1 });

  await publish(a);
  await publish(b);
  await publish(a2);

  const events = await collect({ kinds: [30000], authors: [a.pubkey] });
  const contents = events.map((e) => (e as Record<string, unknown>).content).sort();
  assert.deepEqual(contents, ["A2", "B"]);
});

test("deletion request removes an event (NIP-09)", async () => {
  const sk = schnorr.utils.randomPrivateKey();
  const ev = makeEvent(sk, { kind: 1, content: "delete me" });
  await publish(ev);

  const del = makeEvent(sk, { kind: 5, tags: [["e", ev.id]] });
  await publish(del);

  const events = await collect({ ids: [ev.id] });
  assert.equal(events.length, 0);
});

test("generic tag queries work (NIP-12)", async () => {
  const sk = schnorr.utils.randomPrivateKey();
  const topic = randomBytes(4).toString("hex");
  const ev = makeEvent(sk, { kind: 1, content: "tagged", tags: [["t", topic]] });
  await publish(ev);

  const events = await collect({ ["#t"]: [topic] });
  assert.equal(events.length, 1);
  assert.equal((events[0] as Record<string, unknown>).id, ev.id);
});

test("COUNT returns the number of matching events (NIP-45)", async () => {
  const sk = schnorr.utils.randomPrivateKey();
  const topic = randomBytes(4).toString("hex");
  for (let i = 0; i < 3; i++) {
    await publish(makeEvent(sk, { kind: 1, content: `n${i}`, tags: [["t", topic]] }));
  }
  const n = await session<number>((send, done) => {
    send(["COUNT", "c1", { ["#t"]: [topic] }]);
    return (msg) => {
      if (msg[0] === "COUNT") done((msg[2] as { count: number }).count);
    };
  });
  assert.equal(n, 3);
});

test("search matches event content (NIP-50)", async () => {
  const sk = schnorr.utils.randomPrivateKey();
  const needle = "zebra" + randomBytes(3).toString("hex");
  const ev = makeEvent(sk, { kind: 1, content: `the ${needle} runs` });
  await publish(ev);

  const events = await collect({ search: needle });
  assert.equal(events.length, 1);
  assert.equal((events[0] as Record<string, unknown>).id, ev.id);
});

test("ephemeral events are delivered live but not stored (NIP-16)", async () => {
  const sk = schnorr.utils.randomPrivateKey();
  const ev = makeEvent(sk, { kind: 20001, content: "ephemeral" });

  const delivered = await session<boolean>((send, done) => {
    const sub = randomBytes(4).toString("hex");
    send(["REQ", sub, { kinds: [20001], authors: [ev.pubkey] }]);
    let eosed = false;
    return (msg) => {
      if (msg[0] === "EOSE") {
        eosed = true;
        send(["EVENT", ev]);
      }
      if (eosed && msg[0] === "EVENT") done(true);
    };
  });
  assert.equal(delivered, true);

  const stored = await collect({ kinds: [20001], authors: [ev.pubkey] });
  assert.equal(stored.length, 0);
});

// ---- helpers built on `session` ----

function publish(ev: Record<string, unknown>): Promise<unknown[]> {
  return session<unknown[]>((send, done) => {
    send(["EVENT", ev]);
    return (msg) => {
      if (msg[0] === "OK") done(msg);
    };
  });
}

function collect(filter: Record<string, unknown>): Promise<unknown[]> {
  return session<unknown[]>((send, done) => {
    const sub = randomBytes(4).toString("hex");
    const events: unknown[] = [];
    send(["REQ", sub, filter]);
    return (msg) => {
      if (msg[0] === "EVENT") events.push(msg[2]);
      if (msg[0] === "EOSE") done(events);
    };
  });
}
