// Entry point: HTTP server (NIP-11 document + health) with a WebSocket relay.

import { createServer } from "node:http";
import { WebSocketServer } from "ws";
import { loadConfig } from "./config.ts";
import { Store } from "./db.ts";
import { relayInformation } from "./nip11.ts";
import { Relay } from "./relay.ts";

const cfg = loadConfig();
const store = new Store(cfg.dbPath);
const relay = new Relay(store, cfg);

const httpServer = createServer((req, res) => {
  const accept = req.headers["accept"] ?? "";

  // NIP-11: serve the relay information document when requested as JSON.
  if (req.url === "/" && accept.includes("application/nostr+json")) {
    const body = JSON.stringify(relayInformation(cfg));
    res.writeHead(200, {
      "Content-Type": "application/nostr+json",
      "Access-Control-Allow-Origin": "*",
      "Access-Control-Allow-Headers": "*",
      "Access-Control-Allow-Methods": "GET, OPTIONS",
    });
    res.end(body);
    return;
  }

  if (req.url === "/health") {
    res.writeHead(200, { "Content-Type": "text/plain" });
    res.end("ok");
    return;
  }

  res.writeHead(200, { "Content-Type": "text/plain" });
  res.end(
    `${cfg.name}\n\n${cfg.description}\n\n` +
      `Connect a Nostr client to ${cfg.relayUrl}\n`,
  );
});

const wss = new WebSocketServer({ server: httpServer });

wss.on("connection", (ws) => {
  const conn = relay.addConnection(ws);

  ws.on("message", (data, isBinary) => {
    if (isBinary) {
      conn.send(["NOTICE", "invalid: binary frames are not supported"]);
      return;
    }
    relay.handleMessage(conn, data.toString("utf8"));
  });

  ws.on("close", () => relay.removeConnection(conn));
  ws.on("error", () => relay.removeConnection(conn));
});

// NIP-40: periodically purge expired events.
const cleanup = setInterval(() => {
  try {
    const now = Math.floor(Date.now() / 1000);
    store.purgeExpired(now);
  } catch (err) {
    console.error("cleanup error:", err);
  }
}, cfg.cleanupIntervalMs);
cleanup.unref?.();

httpServer.listen(cfg.port, cfg.host, () => {
  console.log(`${cfg.name} listening on ws://${cfg.host}:${cfg.port}`);
  console.log(`NIP-11 document: curl -H "Accept: application/nostr+json" http://${cfg.host}:${cfg.port}/`);
});

function shutdown(): void {
  console.log("shutting down...");
  clearInterval(cleanup);
  wss.close();
  httpServer.close();
  store.close();
  process.exit(0);
}

process.on("SIGINT", shutdown);
process.on("SIGTERM", shutdown);
