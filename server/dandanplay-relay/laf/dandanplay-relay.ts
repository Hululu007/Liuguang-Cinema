// Thin Laf adapter: routing, validation, rate limiting, signing and bounded I/O live in relay-core.mjs.
// Configure DANDANPLAY_APP_ID / DANDANPLAY_APP_SECRET (and optional backup secret) in Laf's encrypted environment.
import { handleRelayRequest } from "../relay-core.mjs";

function waitForDrain(res: any): Promise<void> {
  return new Promise((resolve, reject) => {
    const timer = setTimeout(() => finish(new Error("Response drain timed out.")), 10_000);
    timer.unref?.();
    const finish = (error?: Error) => {
      clearTimeout(timer);
      res.off("drain", onDrain);
      res.off("error", onError);
      error ? reject(error) : resolve();
    };
    const onDrain = () => finish();
    const onError = (error: Error) => finish(error);
    res.once("drain", onDrain);
    res.once("error", onError);
  });
}

export default async function (ctx: FunctionContext) {
  const req = ctx.request;
  const res = ctx.response;
  const url = new URL(String(req.originalUrl || req.url || req.path || "/"), "https://relay.local");
  url.pathname = url.pathname.replace(/^\/dandanplay(?=\/|$)/, "") || "/";

  const headers = new Headers();
  for (const [key, value] of Object.entries(req.headers || {})) {
    if (Array.isArray(value)) headers.set(key, value.join(", "));
    else if (value !== undefined) headers.set(key, String(value));
  }
  const hasBody = req.method !== "GET" && req.method !== "HEAD";
  let body: string | Buffer | undefined;
  if (hasBody) {
    if (Buffer.isBuffer(ctx.body) || typeof ctx.body === "string") body = ctx.body;
    else if (ctx.body !== undefined && ctx.body !== null) body = JSON.stringify(ctx.body);
    else body = "";
  }

  let response: Response | undefined;
  let reader: ReadableStreamDefaultReader<Uint8Array> | undefined;
  let completed = false;
  let headersSent = false;
  try {
    response = await handleRelayRequest(new Request(url, { method: req.method, headers, body }), process.env, {
      clientIp: String(req.ip || "").trim(),
      trustedIpHeaders: [],
    });
    res.status(response.status);
    response.headers.forEach((value, key) => res.setHeader(key, value));
    headersSent = true;
    if (response.body) {
      reader = response.body.getReader();
      while (true) {
        const { done, value } = await reader.read();
        if (done) {
          completed = true;
          break;
        }
        if (res.write(Buffer.from(value)) === false) await waitForDrain(res);
      }
    }
    res.end();
  } catch {
    if (!headersSent) {
      res.status(502).json({ success: false, errorMessage: "弹弹play 服务暂不可用。" });
    } else if (typeof res.destroy === "function") {
      res.destroy();
    } else {
      res.end();
    }
  } finally {
    if (reader && !completed) await reader.cancel().catch(() => {});
    reader?.releaseLock();
  }
}
