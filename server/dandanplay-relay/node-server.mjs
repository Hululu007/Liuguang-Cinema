import http from "node:http";
import { resolve } from "node:path";
import { pathToFileURL } from "node:url";
import { handleRelayRequest } from "./relay-core.mjs";

const port = Number(process.env.PORT || 8787);
const host = process.env.HOST || "0.0.0.0";
const maxRequestBytes = 16 * 1024;

function waitForDrain(res) {
  return new Promise((resolveDrain, reject) => {
    const timer = setTimeout(() => finish(new Error("Response drain timed out.")), 10_000);
    timer.unref?.();
    const finish = (error) => {
      clearTimeout(timer);
      res.off?.("drain", onDrain);
      res.off?.("error", onError);
      res.off?.("close", onClose);
      if (error) reject(error);
      else resolveDrain();
    };
    const onDrain = () => finish();
    const onError = (error) => finish(error);
    const onClose = () => finish(new Error("Response closed while applying backpressure."));
    res.once("drain", onDrain);
    res.once("error", onError);
    res.once("close", onClose);
  });
}

/**
 * Zero-dependency Node.js 20+ HTTP server adapter for mainland China free/low-cost platforms.
 * Secrets are read exclusively from process.env (DANDANPLAY_APP_ID, DANDANPLAY_APP_SECRET, DANDANPLAY_BACKUP_SECRET).
 */
export async function handleNodeRequest(req, res, env = process.env) {
  try {
    // A fixed parsing origin avoids malformed/spoofed Host headers becoming a server-side request target.
    const url = new URL(req.url || "/", "http://relay.local");
    const headers = new Headers();
    for (const [key, value] of Object.entries(req.headers)) {
      if (Array.isArray(value)) headers.set(key, value.join(", "));
      else if (value !== undefined) headers.set(key, value);
    }
    const hasBody = req.method !== "GET" && req.method !== "HEAD";
    const chunks = [];
    if (hasBody) {
      let total = 0;
      for await (const chunk of req) {
        total += chunk.length;
        if (total > maxRequestBytes) {
          res.writeHead(413, { "Content-Type": "application/json", "Cache-Control": "no-store" });
          res.end(JSON.stringify({ success: false, errorMessage: "请求体过大。" }));
          return;
        }
        chunks.push(chunk);
      }
    }
    const webReq = new Request(url, {
      method: req.method,
      headers,
      body: hasBody ? Buffer.concat(chunks) : undefined,
    });
    const trustProxy = String(env.TRUST_PROXY ?? "").trim() === "1";
    const trustedProxyHops = Math.min(32, Math.max(1, Math.floor(Number(env.TRUST_PROXY_HOPS) || 1)));
    const webRes = await handleRelayRequest(webReq, env, {
      clientIp: req.socket?.remoteAddress || "127.0.0.1",
      trustedIpHeaders: trustProxy ? ["X-Real-IP", "X-Forwarded-For"] : [],
      trustedProxyHops,
    });
    const outHeaders = {};
    webRes.headers.forEach((value, key) => { outHeaders[key] = value; });
    res.writeHead(webRes.status, outHeaders);
    if (webRes.body) {
      const reader = webRes.body.getReader();
      let completed = false;
      try {
        while (true) {
          const { done, value } = await reader.read();
          if (done) {
            completed = true;
            break;
          }
          if (res.write(value) === false) await waitForDrain(res);
        }
      } finally {
        if (!completed) await reader.cancel().catch(() => {});
        reader.releaseLock();
      }
    }
    res.end();
  } catch {
    if (!res.headersSent) {
      res.writeHead(502, { "Content-Type": "application/json", "Cache-Control": "no-store" });
      res.end(JSON.stringify({ success: false, errorMessage: "弹弹play 服务暂不可用。" }));
    } else if (typeof res.destroy === "function") {
      res.destroy();
    } else {
      res.end();
    }
  }
}

export function createRelayServer(env = process.env) {
  const server = http.createServer((req, res) => { void handleNodeRequest(req, res, env); });
  // Bound header/body Slowloris windows independently of upstream fetch timeouts.
  server.headersTimeout = 10_000;
  server.requestTimeout = 15_000;
  server.keepAliveTimeout = 5_000;
  server.timeout = 30_000;
  server.on("clientError", (_error, socket) => {
    if (socket.writable) socket.end("HTTP/1.1 400 Bad Request\r\nConnection: close\r\n\r\n");
  });
  return server;
}

const invokedUrl = process.argv[1] ? pathToFileURL(resolve(process.argv[1])).href : "";
if (import.meta.url === invokedUrl) {
  if (!Number.isInteger(port) || port < 1 || port > 65535) throw new Error("PORT must be a valid TCP port.");
  const server = createRelayServer(process.env);
  server.listen(port, host, () => {
    console.log(`Liuguang DanDanPlay relay listening on http://${host}:${port}`);
  });
}
