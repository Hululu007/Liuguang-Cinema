package tv.engine;

import okhttp3.Dns;
import okhttp3.Headers;
import okhttp3.OkHttpClient;
import okhttp3.Request;
import okhttp3.Response;
import okhttp3.ResponseBody;

import java.io.ByteArrayOutputStream;
import java.io.IOException;
import java.io.InputStream;
import java.net.InetAddress;
import java.net.URI;
import java.net.UnknownHostException;
import java.nio.charset.StandardCharsets;
import java.util.ArrayList;
import java.util.Arrays;
import java.util.List;
import java.util.Locale;
import java.util.Map;
import java.util.concurrent.TimeUnit;
import java.util.concurrent.ConcurrentHashMap;
import com.google.gson.JsonParser;

/** Shared HTTP guards for URLs that originate in spiders or executable resource manifests. */
public final class PublicHttp {
    private static final int MAX_TEXT_BYTES = 8 * 1024 * 1024;
    private record DnsEntry(long expires, List<InetAddress> addresses) { }
    private static final ConcurrentHashMap<String, DnsEntry> DNS_CACHE = new ConcurrentHashMap<>();
    // Only a fixed HTTPS resolver uses platform DNS; site requests always use validated, pinned addresses.
    private static final OkHttpClient DNS_CLIENT = new OkHttpClient.Builder().followRedirects(false).followSslRedirects(false)
        .connectTimeout(2, TimeUnit.SECONDS).readTimeout(3, TimeUnit.SECONDS).callTimeout(4, TimeUnit.SECONDS).build();
    private static final OkHttpClient CLIENT = secureBuilder(new OkHttpClient.Builder())
        .connectTimeout(10, TimeUnit.SECONDS)
        .readTimeout(20, TimeUnit.SECONDS)
        .writeTimeout(20, TimeUnit.SECONDS)
        .build();

    private PublicHttp() { }

    /** Validates syntax and every currently resolved address. The client DNS guard repeats this at connect time. */
    public static URI requirePublicUrl(String value, boolean httpsOnly) throws IOException {
        URI uri = requireHttpUrl(value, httpsOnly);
        lookup(uri.getHost());
        return uri;
    }

    /** Validates URL syntax without resolving DNS; useful before a guarded OkHttp call. */
    public static URI requireHttpUrl(String value, boolean httpsOnly) throws IOException {
        if (value == null || value.length() > 8192) throw new IOException("Invalid HTTP URL length");
        final URI uri;
        try {
            uri = URI.create(value.trim());
        } catch (IllegalArgumentException invalid) {
            throw new IOException("Invalid HTTP URL", invalid);
        }
        String scheme = uri.getScheme();
        if (scheme == null || !("http".equalsIgnoreCase(scheme) || "https".equalsIgnoreCase(scheme)) ||
                httpsOnly && !"https".equalsIgnoreCase(scheme) || uri.getHost() == null ||
                uri.getRawUserInfo() != null || uri.getRawFragment() != null || uri.getRawQuery() != null && containsControl(uri.getRawQuery()) ||
                uri.getPort() < -1 || uri.getPort() == 0 || containsControl(uri.getRawPath())) {
            throw new IOException(httpsOnly ? "A public HTTPS URL is required" : "A public HTTP(S) URL is required");
        }
        return uri;
    }

    private static boolean containsControl(String value) {
        if (value == null) return false;
        for (int i = 0; i < value.length(); i++) if (value.charAt(i) < 0x20 || value.charAt(i) == 0x7f) return true;
        return false;
    }

    /** Installs public-address DNS validation and revalidates every redirect target. */
    public static OkHttpClient.Builder secureBuilder(OkHttpClient.Builder builder) {
        return builder.dns(PublicHttp::lookup).addNetworkInterceptor(chain -> {
            Request request = chain.request();
            Request initial = chain.call().request();
            requireHttpUrl(request.url().toString(), false);
            if (initial.url().isHttps() && !request.url().isHttps()) {
                throw new IOException("HTTPS redirect to an insecure destination");
            }
            if (!sameOrigin(initial, request)) {
                Request.Builder scoped = request.newBuilder();
                for (String name : request.headers().names()) {
                    switch (name.toLowerCase(Locale.ROOT)) {
                        case "host", "connection", "accept-encoding", "user-agent", "accept", "range" -> { }
                        default -> scoped.removeHeader(name);
                    }
                }
                request = scoped.build();
            }
            return chain.proceed(request);
        });
    }

    private static boolean sameOrigin(Request left, Request right) {
        return left.url().scheme().equals(right.url().scheme()) &&
            left.url().host().equals(right.url().host()) && left.url().port() == right.url().port();
    }

    private static List<InetAddress> lookup(String hostname) throws UnknownHostException {
        if (hostname == null || hostname.isBlank() || hostname.length() > 253) throw new UnknownHostException("Invalid host");
        InetAddress[] resolved = InetAddress.getAllByName(hostname);
        if (resolved.length == 0) throw new UnknownHostException("Host did not resolve");
        if (Boolean.getBoolean("tv.engine.allowLoopbackHttp") && Arrays.stream(resolved).allMatch(InetAddress::isLoopbackAddress))
            return List.copyOf(Arrays.asList(resolved));
        if (needsPublicDnsFallback(hostname, Arrays.asList(resolved))) {
            try { return resolvePublicDns(hostname); }
            catch (IOException failure) {
                UnknownHostException invalid = new UnknownHostException("The encrypted resolver did not return a verified public address");
                invalid.initCause(failure);
                throw invalid;
            }
        }
        List<InetAddress> result = new ArrayList<>(resolved.length);
        for (InetAddress address : resolved) {
            if (!isPublicAddress(address)) throw new UnknownHostException("Non-public HTTP destination is blocked");
            result.add(address);
        }
        return List.copyOf(result);
    }

    static boolean needsPublicDnsFallback(String host, List<InetAddress> addresses) {
        if (host == null || host.matches("[0-9.]+") || host.contains(":") || !host.contains(".") ||
            host.endsWith(".local") || host.endsWith(".lan") || host.endsWith(".internal") || host.endsWith(".home.arpa")) return false;
        return addresses.stream().anyMatch(PublicHttp::isFakeDnsAddress) &&
            addresses.stream().allMatch(address -> isPublicAddress(address) || isFakeDnsAddress(address));
    }

    private static boolean isFakeDnsAddress(InetAddress address) {
        byte[] bytes = address.getAddress();
        if (bytes.length == 16 && isIpv4Mapped(bytes)) bytes = Arrays.copyOfRange(bytes, 12, 16);
        return bytes.length == 4 && (bytes[0] & 255) == 198 && ((bytes[1] & 255) == 18 || (bytes[1] & 255) == 19);
    }

    private static List<InetAddress> resolvePublicDns(String host) throws IOException {
        String key = host.toLowerCase(Locale.ROOT);
        DnsEntry cached = DNS_CACHE.get(key);
        if (cached != null && cached.expires() > System.nanoTime()) return cached.addresses();
        Request request = new Request.Builder().url("https://dns.alidns.com/resolve?name=" +
            java.net.URLEncoder.encode(host, StandardCharsets.UTF_8) + "&type=A").header("Accept", "application/dns-json").build();
        final List<InetAddress> result;
        try (Response response = DNS_CLIENT.newCall(request).execute()) {
            if (!response.isSuccessful() || response.body() == null) throw new IOException("Encrypted DNS request failed");
            result = parsePublicDns(readBoundedString(response.body(), 64 * 1024), host);
        }
        if (DNS_CACHE.size() >= 128) DNS_CACHE.keySet().stream().limit(32).forEach(DNS_CACHE::remove);
        DNS_CACHE.put(key, new DnsEntry(System.nanoTime() + TimeUnit.MINUTES.toNanos(1), result));
        return result;
    }

    static List<InetAddress> parsePublicDns(String json, String host) throws IOException {
        try {
            var root = JsonParser.parseString(json).getAsJsonObject();
            if (!root.has("Status") || root.get("Status").getAsInt() != 0) throw new IOException("Encrypted DNS returned an error");
            boolean questionMatches = false;
            var questionNode = root.get("Question");
            Iterable<com.google.gson.JsonElement> questions = questionNode.isJsonObject() ? List.of(questionNode) : questionNode.getAsJsonArray();
            for (var question : questions) {
                var name = question.getAsJsonObject().get("name").getAsString().replaceFirst("\\.$", "");
                if (host.replaceFirst("\\.$", "").equalsIgnoreCase(name)) questionMatches = true;
            }
            if (!questionMatches) throw new IOException("Encrypted DNS question mismatch");
            var addresses = new ArrayList<InetAddress>();
            for (var answer : root.getAsJsonArray("Answer")) {
                var entry = answer.getAsJsonObject();
                if (entry.get("type").getAsInt() != 1) continue;
                String value = entry.get("data").getAsString();
                if (!value.matches("[0-9]{1,3}(?:\\.[0-9]{1,3}){3}")) throw new IOException("Invalid encrypted DNS address");
                InetAddress address = InetAddress.getByName(value);
                if (!isPublicAddress(address)) throw new IOException("Non-public encrypted DNS answer is blocked");
                if (!addresses.contains(address)) addresses.add(address);
            }
            if (addresses.isEmpty()) throw new IOException("Encrypted DNS returned no IPv4 addresses");
            return List.copyOf(addresses);
        } catch (RuntimeException invalid) { throw new IOException("Invalid encrypted DNS response", invalid); }
    }

    public static boolean isPublicAddress(InetAddress address) {
        byte[] bytes = address.getAddress();
        if (bytes.length == 16 && isIpv4Mapped(bytes)) bytes = Arrays.copyOfRange(bytes, 12, 16);
        if (bytes.length == 4) return isPublicIpv4(bytes);
        if (bytes.length != 16) return false;
        // Only IPv6 global unicast is accepted; loopback, ULA, link-local, multicast and mapped forms are excluded.
        if ((bytes[0] & 0xe0) != 0x20) return false;
        return !(bytes[0] == 0x20 && bytes[1] == 0x01 && bytes[2] == 0x0d && (bytes[3] & 0xff) == 0xb8);
    }

    private static boolean isIpv4Mapped(byte[] bytes) {
        for (int i = 0; i < 10; i++) if (bytes[i] != 0) return false;
        return (bytes[10] & 0xff) == 0xff && (bytes[11] & 0xff) == 0xff;
    }

    private static boolean isPublicIpv4(byte[] bytes) {
        int a = Byte.toUnsignedInt(bytes[0]);
        int b = Byte.toUnsignedInt(bytes[1]);
        int c = Byte.toUnsignedInt(bytes[2]);
        if (a == 0 || a == 10 || a == 127 || a >= 224) return false;
        if (a == 100 && b >= 64 && b <= 127) return false;
        if (a == 169 && b == 254) return false;
        if (a == 172 && b >= 16 && b <= 31) return false;
        if (a == 192 && b == 168) return false;
        if (a == 192 && b == 0 && (c == 0 || c == 2)) return false;
        if (a == 198 && (b == 18 || b == 19 || b == 51 && c == 100)) return false;
        return a != 203 || b != 0 || c != 113;
    }

    public static String string(String url, Map<String, String> headers) throws IOException {
        requirePublicUrl(url, false);
        Request.Builder request = new Request.Builder().url(url);
        if (headers != null) request.headers(Headers.of(headers));
        try (Response response = CLIENT.newCall(request.get().build()).execute()) {
            if (!response.isSuccessful() || response.body() == null) throw new IOException("HTTP " + response.code());
            return readBoundedString(response.body(), MAX_TEXT_BYTES);
        }
    }

    public static String readBoundedString(ResponseBody body, int limit) throws IOException {
        long declared = body.contentLength();
        if (declared > limit) throw new IOException("HTTP response exceeds size limit");
        byte[] bytes;
        try (InputStream input = body.byteStream(); ByteArrayOutputStream output = new ByteArrayOutputStream()) {
            byte[] buffer = new byte[8192];
            int read;
            int total = 0;
            while ((read = input.read(buffer, 0, Math.min(buffer.length, limit + 1 - total))) != -1) {
                if (read == 0) continue;
                total += read;
                if (total > limit) throw new IOException("HTTP response exceeds size limit");
                output.write(buffer, 0, read);
            }
            bytes = output.toByteArray();
        }
        java.nio.charset.Charset charset = body.contentType() == null ? StandardCharsets.UTF_8 : body.contentType().charset(StandardCharsets.UTF_8);
        if (bytes.length >= 3 && (bytes[0] & 0xff) == 0xef && (bytes[1] & 0xff) == 0xbb && (bytes[2] & 0xff) == 0xbf) {
            return new String(bytes, 3, bytes.length - 3, StandardCharsets.UTF_8);
        }
        return new String(bytes, charset);
    }
}
