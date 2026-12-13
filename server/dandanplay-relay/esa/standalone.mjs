// GENERATED FILE - do not edit directly.
// Source: relay-core.mjs + esa/index.mjs. Regenerate with node scripts/build-relay-standalone.mjs.
// Self-contained Alibaba Cloud ESA Edge Routine; credentials belong only in encrypted environment variables.
const upstreamOrigin = "https://api.dandanplay.net";
const commentOrigin = "https://cas2.dandanplay.net";
const maxRequestBytes = 16 * 1024;
const maxResponseBytes = 12 * 1024 * 1024;
const encoder = new TextEncoder();

// Lightweight sliding-window in-memory rate limiter for platforms without native KV/RateLimit bindings
// (Tencent EdgeOne Pages, Alibaba ESA Pages, Laf, Sealos, FC/SCF, Node.js).
const memoryBuckets = new Map();
const MAX_TRACKED_CLIENTS = 4096;
let serviceBucket;

function memoryAllow(key, maxRequests, windowMs, now = Date.now()) {
  for (const [candidate, entry] of memoryBuckets) {
    if (now - entry.windowStart >= windowMs) memoryBuckets.delete(candidate);
  }
  let entry = memoryBuckets.get(key);
  if (entry && now - entry.windowStart < windowMs) {
    // Refresh insertion order so the bounded map evicts the least recently used client, never the global bucket.
    memoryBuckets.delete(key);
    memoryBuckets.set(key, entry);
  } else {
    while (memoryBuckets.size >= MAX_TRACKED_CLIENTS) {
      memoryBuckets.delete(memoryBuckets.keys().next().value);
    }
    entry = { windowStart: now, count: 0 };
    memoryBuckets.set(key, entry);
  }
  if (entry.count >= maxRequests) return false;
  entry.count++;
  return true;
}

function serviceAllow(maxRequests, windowMs, now = Date.now()) {
  if (!serviceBucket || now - serviceBucket.windowStart >= windowMs)
    serviceBucket = { windowStart: now, count: 0 };
  if (serviceBucket.count >= maxRequests) return false;
  serviceBucket.count++;
  return true;
}

function resetMemoryRateLimits() {
  memoryBuckets.clear();
  serviceBucket = undefined;
}

function createTimeoutSignal(ms) {
  if (typeof AbortSignal !== "undefined" && typeof AbortSignal.timeout === "function") {
    return { signal: AbortSignal.timeout(ms), dispose() {} };
  }
  if (typeof AbortController !== "undefined") {
    const controller = new AbortController();
    const timer = setTimeout(() => controller.abort(), ms);
    timer?.unref?.();
    return { signal: controller.signal, dispose() { clearTimeout(timer); } };
  }
  return { signal: undefined, dispose() {} };
}

function reply(status, message, headers = {}) {
  return new Response(
    JSON.stringify({ success: status === 200, errorMessage: message }),
    {
      status,
      headers: {
        "Content-Type": "application/json; charset=utf-8",
        "Cache-Control": "no-store",
        "X-Content-Type-Options": "nosniff",
        ...headers,
      },
    },
  );
}

function readRoute(request, url) {
  if (request.method === "GET" && url.pathname === "/api/v2/search/episodes") {
    const names = url.searchParams.getAll("anime");
    const name = names[0]?.trim();
    if (names.length !== 1 || !name || name.length > 160) return null;
    const query = new URLSearchParams({ anime: name });
    for (const [key, pattern] of [["episode", /^[1-9]\d{0,3}$/], ["v2", /^(true|false)$/]]) {
      const values = url.searchParams.getAll(key);
      if (values.length === 0) continue;
      if (values.length !== 1 || !pattern.test(values[0])) return null;
      query.set(key, values[0]);
    }
    if (query.size !== url.searchParams.size) return null;
    return new URL(url.pathname + "?" + query, upstreamOrigin);
  }
  if (request.method === "GET" && /^\/api\/v2\/comment\/[1-9]\d{0,18}$/.test(url.pathname)) {
    const related = url.searchParams.getAll("withRelated");
    const convert = url.searchParams.getAll("chConvert");
    if (url.searchParams.size !== 2 || related.length !== 1 || convert.length !== 1 ||
        !["true", "false"].includes(related[0]) || !["0", "1", "2"].includes(convert[0])) return null;
    return new URL(url.pathname + "?" + new URLSearchParams({ withRelated: related[0], chConvert: convert[0] }), upstreamOrigin);
  }
  if (request.method === "POST" && url.pathname === "/api/v2/match" && !url.search)
    return new URL(url.pathname, upstreamOrigin);
  return null;
}

async function readMatchBody(request) {
  if (!/^application\/json(?:\s*;|$)/i.test(request.headers.get("Content-Type") ?? ""))
    throw new TypeError("Expected a JSON match request.");
  if (Number(request.headers.get("Content-Length")) > maxRequestBytes)
    throw new RangeError("Match request too large.");
  const reader = request.body?.getReader();
  if (!reader) throw new TypeError("Empty match request.");
  const buffer = new Uint8Array(maxRequestBytes);
  let length = 0;
  try {
    while (true) {
      const { done, value } = await reader.read();
      if (done) break;
      if (length + value.byteLength > maxRequestBytes) {
        await reader.cancel();
        throw new RangeError("Match request too large.");
      }
      buffer.set(value, length);
      length += value.byteLength;
    }
  } finally {
    reader.releaseLock();
  }
  const payload = JSON.parse(new TextDecoder("utf-8", { fatal: true }).decode(buffer.subarray(0, length)));
  if (!payload || typeof payload !== "object" || Array.isArray(payload)) throw new TypeError("Invalid match request.");
  const { fileName, fileHash, fileSize, videoDuration, matchMode } = payload;
  if (typeof fileName !== "string" || fileName.trim().length < 2 || fileName.length > 240 ||
      /[\u0000-\u001f/\\]/.test(fileName) || typeof fileHash !== "string" || !/^[a-f0-9]{32}$/i.test(fileHash) ||
      !Number.isSafeInteger(fileSize) || fileSize < 0 ||
      !Number.isInteger(videoDuration) || videoDuration < 0 || videoDuration > 86_400 ||
      !["hashAndFileName", "fileNameOnly"].includes(matchMode))
    throw new TypeError("Invalid match request.");
  return JSON.stringify({ fileName, fileHash, fileSize, videoDuration, matchMode });
}

async function signedRequest(method, target, body, appId, appSecret, signal) {
  const timestamp = Math.floor(Date.now() / 1000).toString();
  const digest = await crypto.subtle.digest("SHA-256", encoder.encode(appId + timestamp + target.pathname + appSecret));
  return fetch(target, {
    method,
    body,
    redirect: "manual",
    signal,
    headers: {
      Accept: "application/json",
      "Content-Type": "application/json",
      "User-Agent": "LiuguangCinema/1.9 (DanDanPlay-OpenAPI)",
      "X-AppId": appId,
      "X-Timestamp": timestamp,
      "X-Signature": btoa(String.fromCharCode(...new Uint8Array(digest))),
    },
  });
}

function commentDelivery(response, target) {
  const path = target.pathname;
  const location = response.headers.get("Location");
  if (response.status !== 302 || !path.startsWith("/api/v2/comment/") || !location || location.length > 4096) return null;
  try {
    const url = new URL(location, target);
    return url.origin === commentOrigin && !url.username && !url.password && !url.hash &&
      url.pathname === path.replace("/api/v2/", "/api/") ? url : null;
  } catch { return null; }
}

function trimEnv(value) {
  return value !== undefined && value !== null ? String(value).trim() : "";
}

function parsePositiveLimit(value, fallback) {
  const parsed = Number(value);
  return Number.isFinite(parsed) && parsed >= 1 ? Math.floor(parsed) : fallback;
}

function extractClientIp(request, options) {
  const requireNativeBindings = options.requireNativeBindings === true;
  const trustedHeaders = Array.isArray(options.trustedIpHeaders)
    ? options.trustedIpHeaders
    : (requireNativeBindings
      ? ["CF-Connecting-IP"]
      : ["CF-Connecting-IP", "EO-Connecting-IP", "Ali-CDN-Real-IP", "Ali-Real-Client-IP", "X-Client-IP", "True-Client-IP", "X-Real-IP", "X-Forwarded-For"]);

  let direct = "";
  for (const headerName of trustedHeaders) {
    const raw = request.headers.get(headerName);
    if (!raw) continue;
    let picked = raw;
    if (headerName.toLowerCase() === "x-forwarded-for") {
      const hops = Math.min(32, Math.max(1, Math.floor(Number(options.trustedProxyHops) || 1)));
      const chain = raw.split(",").map((part) => part.trim()).filter(Boolean);
      // Only the right-most trusted-proxy hops are authoritative; the client controls everything to their left.
      picked = chain.length >= hops ? chain[chain.length - hops] : "";
    }
    const trimmed = picked.trim();
    if (trimmed.length > 0) {
      direct = trimmed;
      break;
    }
  }
  const candidate = (direct || options.clientIp || "").trim();
  if (candidate.length > 0 && candidate.length <= 64) return candidate;
  return requireNativeBindings ? "" : "edge-anonymous";
}

async function checkRateLimits(env, clientIp, requireNativeBindings) {
  if (env.CLIENT_LIMIT && env.SERVICE_LIMIT) {
    const perClient = await env.CLIENT_LIMIT.limit({ key: clientIp });
    if (!perClient.success || !(await env.SERVICE_LIMIT.limit({ key: "service" })).success)
      return false;
    return true;
  }
  if (requireNativeBindings) {
    throw new Error("Missing native rate limit bindings");
  }
  const perClientMax = parsePositiveLimit(env.CLIENT_RATE_LIMIT, 60);
  const serviceMax = parsePositiveLimit(env.SERVICE_RATE_LIMIT, 600);
  return memoryAllow("c:" + clientIp, perClientMax, 60_000) && serviceAllow(serviceMax, 60_000);
}

/**
 * Platform-agnostic DanDanPlay signing relay handler.
 * Works identically on Tencent EdgeOne Pages, Alibaba ESA Pages, Laf, Sealos, FC/SCF, Node.js, and Cloudflare Workers.
 * AppId / AppSecret remain strictly server-side in encrypted environment variables.
 */
async function handleRelayRequest(request, env = {}, options = {}) {
  const requireNativeBindings = options.requireNativeBindings === true;
  const url = new URL(request.url);
  const appId = trimEnv(env.DANDANPLAY_APP_ID);
  const secret = trimEnv(env.DANDANPLAY_APP_SECRET);
  const bindingsReady = !requireNativeBindings || (Boolean(env.CLIENT_LIMIT) && Boolean(env.SERVICE_LIMIT));

  if (request.method === "GET" && url.pathname === "/health" && !url.search)
    return reply(appId && secret && bindingsReady ? 200 : 503, "");
  if (url.pathname.length + url.search.length > 2048) return reply(414, "请求地址过长。");

  const target = readRoute(request, url);
  if (!target) return reply(404, "该接口不可用或参数无效。");

  const client = extractClientIp(request, options);
  if (!client || !appId || !secret || !bindingsReady)
    return reply(503, "默认弹幕服务暂不可用。");

  try {
    const allowed = await checkRateLimits(env, client, requireNativeBindings);
    if (!allowed)
      return reply(429, "弹幕请求过于频繁，请稍后重试。", { "Retry-After": "60" });
  } catch {
    return reply(503, "默认弹幕服务暂不可用。");
  }

  let body;
  if (request.method === "POST") {
    try { body = await readMatchBody(request); }
    catch (error) { return reply(error instanceof RangeError ? 413 : 400, "文件匹配请求无效。"); }
  }

  const timeout = createTimeoutSignal(target.pathname.startsWith("/api/v2/comment/") ? 22_000 : 12_000);
  try {
    const signal = timeout.signal;
    let response = await signedRequest(request.method, target, body, appId, secret, signal);
    const backup = trimEnv(env.DANDANPLAY_BACKUP_SECRET) || trimEnv(env.DANDANPLAY_APP_SECRET2);
    if ((response.status === 401 || response.status === 403) && backup && backup !== secret) {
      await response.body?.cancel();
      response = await signedRequest(request.method, target, body, appId, backup, signal);
    }
    const delivery = commentDelivery(response, target);
    if (delivery) {
      await response.body?.cancel();
      // When client requests direct CDN delivery, hand back only the validated official China CDN URL (~120 bytes)
      // so heavy comment JSON downloads straight from cas2.dandanplay.net without burning relay egress quota.
      if (request.headers.get("X-Relay-Delivery") === "direct") {
        return new Response(
          JSON.stringify({ success: true, deliveryUrl: delivery.href }),
          {
            status: 200,
            headers: {
              "Content-Type": "application/json; charset=utf-8",
              "Cache-Control": "no-store",
              "X-Content-Type-Options": "nosniff",
            },
          },
        );
      }
      response = await fetch(delivery, { redirect: "manual", signal, headers: { Accept: "application/json" } });
    }
    if (!response.ok) {
      await response.body?.cancel();
      return reply(response.status === 429 ? 429 : 502, "弹弹play 服务暂不可用。", {
        "X-Relay-Outcome": "upstream-" + response.status,
      });
    }
    const declaredLength = Number(response.headers.get("Content-Length"));
    if (!response.body || !/^application\/json(?:\s*;|$)/i.test(response.headers.get("Content-Type") ?? "") ||
        declaredLength > maxResponseBytes) {
      await response.body?.cancel();
      return reply(502, "弹弹play 返回了无法读取的响应。", {
        "X-Relay-Outcome": declaredLength > maxResponseBytes ? "upstream-too-large" : "upstream-invalid",
      });
    }
    let size = 0;
    const bounded = response.body.pipeThrough(new TransformStream({
      transform(chunk, controller) {
        size += chunk.byteLength;
        if (size > maxResponseBytes) controller.error(new Error("Response exceeded the size limit."));
        else controller.enqueue(chunk);
      },
    }));
    return new Response(bounded, {
      headers: { "Content-Type": "application/json", "Cache-Control": "no-store", "X-Content-Type-Options": "nosniff" },
    });
  } catch (error) {
    return reply(502, "弹弹play 服务暂不可用。", {
      "X-Relay-Outcome": error?.name === "TimeoutError" ? "timeout" : "upstream-unreachable",
    });
  } finally {
    timeout.dispose();
  }
}


/**
 * Alibaba Cloud ESA Pages / Edge Routine entry point.
 * Free Entrance tier with GitHub auto-deploy and 3200+ China/Asia edge nodes.
 * Configure DANDANPLAY_APP_ID, DANDANPLAY_APP_SECRET (and optional DANDANPLAY_BACKUP_SECRET)
 * as Environment Variables in the Alibaba Cloud ESA Pages console.
 */
function pickEnv(a, b, c, d, e) {
  const v = a ?? b ?? c ?? d ?? e;
  return v !== undefined && v !== null && v !== "" ? String(v).trim() : "";
}

const esaAdapter = {
  // Alibaba Cloud ESA Edge Routine passes (request, context, env) with lazy static parsing of env.<KEY>.
  async fetch(request, context, env) {
    const p = typeof process !== "undefined" && process.env ? process.env : undefined;
    const runtimeEnv = {
      DANDANPLAY_APP_ID: pickEnv(
        env ? env.DANDANPLAY_APP_ID : undefined,
        context ? context.DANDANPLAY_APP_ID : undefined,
        context && context.env ? context.env.DANDANPLAY_APP_ID : undefined,
        p ? p.DANDANPLAY_APP_ID : undefined,
        globalThis.DANDANPLAY_APP_ID,
      ),
      DANDANPLAY_APP_SECRET: pickEnv(
        env ? env.DANDANPLAY_APP_SECRET : undefined,
        context ? context.DANDANPLAY_APP_SECRET : undefined,
        context && context.env ? context.env.DANDANPLAY_APP_SECRET : undefined,
        p ? p.DANDANPLAY_APP_SECRET : undefined,
        globalThis.DANDANPLAY_APP_SECRET,
      ),
      DANDANPLAY_BACKUP_SECRET: pickEnv(
        env ? env.DANDANPLAY_BACKUP_SECRET : undefined,
        context ? context.DANDANPLAY_BACKUP_SECRET : undefined,
        context && context.env ? context.env.DANDANPLAY_BACKUP_SECRET : undefined,
        p ? p.DANDANPLAY_BACKUP_SECRET : undefined,
        globalThis.DANDANPLAY_BACKUP_SECRET,
      ),
      DANDANPLAY_APP_SECRET2: pickEnv(
        env ? env.DANDANPLAY_APP_SECRET2 : undefined,
        context ? context.DANDANPLAY_APP_SECRET2 : undefined,
        context && context.env ? context.env.DANDANPLAY_APP_SECRET2 : undefined,
        p ? p.DANDANPLAY_APP_SECRET2 : undefined,
        globalThis.DANDANPLAY_APP_SECRET2,
      ),
      CLIENT_RATE_LIMIT: pickEnv(
        env ? env.CLIENT_RATE_LIMIT : undefined,
        context ? context.CLIENT_RATE_LIMIT : undefined,
        context && context.env ? context.env.CLIENT_RATE_LIMIT : undefined,
        p ? p.CLIENT_RATE_LIMIT : undefined,
        globalThis.CLIENT_RATE_LIMIT,
      ),
      SERVICE_RATE_LIMIT: pickEnv(
        env ? env.SERVICE_RATE_LIMIT : undefined,
        context ? context.SERVICE_RATE_LIMIT : undefined,
        context && context.env ? context.env.SERVICE_RATE_LIMIT : undefined,
        p ? p.SERVICE_RATE_LIMIT : undefined,
        globalThis.SERVICE_RATE_LIMIT,
      ),
    };
    return handleRelayRequest(request, runtimeEnv, {
      trustedIpHeaders: ["Ali-CDN-Real-IP", "Ali-Real-Client-IP"],
    });
  },
};

export default esaAdapter;
