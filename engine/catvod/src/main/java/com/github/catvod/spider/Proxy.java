package com.github.catvod.spider;

import com.github.catvod.crawler.Spider;
import fi.iki.elonen.NanoHTTPD;
import okhttp3.Headers;
import okhttp3.OkHttpClient;
import okhttp3.Request;
import tv.engine.PublicHttp;

import java.io.ByteArrayInputStream;
import java.io.FilterInputStream;
import java.io.IOException;
import java.io.InputStream;
import java.lang.ref.WeakReference;
import java.lang.reflect.Method;
import java.nio.charset.StandardCharsets;
import java.security.SecureRandom;
import java.util.HashMap;
import java.util.HexFormat;
import java.util.List;
import java.util.Locale;
import java.util.Map;
import java.util.Set;
import java.util.concurrent.CopyOnWriteArrayList;
import java.util.concurrent.TimeUnit;

public class Proxy extends Spider {
    private static final String PATH = "/proxy/" + HexFormat.of().formatHex(new SecureRandom().generateSeed(24));
    private static final List<WeakReference<Class<?>>> EXTERNAL_PROXIES = new CopyOnWriteArrayList<>();
    private static final Set<String> REQUEST_HEADERS = Set.of(
        "user-agent", "referer", "origin", "accept", "accept-language", "cookie", "authorization",
        "range", "icy-metadata", "cache-control", "pragma");
    private static final OkHttpClient MEDIA_HTTP = PublicHttp.secureBuilder(new OkHttpClient.Builder())
        .connectTimeout(10, TimeUnit.SECONDS)
        .readTimeout(30, TimeUnit.SECONDS)
        .followRedirects(true)
        .followSslRedirects(false)
        .build();
    private static NanoHTTPD server;

    public static void registerExternalProxy(Class<?> proxyClass) {
        if (proxyClass == null || proxyClass == Proxy.class) return;
        for (WeakReference<Class<?>> reference : EXTERNAL_PROXIES) {
            Class<?> existing = reference.get();
            if (existing == null || existing == proxyClass) EXTERNAL_PROXIES.remove(reference);
        }
        EXTERNAL_PROXIES.add(0, new WeakReference<>(proxyClass));
        int port = getPort();
        try {
            tv.engine.ExternalProxyPort.bind(proxyClass, port);
        } catch (Throwable error) {
            System.err.println("[Proxy] External proxy port binding unavailable: " + error.getClass().getSimpleName());
        }
    }

    private static Object[] proxy(Map<String, String> params) throws Exception {
        String action = params.getOrDefault("do", "");
        if ("ck".equals(action)) {
            return new Object[]{200, "text/plain; charset=utf-8", new ByteArrayInputStream("ok".getBytes(StandardCharsets.UTF_8))};
        }
        for (WeakReference<Class<?>> reference : EXTERNAL_PROXIES) {
            Class<?> external = reference.get();
            if (external == null) {
                EXTERNAL_PROXIES.remove(reference);
                continue;
            }
            try {
                Method method = external.getDeclaredMethod("proxy", Map.class);
                method.setAccessible(true);
                Object result = method.invoke(null, params);
                if (result instanceof Object[] arr && arr.length >= 3) return arr;
            } catch (Throwable error) {
                System.err.println("[Proxy] External proxy handler failed: " + error.getClass().getSimpleName());
            }
        }
        return switch (action) {
            case "ali" -> Ali.proxy(params);
            case "bili" -> Bili.proxy(params);
            default -> null;
        };
    }

    public static int getPort() { return startServer().getListeningPort(); }
    public static String getUrl() { return "http://127.0.0.1:" + getPort() + PATH; }

    private static synchronized NanoHTTPD startServer() {
        if (server != null) return server;
        try {
            NanoHTTPD listener = new NanoHTTPD("127.0.0.1", 0) {
                @Override public Response serve(IHTTPSession session) {
                    String uri = session.getUri();
                    String action = session.getParms().getOrDefault("do", "");
                    // Legacy /proxy remains only for SDK control methods. Arbitrary media relay requires the random path.
                    boolean allowedPath = PATH.equals(uri) || "/proxy".equals(uri) && !"proxy".equals(action);
                    if (!allowedPath ||
                        !("127.0.0.1:" + getListeningPort()).equals(session.getHeaders().get("host")) ||
                        session.getMethod() != Method.GET && session.getMethod() != Method.HEAD) {
                        return newFixedLengthResponse(Response.Status.NOT_FOUND, "text/plain", "not found");
                    }
                    InputStream openedBody = null;
                    try {
                        if ("proxy".equals(action)) return serveMedia(session);
                        Object[] result = proxy(session.getParms());
                        if (result == null) return newFixedLengthResponse(Response.Status.NOT_FOUND, "text/plain", "not found");
                        int status = result[0] instanceof Number ? ((Number) result[0]).intValue() : 200;
                        Response.Status code = status == 200 ? Response.Status.OK : Response.Status.lookup(status);
                        if (code == null) code = Response.Status.OK;
                        String mime = result[1] instanceof String s && safeHeaderValue(s) ? s : "application/octet-stream";
                        openedBody = result[2] instanceof InputStream is
                            ? is : new ByteArrayInputStream(String.valueOf(result[2]).getBytes(StandardCharsets.UTF_8));
                        Response response = newFixedLengthResponse(code, mime, openedBody, -1);
                        if (result.length >= 4 && result[3] instanceof Map<?, ?> extraHeaders) {
                            for (Map.Entry<?, ?> entry : extraHeaders.entrySet()) {
                                if (entry.getKey() != null && entry.getValue() != null) {
                                    addSafeHeader(response, String.valueOf(entry.getKey()), String.valueOf(entry.getValue()));
                                }
                            }
                        }
                        return response;
                    } catch (Exception error) {
                        closeQuietly(openedBody);
                        return newFixedLengthResponse(Response.Status.INTERNAL_ERROR, "text/plain", "media unavailable");
                    }
                }

                private Response serveMedia(IHTTPSession session) throws Exception {
                    Map<String, String> params = session.getParms();
                    String url = decode(params.get("url"));
                    PublicHttp.requirePublicUrl(url, false);
                    String headerJson = decode(params.get("header"));
                    Map<String, String> decoded = headerJson.isBlank() ? null : new com.google.gson.Gson().fromJson(
                        headerJson, new com.google.gson.reflect.TypeToken<Map<String, String>>() { }.getType());
                    Map<String, String> headers = new HashMap<>();
                    if (decoded != null) for (Map.Entry<String, String> entry : decoded.entrySet()) {
                        String name = entry.getKey();
                        String value = entry.getValue();
                        if (name != null && value != null && REQUEST_HEADERS.contains(name.toLowerCase(Locale.ROOT)) &&
                                !"range".equalsIgnoreCase(name) && safeHeaderName(name) && safeHeaderValue(value)) {
                            headers.put(name, value);
                        }
                    }
                    String range = session.getHeaders().get("range");
                    if (range != null && safeHeaderValue(range)) headers.put("Range", range);
                    okhttp3.Response upstream = MEDIA_HTTP.newCall(new Request.Builder().url(url).headers(Headers.of(headers)).get().build()).execute();
                    boolean transferred = false;
                    try {
                        String contentType = upstream.header("Content-Type", "application/octet-stream");
                        String mime = safeHeaderValue(contentType) ? contentType : "application/octet-stream";
                        Response.Status status = Response.Status.lookup(upstream.code());
                        if (status == null || upstream.body() == null) {
                            return newFixedLengthResponse(Response.Status.INTERNAL_ERROR, "text/plain", "media unavailable");
                        }
                        InputStream body = new FilterInputStream(upstream.body().byteStream()) {
                            @Override public void close() throws IOException {
                                try { super.close(); } finally { upstream.close(); }
                            }
                        };
                        Response response = newFixedLengthResponse(status, mime, body, upstream.body().contentLength());
                        for (String name : new String[]{"Content-Range", "Accept-Ranges", "ETag", "Last-Modified", "Cache-Control", "Expires", "Content-Disposition"}) {
                            String value = upstream.header(name);
                            if (value != null) addSafeHeader(response, name, value);
                        }
                        transferred = true;
                        return response;
                    } finally {
                        if (!transferred) upstream.close();
                    }
                }
            };
            listener.start(NanoHTTPD.SOCKET_READ_TIMEOUT, true);
            return server = listener;
        } catch (IOException error) {
            throw new IllegalStateException("Cannot start local media proxy", error);
        }
    }

    private static String decode(String value) {
        if (value == null || value.isBlank()) return "";
        String normalized = value.replace(' ', '+');
        byte[] bytes = normalized.indexOf('-') >= 0 || normalized.indexOf('_') >= 0
            ? java.util.Base64.getUrlDecoder().decode(normalized) : java.util.Base64.getDecoder().decode(normalized);
        return new String(bytes, StandardCharsets.UTF_8);
    }

    private static boolean safeHeaderName(String name) {
        return name != null && name.length() <= 128 && name.matches("[A-Za-z0-9!#$%&'*+.^_`|~-]+");
    }

    private static boolean safeHeaderValue(String value) {
        if (value == null || value.length() > 16_384) return false;
        for (int i = 0; i < value.length(); i++) {
            char c = value.charAt(i);
            if (c == '\r' || c == '\n' || c == '\0' || c < 0x20 && c != '\t' || c == 0x7f) return false;
        }
        return true;
    }

    private static void addSafeHeader(NanoHTTPD.Response response, String name, String value) {
        if (!safeHeaderName(name) || !safeHeaderValue(value)) return;
        String lower = name.toLowerCase(Locale.ROOT);
        if (lower.equals("connection") || lower.equals("transfer-encoding") || lower.equals("content-length") || lower.startsWith("proxy-")) return;
        response.addHeader(name, value);
    }

    private static void closeQuietly(InputStream input) {
        if (input == null) return;
        try { input.close(); } catch (IOException ignored) { /* Best-effort cleanup after an already failed response. */ }
    }
}
