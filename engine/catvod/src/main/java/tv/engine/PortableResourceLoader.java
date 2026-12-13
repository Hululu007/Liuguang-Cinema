package tv.engine;

import com.google.gson.JsonObject;
import com.google.gson.JsonParser;
import com.googlecode.d2j.Method;
import com.googlecode.d2j.reader.DexFileReader;
import com.googlecode.d2j.reader.Op;
import com.googlecode.d2j.visitors.DexClassVisitor;
import com.googlecode.d2j.visitors.DexCodeVisitor;
import com.googlecode.d2j.visitors.DexFileVisitor;
import com.googlecode.d2j.visitors.DexMethodVisitor;
import okhttp3.OkHttpClient;
import okhttp3.Request;

import java.io.File;
import java.io.IOException;
import java.io.InputStream;
import java.nio.charset.StandardCharsets;
import java.nio.file.AtomicMoveNotSupportedException;
import java.nio.file.Files;
import java.nio.file.Path;
import java.nio.file.StandardCopyOption;
import java.security.MessageDigest;
import java.util.ArrayList;
import java.util.HexFormat;
import java.util.LinkedHashSet;
import java.util.List;
import java.util.Locale;
import java.util.Set;
import java.util.zip.ZipFile;

/** Resolves the public resource manifest declared by a recognized AMNS wrapper without executing wrapper code. */
final class PortableResourceLoader {
    record Descriptor(List<String> manifests, String userAgent) { }
    record ResolvedResource(File file, PortableDexUnpacker.Payload payload) { }
    private record Pin(String url, String algorithm, String digest) { }
    private static final int LIMIT = 32 * 1024 * 1024;

    static Descriptor describe(File archive) throws IOException {
        try (var zip = new ZipFile(archive)) {
            var entry = zip.getEntry("classes.dex");
            if (entry == null) return null;
            var markers = new LinkedHashSet<String>();
            for (var entries = zip.entries(); entries.hasMoreElements();) {
                String name = entries.nextElement().getName();
                ArchiveSafety.validateEntryName(name);
                if (name.matches("assets/[A-Za-z0-9_-]{1,80}\\.bin")) markers.add(name.substring(7, name.length() - 4));
            }
            if (markers.isEmpty() || markers.size() > 8) return null;
            byte[] dex = ArchiveSafety.readEntry(zip, entry, LIMIT);
            var reader = new DexFileReader(dex);
            if (!reader.getClassNames().contains("Lcom/github/catvod/spider/NativeAmns;")) return null;
            var manifestMethods = new ArrayList<List<String>>();
            reader.accept(new DexFileVisitor() {
                @Override public DexClassVisitor visit(int access, String name, String parent, String[] interfaces) {
                    return new DexClassVisitor() {
                        @Override public DexMethodVisitor visitMethod(int flags, Method method) {
                            if ((flags & 8) == 0 || !method.getReturnType().equals("Lorg/json/JSONObject;")) return null;
                            var constants = new ArrayList<String>();
                            manifestMethods.add(constants);
                            return new DexMethodVisitor() {
                                @Override public DexCodeVisitor visitCode() {
                                    return new DexCodeVisitor() {
                                        @Override public void visitConstStmt(Op op, int register, Object value) {
                                            if (value instanceof String text && text.length() <= 4096) constants.add(text);
                                        }
                                    };
                                }
                            };
                        }
                    };
                }
            }, DexFileReader.SKIP_DEBUG | DexFileReader.SKIP_ANNOTATION);
            Descriptor result = null;
            for (var constants : manifestMethods) for (String marker : markers) {
                if (!constants.contains(marker + ".jar") || !constants.contains("User-Agent")) continue;
                var urls = new LinkedHashSet<String>();
                String userAgent = constants.stream().filter(s -> s.startsWith("Mozilla/")).findFirst().orElse("");
                if (userAgent.isEmpty()) continue;
                for (String value : constants) if (httpLocation(value) && value.endsWith("/")) urls.add(value + marker);
                if (urls.isEmpty() || urls.size() > 4) continue;
                Descriptor candidate = new Descriptor(List.copyOf(urls), userAgent);
                if (result != null && !result.equals(candidate)) throw new IOException("Ambiguous portable resource metadata");
                result = candidate;
            }
            if (result == null) throw new IOException("Portable resource wrapper metadata is not supported");
            return result;
        } catch (RuntimeException malformed) {
            throw new IOException("Invalid portable resource wrapper metadata", malformed);
        }
    }

    static File resolve(File archive, File cache, OkHttpClient http) throws IOException {
        return resolveWithPayload(archive, cache, http).file();
    }

    static ResolvedResource resolveWithPayload(File archive, File cache, OkHttpClient http) throws IOException {
        Descriptor descriptor = describe(archive);
        if (descriptor == null) return new ResolvedResource(archive, null);
        Files.createDirectories(cache.toPath());
        IOException failure = null;
        for (String endpoint : descriptor.manifests()) {
            try {
                PublicHttp.requireHttpUrl(endpoint, true);
                byte[] manifest = download(http, endpoint, descriptor.userAgent(), 64 * 1024);
                JsonObject root = JsonParser.parseString(new String(manifest, StandardCharsets.UTF_8)).getAsJsonObject();
                Pin pin = pin(root);
                File target = new File(cache, pin.algorithm().toLowerCase(Locale.ROOT).replace("-", "") + "-" + pin.digest() + ".jar");
                if (target.isFile() && target.length() <= LIMIT && digest(target, pin.algorithm()).equals(pin.digest())) {
                    try {
                        return new ResolvedResource(target, validate(target));
                    } catch (IOException invalidCachedResource) {
                        System.err.println("[PortableResourceLoader] Replacing invalid cached resource");
                    }
                }
                byte[] bytes = download(http, pin.url(), descriptor.userAgent(), LIMIT);
                if (!digest(bytes, pin.algorithm()).equals(pin.digest())) throw new IOException("Portable resource checksum mismatch");
                Path temporary = Files.createTempFile(cache.toPath(), "resource-", ".tmp");
                File published = target;
                try {
                    Files.write(temporary, bytes);
                    PortableDexUnpacker.Payload payload = validate(temporary.toFile());
                    try {
                        moveReplace(temporary, target.toPath());
                    } catch (java.nio.file.FileSystemException locked) {
                        published = new File(cache, target.getName().replaceFirst("\\.jar$", "") + "-" + Long.toUnsignedString(System.nanoTime(), 16) + ".jar");
                        Files.move(temporary, published.toPath());
                    }
                    return new ResolvedResource(published, payload);
                } finally {
                    Files.deleteIfExists(temporary);
                }
            } catch (IOException error) {
                failure = error;
            } catch (RuntimeException malformed) {
                failure = new IOException("Invalid portable resource manifest", malformed);
            }
        }
        throw failure == null ? new IOException("Portable resource manifest unavailable") : failure;
    }

    private static Pin pin(JsonObject root) throws IOException {
        if (root == null || !root.has("url")) throw new IOException("Invalid portable resource manifest");
        String url = root.get("url").getAsString();
        if (!httpLocation(url)) throw new IOException("Portable resources require public HTTPS URLs");
        if (root.has("sha256")) {
            String sha256 = root.get("sha256").getAsString().toLowerCase(Locale.ROOT);
            if (!sha256.matches("[0-9a-f]{64}")) throw new IOException("Invalid portable SHA-256");
            return new Pin(url, "SHA-256", sha256);
        }
        String md5 = root.get("md5").getAsString().toLowerCase(Locale.ROOT);
        if (!md5.matches("[0-9a-f]{32}")) throw new IOException("Invalid portable resource digest");
        // Legacy AMNS manifests pin MD5; HTTPS, actual-stream limits and DEX integrity checks remain mandatory.
        return new Pin(url, "MD5", md5);
    }

    private static void moveReplace(Path source, Path target) throws IOException {
        try {
            Files.move(source, target, StandardCopyOption.REPLACE_EXISTING, StandardCopyOption.ATOMIC_MOVE);
        } catch (AtomicMoveNotSupportedException unsupported) {
            Files.move(source, target, StandardCopyOption.REPLACE_EXISTING);
        }
    }

    private static PortableDexUnpacker.Payload validate(File file) throws IOException {
        ArchiveSafety.validateArchive(file);
        try (var zip = new ZipFile(file)) {
            PortableDexUnpacker.Payload payload = PortableDexUnpacker.unpackPayload(zip);
            if (payload == null) throw new IOException("Portable resource contains no recognized payload");
            return payload;
        }
    }

    private static String digest(File file, String algorithm) throws IOException {
        try {
            MessageDigest digest = MessageDigest.getInstance(algorithm);
            try (InputStream input = Files.newInputStream(file.toPath())) {
                byte[] buffer = new byte[16_384];
                int read;
                long total = 0;
                while ((read = input.read(buffer)) != -1) {
                    total += read;
                    if (total > LIMIT) throw new IOException("Portable resource exceeds size limit");
                    digest.update(buffer, 0, read);
                }
            }
            return HexFormat.of().formatHex(digest.digest());
        } catch (java.security.NoSuchAlgorithmException impossible) {
            throw new IOException(impossible);
        }
    }

    private static String digest(byte[] bytes, String algorithm) throws IOException {
        try {
            return HexFormat.of().formatHex(MessageDigest.getInstance(algorithm).digest(bytes));
        } catch (java.security.NoSuchAlgorithmException impossible) {
            throw new IOException(impossible);
        }
    }

    private static byte[] download(OkHttpClient http, String url, String userAgent, int limit) throws IOException {
        PublicHttp.requireHttpUrl(url, true);
        var request = new Request.Builder().url(url).header("User-Agent", userAgent).get().build();
        try (var response = http.newCall(request).execute()) {
            if (!response.isSuccessful() || response.body() == null) throw new IOException("Portable resource HTTP status " + response.code());
            if (response.body().contentLength() > limit) throw new IOException("Portable resource exceeds size limit");
            try (var input = response.body().byteStream()) {
                byte[] bytes = input.readNBytes(limit + 1);
                if (bytes.length > limit) throw new IOException("Portable resource exceeds size limit");
                return bytes;
            }
        }
    }

    private static boolean httpLocation(String text) {
        try {
            PublicHttp.requireHttpUrl(text, true);
            return true;
        } catch (IOException invalid) {
            return false;
        }
    }
}
