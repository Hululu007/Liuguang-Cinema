import { afterEach, test } from "node:test";
import assert from "node:assert/strict";
import { createHash } from "node:crypto";
import worker from "./worker.mjs";
import { resetMemoryRateLimits } from "./relay-core.mjs";
import { onRequest as edgeOneRequest } from "./edgeone/functions/[[default]].js";
import esaWorker from "./esa/index.mjs";
import esaStandalone from "./esa/standalone.mjs";
import { createRelayServer, handleNodeRequest } from "./node-server.mjs";
import lafHandler from "./laf/dandanplay-relay.ts";

const realFetch = globalThis.fetch;
afterEach(() => {
  globalThis.fetch = realFetch;
  resetMemoryRateLimits();
});
const allow = { limit: async () => ({ success: true }) };
const credentials = {
  DANDANPLAY_APP_ID: "fixture-app",
  DANDANPLAY_APP_SECRET: "fixture-primary",
  DANDANPLAY_BACKUP_SECRET: "fixture-backup",
  CLIENT_LIMIT: allow,
  SERVICE_LIMIT: allow,
};
const bareCredentials = {
  DANDANPLAY_APP_ID: "fixture-app",
  DANDANPLAY_APP_SECRET: "fixture-primary",
  DANDANPLAY_BACKUP_SECRET: "fixture-backup",
};

function request(path, options = {}) {
  return new Request("https://relay.example" + path, {
    ...options,
    headers: { "CF-Connecting-IP": "192.0.2.1", ...options.headers },
  });
}

test("keeps both legacy credentials on the server and signs only the allowed upstream request", async () => {
  const signatures = [];
  globalThis.fetch = async (url, options) => {
    assert.equal(url.origin, "https://api.dandanplay.net");
    assert.equal(url.pathname, "/api/v2/search/episodes");
    assert.equal(url.searchParams.get("anime"), "测试");
    assert.equal(url.searchParams.get("episode"), "2");
    assert.equal(url.searchParams.get("v2"), "true");
    assert.equal(options.redirect, "manual");
    assert.equal(options.headers["X-AppId"], "fixture-app");
    assert.equal(options.headers.Cookie, undefined);
    const secret = signatures.length === 0 ? "fixture-primary" : "fixture-backup";
    const digest = createHash("sha256")
      .update("fixture-app" + options.headers["X-Timestamp"] + url.pathname + secret)
      .digest("base64");
    assert.equal(options.headers["X-Signature"], digest);
    signatures.push(digest);
    return signatures.length === 1 ? new Response(null, { status: 403 }) : Response.json({ success: true, animes: [] });
  };
  const response = await worker.fetch(request("/api/v2/search/episodes?anime=%E6%B5%8B%E8%AF%95&episode=2&v2=true", { headers: { Cookie: "fixture=local" } }), credentials);
  assert.deepEqual(await response.json(), { success: true, animes: [] });
  assert.equal(signatures.length, 2);
  assert.equal(response.headers.get("X-Signature"), null);
  assert.equal(response.headers.get("Cache-Control"), "no-store");
});

test("rejects invalid match bodies, arbitrary routes, and rate-limited traffic before contacting the upstream", async () => {
  let calls = 0;
  globalThis.fetch = async () => { calls++; return Response.json({ success: true }); };
  assert.equal((await worker.fetch(request("/api/v2/comment/1"), credentials)).status, 404);
  assert.equal((await worker.fetch(request("/api/v2/search/episodes?anime=fixture&anime=extra"), credentials)).status, 404);
  assert.equal((await worker.fetch(request("/api/v2/match", {
    method: "POST", headers: { "Content-Type": "application/json" }, body: '{"fileName":"fixture"}',
  }), credentials)).status, 400);
  assert.equal((await worker.fetch(request("/api/v2/match", {
    method: "POST", headers: { "Content-Type": "application/json" }, body: " ".repeat(16 * 1024 + 1),
  }), credentials)).status, 413);
  assert.equal((await worker.fetch(request("/api/v2/search/episodes?anime=fixture"), {
    ...credentials, CLIENT_LIMIT: { limit: async () => ({ success: false }) },
  })).status, 429);
  assert.equal(calls, 0);
});

test("handles valid match requests and passes only the supported fields", async () => {
  const payload = { fileName: "示例", fileHash: "0".repeat(32), fileSize: 0, videoDuration: 10, matchMode: "fileNameOnly" };
  globalThis.fetch = async (url, options) => {
    assert.equal(url.href, "https://api.dandanplay.net/api/v2/match");
    assert.deepEqual(JSON.parse(options.body), payload);
    return Response.json({ success: true, matches: [] });
  };
  const result = await worker.fetch(request("/api/v2/match", { method: "POST",
    headers: { "Content-Type": "application/json" }, body: JSON.stringify({ ...payload, extra: "ignored" }) }), credentials);
  assert.deepEqual(await result.json(), { success: true, matches: [] });
});

test("reports readiness with no credential fields", async () => {
  const query = request("/health");
  assert.equal((await worker.fetch(query, {})).status, 503);
  const response = await worker.fetch(query, credentials);
  assert.deepEqual(await response.json(), { success: true, errorMessage: "" });
});

test("does not follow a redirect from the upstream", async () => {
  let calls = 0;
  globalThis.fetch = async () => {
    calls++;
    return Response.redirect("https://example.invalid/", 302);
  };
  const response = await worker.fetch(request("/api/v2/search/episodes?anime=fixture"), credentials);
  assert.equal(response.status, 502);
  assert.equal(response.headers.get("Location"), null);
  assert.equal(calls, 1);
});

test("loads the official episode delivery URL without forwarding application headers", async () => {
  const delivery = "https://cas2.dandanplay.net/api/comment/1?fixture=delivery";
  const urls = [];
  globalThis.fetch = async (url, options) => {
    urls.push(url.href);
    assert.equal(options.redirect, "manual");
    if (urls.length === 1) return Response.redirect(delivery, 302);
    assert.deepEqual(options.headers, { Accept: "application/json" });
    return Response.json({ count: 1, comments: [{ m: "fixture" }] });
  };
  const response = await worker.fetch(request("/api/v2/comment/1?withRelated=true&chConvert=1"), credentials);
  assert.equal((await response.json()).count, 1);
  assert.equal(urls.length, 2);
  assert.equal(urls[1], delivery);
});

test("returns validated China CDN deliveryUrl directly when X-Relay-Delivery: direct is requested", async () => {
  const delivery = "https://cas2.dandanplay.net/api/comment/42?sig=ok";
  let calls = 0;
  globalThis.fetch = async () => {
    calls++;
    return Response.redirect(delivery, 302);
  };
  const response = await worker.fetch(
    request("/api/v2/comment/42?withRelated=true&chConvert=1", { headers: { "X-Relay-Delivery": "direct" } }),
    credentials,
  );
  assert.equal(response.status, 200);
  assert.deepEqual(await response.json(), { success: true, deliveryUrl: delivery });
  assert.equal(calls, 1);
});

test("EdgeOne Pages adapter works without Cloudflare bindings and enforces in-memory rate limits", async () => {
  globalThis.fetch = async () => Response.json({ success: true, animes: [] });
  const env = { ...bareCredentials, CLIENT_RATE_LIMIT: "2" };
  const makeReq = () => new Request("https://edgeone.example/api/v2/search/episodes?anime=test", {
    headers: { "EO-Connecting-IP": "198.51.100.7" },
  });
  assert.equal((await edgeOneRequest({ request: makeReq(), env })).status, 200);
  assert.equal((await edgeOneRequest({ request: makeReq(), env })).status, 200);
  assert.equal((await edgeOneRequest({ request: makeReq(), env })).status, 429);
});

test("Alibaba Cloud ESA Pages adapter and standalone Edge Routine work cleanly", async () => {
  globalThis.fetch = async (url) => {
    const href = typeof url === "string" ? url : url.href;
    if (href.includes("/api/v2/comment/77")) {
      return Response.redirect("https://cas2.dandanplay.net/api/comment/77?ok=1", 302);
    }
    return Response.json({ success: true, animes: [] });
  };
  const health = await esaWorker.fetch(new Request("https://esa.example/health"), bareCredentials);
  assert.equal(health.status, 200);
  const res = await esaWorker.fetch(
    new Request("https://esa.example/api/v2/search/episodes?anime=esa", { headers: { "Ali-CDN-Real-IP": "203.0.113.9" } }),
    bareCredentials,
  );
  assert.equal(res.status, 200);
  assert.deepEqual(await res.json(), { success: true, animes: [] });

  const standaloneHealth = await esaStandalone.fetch(new Request("https://esa.example/health"), bareCredentials);
  assert.equal(standaloneHealth.status, 200);
  const nonEnumEnv = {};
  Object.defineProperties(nonEnumEnv, {
    DANDANPLAY_APP_ID: { value: "fixture-app", enumerable: false },
    DANDANPLAY_APP_SECRET: { value: "fixture-primary", enumerable: false },
    DANDANPLAY_APP_SECRET2: { value: "fixture-backup", enumerable: false },
  });
  const nonEnumHealth = await esaStandalone.fetch(new Request("https://esa.example/health"), {}, nonEnumEnv);
  assert.equal(nonEnumHealth.status, 200);
  const esa3ArgHealth = await esaWorker.fetch(new Request("https://esa.example/health"), {}, nonEnumEnv);
  assert.equal(esa3ArgHealth.status, 200);
  const standaloneDirect = await esaStandalone.fetch(
    new Request("https://esa.example/api/v2/comment/77?withRelated=true&chConvert=1", { headers: { "X-Relay-Delivery": "direct" } }),
    {},
    nonEnumEnv,
  );
  assert.equal(standaloneDirect.status, 200);
  assert.deepEqual(await standaloneDirect.json(), { success: true, deliveryUrl: "https://cas2.dandanplay.net/api/comment/77?ok=1" });
});

test("Node.js standalone server adapter serves /health and signed API routes cleanly", async () => {
  assert.equal(typeof createRelayServer(bareCredentials).listen, "function");
  globalThis.fetch = async () => Response.json({ success: true, animes: [{ animeId: 9, animeTitle: "NodeTest" }] });

  async function invoke(method, url) {
    let status = 0;
    let headers = {};
    const chunks = [];
    const req = { method, url, headers: { host: "relay.local" }, socket: { remoteAddress: "198.51.100.22" } };
    const res = {
      headersSent: false,
      writeHead(code, hdrs) { status = code; headers = hdrs; this.headersSent = true; },
      write(chunk) { chunks.push(Buffer.from(chunk)); },
      end(chunk) { if (chunk) chunks.push(Buffer.from(chunk)); },
    };
    await handleNodeRequest(req, res, bareCredentials);
    return { status, headers, body: JSON.parse(Buffer.concat(chunks).toString("utf8")) };
  }

  const health = await invoke("GET", "/health");
  assert.equal(health.status, 200);
  assert.equal(health.body.success, true);

  const search = await invoke("GET", "/api/v2/search/episodes?anime=NodeTest");
  assert.equal(search.status, 200);
  assert.equal(search.body.animes[0].animeId, 9);
  assert.equal(search.headers["cache-control"], "no-store");
});

test("trims whitespace-padded secrets and fails over on upstream 401 as well as 403", async () => {
  const seenSecrets = [];
  globalThis.fetch = async (url, options) => {
    const ts = options.headers["X-Timestamp"];
    assert.match(ts, /^\d{10,}$/);
    assert.equal(options.headers["X-AppId"], "fixture-app");
    const expectedPrimary = createHash("sha256").update("fixture-app" + ts + url.pathname + "fixture-primary").digest("base64");
    const expectedBackup = createHash("sha256").update("fixture-app" + ts + url.pathname + "fixture-backup").digest("base64");
    if (options.headers["X-Signature"] === expectedPrimary) {
      seenSecrets.push("primary");
      return new Response(null, { status: 401 });
    }
    assert.equal(options.headers["X-Signature"], expectedBackup);
    seenSecrets.push("backup");
    return Response.json({ success: true, animes: [{ animeId: 1, animeTitle: "Trimmed" }] });
  };
  const paddedEnv = {
    ...credentials,
    DANDANPLAY_APP_ID: "  fixture-app\r\n",
    DANDANPLAY_APP_SECRET: "\tfixture-primary \n",
    DANDANPLAY_BACKUP_SECRET: " fixture-backup ",
  };
  const res = await worker.fetch(request("/api/v2/search/episodes?anime=Trimmed"), paddedEnv);
  assert.equal(res.status, 200);
  assert.deepEqual(seenSecrets, ["primary", "backup"]);
});

test("returns 502 with X-Relay-Outcome upstream-403 when both primary and backup fail", async () => {
  let calls = 0;
  globalThis.fetch = async () => {
    calls++;
    return new Response(null, { status: 403 });
  };
  const res = await worker.fetch(request("/api/v2/search/episodes?anime=Denied"), credentials);
  assert.equal(res.status, 502);
  assert.equal(res.headers.get("X-Relay-Outcome"), "upstream-403");
  assert.equal(calls, 2);
});

test("ignores spoofed forwarding headers on Cloudflare, EdgeOne, ESA, and Node adapters", async () => {
  globalThis.fetch = async () => Response.json({ success: true, animes: [] });

  // Cloudflare Worker: missing CF-Connecting-IP must be rejected even if X-Forwarded-For is spoofed.
  const cfSpoof = new Request("https://relay.example/api/v2/search/episodes?anime=test", {
    headers: { "X-Forwarded-For": "1.2.3.4", "X-Real-IP": "1.2.3.4" },
  });
  assert.equal((await worker.fetch(cfSpoof, credentials)).status, 503);

  // EdgeOne: rotating X-Forwarded-For must NOT bypass EO-Connecting-IP rate limit.
  const eoEnv = { ...bareCredentials, CLIENT_RATE_LIMIT: "1" };
  const eo1 = new Request("https://edgeone.example/api/v2/search/episodes?anime=a", {
    headers: { "EO-Connecting-IP": "198.51.100.40", "X-Forwarded-For": "10.0.0.1" },
  });
  const eo2 = new Request("https://edgeone.example/api/v2/search/episodes?anime=a", {
    headers: { "EO-Connecting-IP": "198.51.100.40", "X-Forwarded-For": "10.0.0.2" },
  });
  assert.equal((await edgeOneRequest({ request: eo1, env: eoEnv })).status, 200);
  assert.equal((await edgeOneRequest({ request: eo2, env: eoEnv })).status, 429);

  // ESA: rotating X-Forwarded-For must NOT bypass Ali-CDN-Real-IP rate limit.
  resetMemoryRateLimits();
  const esa1 = new Request("https://esa.example/api/v2/search/episodes?anime=a", {
    headers: { "Ali-CDN-Real-IP": "203.0.113.55", "X-Forwarded-For": "10.0.0.3" },
  });
  const esa2 = new Request("https://esa.example/api/v2/search/episodes?anime=a", {
    headers: { "Ali-CDN-Real-IP": "203.0.113.55", "X-Forwarded-For": "10.0.0.4" },
  });
  assert.equal((await esaWorker.fetch(esa1, eoEnv)).status, 200);
  assert.equal((await esaWorker.fetch(esa2, eoEnv)).status, 429);

  // Node without TRUST_PROXY: rotating X-Forwarded-For must NOT bypass socket.remoteAddress.
  resetMemoryRateLimits();
  async function invokeNode(xff) {
    let status = 0;
    const req = { method: "GET", url: "/api/v2/search/episodes?anime=a", headers: { host: "relay.local", "x-forwarded-for": xff }, socket: { remoteAddress: "198.51.100.99" } };
    const res = { headersSent: false, writeHead(c) { status = c; this.headersSent = true; }, write() {}, end() {}, destroy() {} };
    await handleNodeRequest(req, res, eoEnv);
    return status;
  }
  assert.equal(await invokeNode("10.0.0.5"), 200);
  assert.equal(await invokeNode("10.0.0.6"), 429);
});

test("aborts upstream streams exceeding 12 MB even without Content-Length", async () => {
  const chunk = new Uint8Array(1024 * 1024);
  chunk.fill(0x20);
  let sent = 0;
  const stream = new ReadableStream({
    pull(controller) {
      if (sent >= 13) { controller.close(); return; }
      sent++;
      controller.enqueue(chunk);
    },
  });
  globalThis.fetch = async () => new Response(stream, {
    status: 200,
    headers: { "Content-Type": "application/json" },
  });
  const res = await worker.fetch(request("/api/v2/comment/100?withRelated=true&chConvert=1"), credentials);
  assert.equal(res.status, 200);
  await assert.rejects(() => res.arrayBuffer(), /size limit/i);
});

test("reports timeout and upstream-unreachable outcomes cleanly", async () => {
  globalThis.fetch = async () => {
    const err = new Error("timed out");
    err.name = "TimeoutError";
    throw err;
  };
  const timedOut = await worker.fetch(request("/api/v2/search/episodes?anime=slow"), credentials);
  assert.equal(timedOut.status, 502);
  assert.equal(timedOut.headers.get("X-Relay-Outcome"), "timeout");

  globalThis.fetch = async () => { throw new TypeError("fetch failed"); };
  const unreachable = await worker.fetch(request("/api/v2/search/episodes?anime=down"), credentials);
  assert.equal(unreachable.status, 502);
  assert.equal(unreachable.headers.get("X-Relay-Outcome"), "upstream-unreachable");
});

test("Node adapter destroys response instead of appending error JSON when stream fails mid-body", async () => {
  let step = 0;
  const stream = new ReadableStream({
    pull(controller) {
      if (step++ === 0) controller.enqueue(new TextEncoder().encode('{"animes":['));
      else controller.error(new Error("mid-stream break"));
    },
  });
  globalThis.fetch = async () => new Response(stream, { status: 200, headers: { "Content-Type": "application/json" } });
  let destroyed = false;
  let ended = false;
  const written = [];
  const req = { method: "GET", url: "/api/v2/search/episodes?anime=stream", headers: { host: "relay.local" }, socket: { remoteAddress: "198.51.100.77" } };
  const res = {
    headersSent: false,
    writeHead() { this.headersSent = true; },
    write(c) { written.push(Buffer.from(c).toString("utf8")); },
    end(c) { ended = true; if (c) written.push(Buffer.from(c).toString("utf8")); },
    destroy() { destroyed = true; },
  };
  await handleNodeRequest(req, res, bareCredentials);
  assert.equal(destroyed, true);
  assert.equal(ended, false);
  assert.equal(written.join(""), '{"animes":[');
});

test("client LRU eviction never resets the independent service rate bucket", async () => {
  let upstreamCalls = 0;
  globalThis.fetch = async () => { upstreamCalls++; return Response.json({ success: true, animes: [] }); };
  const env = { ...bareCredentials, CLIENT_RATE_LIMIT: "10000", SERVICE_RATE_LIMIT: "3" };
  const invoke = (index) => esaWorker.fetch(new Request(`https://esa.example/api/v2/search/episodes?anime=client${index}`, {
    headers: { "Ali-CDN-Real-IP": `203.0.${Math.floor(index / 250) + 1}.${(index % 250) + 1}` },
  }), env);
  for (let index = 0; index < 3; index++) assert.equal((await invoke(index)).status, 200);
  let last;
  for (let index = 3; index < 4105; index++) last = await invoke(index);
  assert.equal(last.status, 429);
  assert.equal(upstreamCalls, 3);
});

test("Node trusts only the configured right-most XFF hops and ignores malformed Host", async () => {
  globalThis.fetch = async () => Response.json({ success: true, animes: [] });
  const env = { ...bareCredentials, CLIENT_RATE_LIMIT: "1", TRUST_PROXY: "1", TRUST_PROXY_HOPS: "2" };
  async function invoke(xff, host = "malformed host [") {
    let status = 0;
    const req = { method: "GET", url: "/api/v2/search/episodes?anime=proxy", headers: { host, "x-forwarded-for": xff }, socket: { remoteAddress: "198.51.100.200" } };
    const res = { headersSent: false, writeHead(code) { status = code; this.headersSent = true; }, write() { return true; }, end() {}, destroy() {} };
    await handleNodeRequest(req, res, env);
    return status;
  }
  assert.equal(await invoke("192.0.2.1, 203.0.113.10, 198.51.100.1"), 200);
  assert.equal(await invoke("192.0.2.2, 203.0.113.10, 198.51.100.1"), 429);
  assert.equal(await invoke("192.0.2.3, 203.0.113.11, 198.51.100.1"), 200);
  const server = createRelayServer(bareCredentials);
  assert.equal(server.headersTimeout, 10_000);
  assert.equal(server.requestTimeout, 15_000);
});

test("Laf uses core route/body validation and cancels an oversized upstream stream", async () => {
  const names = ["DANDANPLAY_APP_ID", "DANDANPLAY_APP_SECRET", "DANDANPLAY_BACKUP_SECRET"];
  const saved = Object.fromEntries(names.map((name) => [name, process.env[name]]));
  Object.assign(process.env, bareCredentials);
  try {
    globalThis.fetch = async () => Response.json({ success: true, animes: [] });
    async function invoke(path, method = "GET", headers = {}, body) {
      let status = 0;
      let destroyed = false;
      let ended = false;
      const responseHeaders = {};
      const written = [];
      const res = {
        status(code) { status = code; return this; },
        setHeader(key, value) { responseHeaders[key.toLowerCase()] = value; },
        json(payload) { written.push(JSON.stringify(payload)); ended = true; return this; },
        write(chunk) { written.push(Buffer.from(chunk)); return true; },
        end() { ended = true; },
        destroy() { destroyed = true; },
      };
      await lafHandler({ request: { method, originalUrl: path, headers: { host: "laf.example", ...headers }, ip: "198.51.100.120" }, response: res, body });
      return { status, destroyed, ended, responseHeaders, body: Buffer.concat(written.map((part) => Buffer.isBuffer(part) ? part : Buffer.from(part))).toString("utf8") };
    }
    assert.equal((await invoke("/dandanplay/health")).status, 200);
    assert.equal((await invoke("/dandanplay/api/v2/search/episodes?anime=a&anime=b")).status, 404);
    assert.equal((await invoke("/dandanplay/api/v2/match", "POST", {}, { fileName: "fixture" })).status, 400);
    assert.equal((await invoke("/dandanplay/api/v2/search/episodes?anime=ok")).status, 200);

    let sent = 0;
    const chunk = new Uint8Array(1024 * 1024);
    const stream = new ReadableStream({
      pull(controller) {
        if (sent++ < 13) controller.enqueue(chunk);
        else controller.close();
      },
    });
    globalThis.fetch = async () => new Response(stream, { status: 200, headers: { "Content-Type": "application/json" } });
    const bounded = await invoke("/dandanplay/api/v2/comment/105?withRelated=true&chConvert=1");
    assert.equal(bounded.status, 200);
    assert.equal(bounded.destroyed, true);
    assert.equal(bounded.ended, false);
  } finally {
    for (const name of names) {
      if (saved[name] === undefined) delete process.env[name];
      else process.env[name] = saved[name];
    }
  }
});
