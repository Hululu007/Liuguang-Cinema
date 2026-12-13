package tv.engine;

import android.content.Context;
import com.github.catvod.spider.Proxy;
import com.googlecode.d2j.dex.Dex2jar;
import okhttp3.OkHttpClient;
import okhttp3.Request;
import okhttp3.Response;

import java.io.ByteArrayOutputStream;
import java.io.File;
import java.io.FileOutputStream;
import java.io.IOException;
import java.io.InputStream;
import java.lang.reflect.InvocationTargetException;
import java.lang.reflect.Method;
import java.net.URI;
import java.net.URL;
import java.net.URLClassLoader;
import java.nio.charset.StandardCharsets;
import java.nio.file.Files;
import java.nio.file.Path;
import java.nio.file.StandardCopyOption;
import java.security.MessageDigest;
import java.util.ArrayList;
import java.util.Enumeration;
import java.util.HashMap;
import java.util.HashSet;
import java.util.HexFormat;
import java.util.List;
import java.util.Locale;
import java.util.Map;
import java.util.Set;
import java.util.concurrent.ConcurrentHashMap;
import java.util.concurrent.TimeUnit;
import java.util.zip.ZipEntry;
import java.util.zip.ZipFile;
import java.util.zip.ZipOutputStream;

/**
 * Dynamically downloads, DEX-to-JVM translates (via Apache-2.0 dex2jar), caches,
 * and loads external Android TVBox spider JARs in isolated child-first ClassLoaders.
 */
final class ExternalJarLoader {
    private static final long MAX_JAR_BYTES = 32L * 1024 * 1024;
    private static final long RAW_ORIGIN_TTL_MS = TimeUnit.HOURS.toMillis(24);
    private static final long TMP_STALE_MS = TimeUnit.MINUTES.toMillis(5);
    private static final int MAX_LOADED_JARS = 12;
    private static final int MAX_CACHED_JVM_JARS = 32;
    private static final long MAX_CACHED_JVM_BYTES = 256L * 1024 * 1024;
    private static final String CONVERSION_RUNTIME_ID = conversionRuntimeId();
    private static final String[] GITHUB_MIRRORS = {
        "https://gh-proxy.com/",
        "https://cdn.gh-proxy.org/",
        "https://edgeone.gh-proxy.org/",
        "https://gh-proxy.org/",
        "https://ghfast.top/"
    };

    private static final OkHttpClient HTTP = PublicHttp.secureBuilder(new OkHttpClient.Builder())
        .connectTimeout(15, TimeUnit.SECONDS)
        .readTimeout(45, TimeUnit.SECONDS)
        .followRedirects(true)
        .followSslRedirects(false)
        .build();

    private static final Object[] JAR_LOCKS = new Object[64];
    static {
        for (int i = 0; i < JAR_LOCKS.length; i++) JAR_LOCKS[i] = new Object();
    }

    private final File cacheRoot;
    private final DesktopApplication app;
    private final Map<String, LoadedJar> loadedJars = new ConcurrentHashMap<>();

    ExternalJarLoader(DesktopApplication app) {
        this.app = app;
        this.cacheRoot = new File(app.getFilesDir(), "jar-cache");
        new File(cacheRoot, "raw").mkdirs();
        new File(cacheRoot, "raw-origin").mkdirs();
        new File(cacheRoot, "jvm").mkdirs();
        pruneCachesOnStartup();
    }

    private void pruneCachesOnStartup() {
        pruneDirectory(new File(cacheRoot, "raw"), 24, MAX_CACHED_JVM_BYTES);
        pruneDirectory(new File(cacheRoot, "raw-origin"), 32, MAX_CACHED_JVM_BYTES);
        pruneDirectory(new File(cacheRoot, "jvm"), MAX_CACHED_JVM_JARS, MAX_CACHED_JVM_BYTES);
        pruneDirectory(new File(cacheRoot, "portable-resources"), 16, MAX_CACHED_JVM_BYTES);
        pruneDirectory(new File(cacheRoot, "guarded"), MAX_CACHED_JVM_JARS, MAX_CACHED_JVM_BYTES);
    }

    private static void pruneDirectory(File dir, int maxCount, long maxBytes) {
        long staleBefore = System.currentTimeMillis() - TMP_STALE_MS;
        File[] files = dir.listFiles();
        if (files == null) return;
        for (File file : files) {
            if (file.isFile() && file.getName().endsWith(".tmp") && file.lastModified() < staleBefore) file.delete();
        }
        File[] jars = dir.listFiles((parent, name) -> name.endsWith(".jar"));
        if (jars == null) return;
        java.util.Arrays.sort(jars, java.util.Comparator.comparingLong(File::lastModified));
        long totalBytes = 0;
        for (File jar : jars) totalBytes += jar.length();
        int remaining = jars.length;
        for (File jar : jars) {
            if (remaining <= maxCount && totalBytes <= maxBytes) break;
            long length = jar.length();
            if (jar.delete()) {
                totalBytes -= length;
                remaining--;
            }
        }
    }

    ReflectiveSpider createSpider(String jarSpec, String api) throws Exception {
        LoadedJar jar = loadJar(jarSpec);
        boolean owned = true;
        try {
            Class<?> spiderClass = jar.resolveSpiderClass(api);
            if (spiderClass == null) throw new ClassNotFoundException("Spider class not found in external jar for " + api);
            Object instance = spiderClass.getDeclaredConstructor().newInstance();
            ReflectiveSpider spider = new ReflectiveSpider(instance, jar);
            owned = false;
            return spider;
        } finally {
            if (owned) jar.release();
        }
    }

    private LoadedJar loadJar(String rawSpec) throws Exception {
        ParsedSpec spec = parseSpec(rawSpec);
        String cacheKey = sha256Hex(spec.url + "|" + spec.algorithm + "|" + spec.digest);
        while (true) {
            LoadedJar existing = loadedJars.get(cacheKey);
            if (existing != null) {
                if (existing.retain()) {
                    existing.touch();
                    return existing;
                }
                loadedJars.remove(cacheKey, existing);
            }

            synchronized (JAR_LOCKS[(cacheKey.hashCode() & Integer.MAX_VALUE) % JAR_LOCKS.length]) {
                existing = loadedJars.get(cacheKey);
                if (existing != null) {
                    if (existing.retain()) {
                        existing.touch();
                        return existing;
                    }
                    loadedJars.remove(cacheKey, existing);
                    continue;
                }

                File rawFile = obtainRawJar(spec, cacheKey);
                ArchiveSafety.validateArchive(rawFile);
                PortableResourceLoader.ResolvedResource resolved = PortableResourceLoader.resolveWithPayload(
                    rawFile, new File(cacheRoot, "portable-resources"), HTTP);
                File resource = resolved.file();
                File jvmJar = materializeArchive(resource, resource.equals(rawFile) ? null : rawFile, resolved.payload(), true);
                jvmJar = AdapterBytecodePolicy.prepare(jvmJar,new File(cacheRoot,"guarded"),CONVERSION_RUNTIME_ID);
                Set<String> classNames = indexSpiderClasses(jvmJar);

                SpiderClassLoader loader = new SpiderClassLoader(
                    new URL[]{jvmJar.toURI().toURL()}, ExternalJarLoader.class.getClassLoader());
                boolean registered = false;
                try {
                    ClassLoader previous = Thread.currentThread().getContextClassLoader();
                    Thread.currentThread().setContextClassLoader(loader);
                    try {
                        tryInitExternalJar(loader);
                        tryRegisterExternalProxy(loader);
                    } finally {
                        Thread.currentThread().setContextClassLoader(previous);
                    }
                    LoadedJar loaded = new LoadedJar(loader, classNames);
                    loadedJars.put(cacheKey, loaded);
                    registered = true;
                    evictLoadedJarsIfNeeded(cacheKey);
                    return loaded;
                } finally {
                    if (!registered) {
                        try { loader.close(); } catch (IOException closeFailure) { System.err.println("[ExternalJarLoader] Loader cleanup failed: " + closeFailure.getClass().getSimpleName()); }
                    }
                }
            }
        }
    }

    private void evictLoadedJarsIfNeeded(String keepKey) {
        if (loadedJars.size() <= MAX_LOADED_JARS) return;
        List<Map.Entry<String, LoadedJar>> entries = new ArrayList<>();
        for (Map.Entry<String, LoadedJar> entry : loadedJars.entrySet()) {
            if (!entry.getKey().equals(keepKey)) entries.add(entry);
        }
        entries.sort(java.util.Comparator.comparingLong(e -> e.getValue().lastAccessNanos));
        int toRemove = loadedJars.size() - MAX_LOADED_JARS;
        for (int i = 0; i < entries.size() && i < toRemove; i++) {
            Map.Entry<String, LoadedJar> victim = entries.get(i);
            if (loadedJars.remove(victim.getKey(), victim.getValue())) victim.getValue().retire();
        }
    }

    private void tryInitExternalJar(ClassLoader loader) throws Exception {
        String name = "com.github.catvod.spider.Init";
        // Init is the SDK entry point. Renamed InitOrigin/AwInit implementation
        // classes are not startup contracts: guessing them can start Android-only
        // Go downloaders, port scans and UI retry loops before any spider is used.
        final Class<?> initClass;
        try { initClass = loader.loadClass(name); }
        catch (ClassNotFoundException optionalInitializer) { return; }
        try {
            Method init = initClass.getDeclaredMethod("init", Context.class);
            init.setAccessible(true);
            init.invoke(null, app);
            return;
        } catch (NoSuchMethodException alternateSignature) {
            // Try the Android Application signature below.
        }
        try {
            Method init = initClass.getDeclaredMethod("init", android.app.Application.class);
            init.setAccessible(true);
            init.invoke(null, app);
        } catch (NoSuchMethodException noInitializer) {
            // A spider without a static initializer needs no setup here.
        }
    }

    private void tryRegisterExternalProxy(ClassLoader loader) throws IOException {
        try {
            String name = loader instanceof URLClassLoader urls &&
                    urls.findResource("com/github/catvod/spider/ProxyOrigin.class") != null &&
                    urls.findResource("com/github/catvod/spider/Proxy.class") == null
                    ? "com.github.catvod.spider.ProxyOrigin" : "com.github.catvod.spider.Proxy";
            Class<?> proxyClass = loader.loadClass(name);
            Proxy.registerExternalProxy(proxyClass);
        } catch (ClassNotFoundException optionalProxy) {
            // External proxies are optional.
        } catch (Throwable error) {
            throw new IOException("External proxy registration failed", error);
        }
    }

    private File obtainRawJar(ParsedSpec spec, String cacheKey) throws IOException {
        if (spec.url.regionMatches(true, 0, "file:", 0, 5)) {
            final File local;
            try { local = new File(URI.create(spec.url)); }
            catch (IllegalArgumentException invalid) { throw new IOException("Invalid local spider JAR URI", invalid); }
            String repositoryRoot = System.getenv("TV_REPOSITORY_ROOT");
            if (!Boolean.getBoolean("tv.engine.allowLocalJars") &&
                (repositoryRoot == null || !isManagedLocalFile(local, new File(repositoryRoot))))
                throw new IOException("Local spider JAR must belong to a repository imported by the desktop host");
            if (!local.isFile()) throw new IOException("Local spider jar not found");
            if (!matchesChecksum(spec, local)) throw new IOException("Local spider JAR checksum does not match the source configuration");
            return local;
        }
        PublicHttp.requirePublicUrl(spec.url, true);
        boolean hasDigest = !spec.digest.isEmpty();
        File cached = new File(new File(cacheRoot, hasDigest ? "raw" : "raw-origin"), cacheKey + ".jar");
        File etagFile = hasDigest ? null : new File(cached.getParentFile(), cacheKey + ".etag");
        boolean cachedUsable = cached.isFile() && cached.length() > 128;
        if (cachedUsable) {
            if (hasDigest) {
                if (matchesChecksum(spec, cached)) {
                    return cached;
                }
                cachedUsable = false;
            } else if (System.currentTimeMillis() - cached.lastModified() < RAW_ORIGIN_TTL_MS) {
                return cached;
            }
        }
        String cachedEtag = null;
        if (cachedUsable && etagFile != null && etagFile.isFile()) {
            try { cachedEtag = Files.readString(etagFile.toPath(), StandardCharsets.UTF_8).trim(); }
            catch (IOException ignored) { cachedEtag = null; }
        }
        List<String> candidates = buildDownloadCandidates(spec);
        IOException lastError = null;
        for (String candidate : candidates) {
            try {
                PublicHttp.requirePublicUrl(candidate, true);
                DownloadResult downloaded = downloadBytes(candidate, cachedUsable ? cachedEtag : null);
                if (downloaded.notModified && cachedUsable) {
                    cached.setLastModified(System.currentTimeMillis());
                    return cached;
                }
                byte[] bytes = downloaded.bytes;
                if (!isZipArchive(bytes)) {
                    throw new IOException("Downloaded spider is not a valid JAR/ZIP archive: " + candidate);
                }
                if (hasDigest && !spec.digest.equalsIgnoreCase(digestBytes(spec.algorithm, bytes)))
                    throw new IOException("Spider JAR checksum does not match the source configuration");
                File tmp = new File(cached.getParentFile(), cached.getName() + "." + System.nanoTime() + ".tmp");
                File published = cached;
                try {
                    Files.write(tmp.toPath(), bytes);
                    try {
                        Files.move(tmp.toPath(), cached.toPath(), StandardCopyOption.REPLACE_EXISTING);
                    } catch (java.nio.file.FileSystemException locked) {
                        // A running URLClassLoader can pin the previous raw JAR on Windows. Publish a complete generation instead.
                        published = new File(cached.getParentFile(), cacheKey + "-" + Long.toUnsignedString(System.nanoTime(), 16) + ".jar");
                        Files.move(tmp.toPath(), published.toPath());
                    }
                } finally {
                    Files.deleteIfExists(tmp.toPath());
                }
                if (etagFile != null) {
                    try {
                        if (downloaded.etag != null && !downloaded.etag.isEmpty()) {
                            Files.writeString(etagFile.toPath(), downloaded.etag, StandardCharsets.UTF_8);
                        } else {
                            Files.deleteIfExists(etagFile.toPath());
                        }
                    } catch (IOException metadataFailure) {
                        System.err.println("[ExternalJarLoader] ETag metadata update failed: " + metadataFailure.getClass().getSimpleName());
                    }
                }
                pruneDirectory(cached.getParentFile(), hasDigest ? 24 : 32, MAX_CACHED_JVM_BYTES);
                return published;
            } catch (IOException ex) {
                lastError = ex;
            }
        }
        if (cachedUsable) {
            return cached;
        }
        throw lastError != null ? lastError : new IOException("Failed to download spider jar: " + spec.url);
    }

    static boolean isManagedLocalFile(File file, File root) {
        try {
            var base = root.toPath().toRealPath();
            var path = file.toPath().toRealPath();
            if (!path.startsWith(base) || path.equals(base) || !Files.isRegularFile(path)) return false;
            for (var current = file.toPath().toAbsolutePath().normalize(); current != null && current.startsWith(root.toPath().toAbsolutePath().normalize()); current = current.getParent())
                if (Files.isSymbolicLink(current)) return false;
            return true;
        } catch (IOException invalid) { return false; }
    }

    private static List<String> buildDownloadCandidates(ParsedSpec spec) {
        List<String> list = new ArrayList<>();
        list.add(spec.url);
        String lower = spec.url.toLowerCase(Locale.ROOT);
        if ("SHA-256".equals(spec.algorithm) &&
                (lower.startsWith("https://raw.githubusercontent.com/") || lower.startsWith("https://github.com/"))) {
            for (String mirror : GITHUB_MIRRORS) {
                list.add(mirror + spec.url);
            }
        }
        return list;
    }

    private static boolean matchesChecksum(ParsedSpec spec, File file) throws IOException {
        if (file.length() > MAX_JAR_BYTES) return false;
        return spec.digest.isEmpty() || spec.digest.equalsIgnoreCase(digestFile(spec.algorithm, file));
    }

    private static void validateArchive(File file) throws IOException {
        ArchiveSafety.validateArchive(file);
    }

    private record DownloadResult(byte[] bytes, String etag, boolean notModified) { }

    private static DownloadResult downloadBytes(String url, String ifNoneMatch) throws IOException {
        Request.Builder builder = new Request.Builder()
            .url(url)
            .header("User-Agent", "okhttp/4.12.0");
        if (ifNoneMatch != null && !ifNoneMatch.isEmpty()) {
            builder.header("If-None-Match", ifNoneMatch);
        }
        try (Response response = HTTP.newCall(builder.build()).execute()) {
            if (response.code() == 304) {
                return new DownloadResult(null, ifNoneMatch, true);
            }
            if (!response.isSuccessful() || response.body() == null) {
                throw new IOException("HTTP " + response.code() + " downloading " + url);
            }
            long len = response.body().contentLength();
            if (len > MAX_JAR_BYTES) throw new IOException("Spider JAR exceeds 32 MB limit");
            String etag = response.header("ETag");
            try (InputStream in = response.body().byteStream();
                 ByteArrayOutputStream out = new ByteArrayOutputStream()) {
                byte[] buf = new byte[16384];
                int read;
                long total = 0;
                while ((read = in.read(buf)) != -1) {
                    total += read;
                    if (total > MAX_JAR_BYTES) throw new IOException("Spider JAR exceeds 32 MB limit");
                    out.write(buf, 0, read);
                }
                return new DownloadResult(out.toByteArray(), etag, false);
            }
        }
    }

    File materializeArchive(File rawFile, File wrapperResources) throws IOException {
        return materializeArchive(rawFile, wrapperResources, null, false);
    }

    private File materializeArchive(File rawFile, File wrapperResources, PortableDexUnpacker.Payload preloaded, boolean validated) throws IOException {
        if (!validated) ArchiveSafety.validateArchive(rawFile);
        String contentHash = sha256File(rawFile);
        if (wrapperResources != null) {
            if (!validated) ArchiveSafety.validateArchive(wrapperResources);
            contentHash = sha256Hex(contentHash + "|wrapper:" + sha256File(wrapperResources));
        }
        return ensureJvmJar(rawFile, contentHash, wrapperResources, preloaded);
    }

    private File ensureJvmJar(File rawFile, String contentHash, File wrapperResources, PortableDexUnpacker.Payload preloaded) throws IOException {
        List<String> dexEntries = new ArrayList<>();
        boolean hasClassFiles = false;
        try (ZipFile zip = new ZipFile(rawFile)) {
            Enumeration<? extends ZipEntry> entries = zip.entries();
            while (entries.hasMoreElements()) {
                String name = entries.nextElement().getName();
                if (name.endsWith(".dex") && !name.contains("/")) dexEntries.add(name);
                else if (name.endsWith(".class")) hasClassFiles = true;
            }
        }
        if (dexEntries.isEmpty() && hasClassFiles) {
            return rawFile;
        }

        // Frame inference also depends on the host's Android type hierarchy.
        File converted = new File(new File(cacheRoot, "jvm"), contentHash + "-portable-v10-" + CONVERSION_RUNTIME_ID + ".jar");
        if (converted.isFile() && converted.length() > 128) {
            try {
                ArchiveSafety.validateArchive(converted);
                return converted;
            } catch (IOException invalidCache) {
                try { Files.deleteIfExists(converted.toPath()); }
                catch (IOException locked) { System.err.println("[ExternalJarLoader] Invalid locked cache will be replaced by a new generation"); }
            }
        }

        File tmpOut = new File(converted.getParentFile(), converted.getName() + "." + System.nanoTime() + ".tmp");
        List<Path> tempZips = new ArrayList<>();
        long[] expanded = {0};
        boolean complete = false;
        try (ZipFile sourceZip = new ZipFile(rawFile);
             ZipOutputStream outZip = new ZipOutputStream(new FileOutputStream(tmpOut))) {
            Set<String> written = new HashSet<>();

            // Translate every classes*.dex entry into JVM bytecode via Apache-2.0 dex2jar.
            // ZIP paths are case sensitive even on Windows. A disk directory silently
            // overwrites obfuscated classes such as merge/P0/e and merge/p0/e.
            PortableDexUnpacker.Payload portable = preloaded != null ? preloaded : PortableDexUnpacker.unpackPayload(sourceZip);
            byte[] portableDex = portable == null ? null : portable.dex();
            if (dexEntries.isEmpty()) {
                if (portableDex == null) throw new IOException("Spider archive contains neither DEX nor JVM classes nor a recognized portable payload");
                dexEntries.add("classes.dex");
            }
            for (String dexName : dexEntries) {
                ZipEntry dexEntry = sourceZip.getEntry(dexName);
                if (dexEntry == null && portableDex == null) continue;
                byte[] dexBytes = portableDex != null ? portableDex : ArchiveSafety.readEntry(sourceZip, dexEntry, (int) MAX_JAR_BYTES);
                Path singleZip = Files.createTempFile(converted.getParentFile().toPath(), "d2j-", ".tmp");
                tempZips.add(singleZip);
                Files.delete(singleZip);
                try (var fs = java.nio.file.FileSystems.newFileSystem(
                        URI.create("jar:" + singleZip.toUri()), java.util.Map.of("create", "true"))) {
                    // SKIP_EXCEPTION discards catch/finally, including monitor release.
                    // Keep handlers so native failures cannot become leaked-monitor errors.
                    Dex2jar.from(DexConstructorNormalizer.reader(dexBytes)).skipExceptions(false).to(fs.getPath("/"));
                }
                try (ZipFile translated = new ZipFile(singleZip.toFile())) {
                    copyZipEntries(translated, outZip, written, false, expanded);
                }
                if (portableDex != null) break;
            }

            // Inner assets belong to the restored code. Keep them ahead of outer
            // wrapper assets; ZIP entry names retain their case on Windows.
            if (portable != null) for (var resource : portable.resources().entrySet()) {
                ArchiveSafety.validateEntryName(resource.getKey());
                if (!written.add(resource.getKey())) continue;
                ArchiveSafety.accountBytes(expanded, resource.getValue().length);
                outZip.putNextEntry(new ZipEntry(resource.getKey()));
                outZip.write(resource.getValue());
                outZip.closeEntry();
            }
            // Copy original non-dex, non-signature resources (assets, properties, etc.)
            copyZipEntries(sourceZip, outZip, written, true, expanded);
            if (wrapperResources != null) try (var wrapper = new ZipFile(wrapperResources)) {
                copyZipEntries(wrapper, outZip, written, true, expanded);
            }
            complete = true;
        } finally {
            for (Path zip : tempZips) Files.deleteIfExists(zip);
            if (!complete) Files.deleteIfExists(tmpOut.toPath());
        }
        File published = converted;
        try {
            PortableNativeCryptoRewriter.rewrite(tmpOut);
            JvmFrameRepair.repair(tmpOut);
            try {
                Files.move(tmpOut.toPath(), converted.toPath());
            } catch (java.nio.file.FileAlreadyExistsException completedByAnotherProcess) {
                ArchiveSafety.validateArchive(converted);
            } catch (java.nio.file.FileSystemException lockedPreviousGeneration) {
                published = new File(converted.getParentFile(), converted.getName().replaceFirst("\\.jar$", "") + "-" + Long.toUnsignedString(System.nanoTime(), 16) + ".jar");
                Files.move(tmpOut.toPath(), published.toPath());
            }
        } finally { Files.deleteIfExists(tmpOut.toPath()); }
        pruneDirectory(converted.getParentFile(), MAX_CACHED_JVM_JARS, MAX_CACHED_JVM_BYTES);
        return published;
    }

    private static void copyZipEntries(ZipFile source, ZipOutputStream dest, Set<String> written, boolean skipDexAndMetaSig, long[] expanded) throws IOException {
        Enumeration<? extends ZipEntry> entries = source.entries();
        while (entries.hasMoreElements()) {
            ZipEntry entry = entries.nextElement();
            String name = entry.getName();
            ArchiveSafety.validateEntryName(name);
            if (entry.isDirectory()) continue;
            if (skipDexAndMetaSig) {
                if (name.endsWith(".dex") || name.startsWith("META-INF/") && (name.endsWith(".SF") || name.endsWith(".DSA") || name.endsWith(".RSA"))) continue;
            }
            if (!written.add(name)) continue;
            dest.putNextEntry(new ZipEntry(name));
            ArchiveSafety.copyEntry(source, entry, dest, expanded);
            dest.closeEntry();
        }
    }

    private static Set<String> indexSpiderClasses(File jarFile) throws IOException {
        Set<String> names = new HashSet<>();
        try (ZipFile zip = new ZipFile(jarFile)) {
            Enumeration<? extends ZipEntry> entries = zip.entries();
            while (entries.hasMoreElements()) {
                String name = entries.nextElement().getName();
                ArchiveSafety.validateEntryName(name);
                if (name.startsWith("com/github/catvod/spider/") && name.endsWith(".class") && !name.contains("$")) {
                    names.add(name.substring(0, name.length() - 6).replace('/', '.'));
                }
            }
        }
        return names;
    }

    private static ParsedSpec parseSpec(String raw) {
        String[] parts = (raw == null ? "" : raw.trim()).split(";");
        String url = parts[0].trim();
        if (parts.length == 1) return new ParsedSpec(url, "", "");
        for (int i = 1; i < parts.length; i++) {
            String segment = parts[i].trim().toLowerCase(Locale.ROOT);
            if ("sha256".equals(segment)) {
                String digest = i + 1 < parts.length ? parts[i + 1].trim() : "";
                if (digest.matches("[0-9a-fA-F]{64}"))
                    return new ParsedSpec(url, "SHA-256", digest);
                throw new IllegalArgumentException("Invalid external JAR checksum spec");
            }
            if ("md5".equals(segment)) {
                String digest = i + 1 < parts.length ? parts[i + 1].trim() : "";
                if (digest.matches("[0-9a-fA-F]{32}"))
                    return new ParsedSpec(url, "MD5", digest);
                throw new IllegalArgumentException("Invalid external JAR checksum spec");
            }
        }
        // Reject unknown bare checksum methods on the second segment when not key=value metadata.
        if (parts.length >= 2 && !parts[1].contains("=") && !parts[1].isBlank()) {
            throw new IllegalArgumentException("Invalid external JAR checksum spec");
        }
        return new ParsedSpec(url, "", "");
    }

    private static boolean isZipArchive(byte[] bytes) {
        return bytes != null && bytes.length >= 4 && bytes[0] == 0x50 && bytes[1] == 0x4B;
    }

    private static String sha256Hex(String value) {
        try {
            MessageDigest md = MessageDigest.getInstance("SHA-256");
            return HexFormat.of().formatHex(md.digest(value.getBytes(StandardCharsets.UTF_8)));
        } catch (Exception ex) {
            throw new IllegalStateException(ex);
        }
    }

    private static String sha256File(File file) throws IOException {
        return digestFile("SHA-256", file);
    }

    private static String digestFile(String algorithm, File file) throws IOException {
        try {
            MessageDigest md = MessageDigest.getInstance(algorithm);
            try (InputStream in = Files.newInputStream(file.toPath())) {
                byte[] buf = new byte[16384];
                int read;
                while ((read = in.read(buf)) != -1) {
                    md.update(buf, 0, read);
                }
            }
            return HexFormat.of().formatHex(md.digest());
        } catch (IOException ex) {
            throw ex;
        } catch (Exception ex) {
            throw new IOException(ex);
        }
    }

    private static String digestBytes(String algorithm, byte[] bytes) {
        try {
            MessageDigest md = MessageDigest.getInstance(algorithm);
            return HexFormat.of().formatHex(md.digest(bytes));
        } catch (Exception ex) {
            throw new IllegalArgumentException(ex);
        }
    }

    private static String conversionRuntimeId() {
        try {
            Path origin = Path.of(ExternalJarLoader.class.getProtectionDomain().getCodeSource().getLocation().toURI());
            if (Files.isRegularFile(origin)) return sha256File(origin.toFile()).substring(0,16);
            MessageDigest digest = MessageDigest.getInstance("SHA-256");
            if (!Files.isDirectory(origin)) throw new IOException("Unknown engine code source");
            try (var files = Files.walk(origin)) {
                for (Path file : files.filter(p -> p.toString().endsWith(".class") && Files.isRegularFile(p) && !Files.isSymbolicLink(p)).sorted().toList()) {
                    digest.update(origin.relativize(file).toString().replace('\\','/').getBytes(StandardCharsets.UTF_8));
                    try (var input = Files.newInputStream(file)) {
                        byte[] buffer = new byte[16384]; int count;
                        while ((count = input.read(buffer)) != -1) digest.update(buffer,0,count);
                    }
                }
            }
            return HexFormat.of().formatHex(digest.digest()).substring(0,16);
        } catch (Exception unavailable) {
            // An unidentified in-memory engine must not reuse another engine's inferred frames.
            return "session-" + Long.toUnsignedString(System.nanoTime(),16);
        }
    }

    private record ParsedSpec(String url, String algorithm, String digest) { }

    private static final class LoadedJar {
        final SpiderClassLoader classLoader;
        final Set<String> spiderClasses;
        volatile long lastAccessNanos;
        private int references = 1;
        private boolean retired;
        private boolean closed;

        LoadedJar(SpiderClassLoader classLoader, Set<String> spiderClasses) {
            this.classLoader = classLoader;
            this.spiderClasses = spiderClasses;
            this.lastAccessNanos = System.nanoTime();
        }

        void touch() { this.lastAccessNanos = System.nanoTime(); }
        synchronized boolean retain() {
            if (retired || closed) return false;
            references++;
            return true;
        }
        void release() {
            synchronized (this) {
                if (references <= 0) return;
                references--;
            }
            closeIfUnused();
        }
        void retire() {
            synchronized (this) { retired = true; }
            closeIfUnused();
        }
        private void closeIfUnused() {
            synchronized (this) {
                if (closed || !retired || references != 0) return;
                closed = true;
            }
            try { classLoader.close(); }
            catch (IOException error) { System.err.println("[ExternalJarLoader] ClassLoader close failed: " + error.getClass().getSimpleName()); }
        }

        Class<?> resolveSpiderClass(String api) throws ClassNotFoundException {
            String base = api.startsWith("csp_") ? api.substring(4) : api;
            List<String> candidates = new ArrayList<>();
            candidates.add("com.github.catvod.spider." + base);
            if (base.endsWith("CAT") && base.length() > 3)
                candidates.add("com.github.catvod.spider." + base.substring(0, base.length() - 3));
            if (base.endsWith("Amns") && base.length() > 4)
                candidates.add("com.github.catvod.spider." + base.substring(0, base.length() - 4));
            if (base.endsWith("Guard") && base.length() > 5) {
                candidates.add("com.github.catvod.spider." + base.substring(0, base.length() - 5));
            } else {
                candidates.add("com.github.catvod.spider." + base + "Guard");
            }
            for (String fqcn : candidates) {
                try { return classLoader.loadClass(fqcn); }
                catch (ClassNotFoundException ignored) { }
            }
            String lowerBase = base.toLowerCase(Locale.ROOT);
            String strippedBase = lowerBase.endsWith("guard") ? lowerBase.substring(0, lowerBase.length() - 5) : lowerBase;
            for (String existing : spiderClasses) {
                String simple = existing.substring("com.github.catvod.spider.".length()).toLowerCase(Locale.ROOT);
                if (simple.equals(lowerBase) || simple.equals(strippedBase)) {
                    return classLoader.loadClass(existing);
                }
            }
            return null;
        }
    }

    /**
     * Child-first ClassLoader isolating external Android TVBox JARs from built-in compiled spiders
     * while delegating JDK, Android stubs, and core runtime libraries to the parent ClassLoader.
     */
    private static final class SpiderClassLoader extends URLClassLoader {
        private static final String[] PARENT_FIRST_PREFIXES = {
            "java.", "javax.", "jdk.", "sun.", "com.sun.",
            "org.w3c.", "org.xml.", "org.ietf.", "org.jcp.",
            "android.", "androidx.", "dalvik.",
            "okhttp3.", "okio.",
            "com.google.gson.", "org.json.",
            "org.jsoup.", "cn.wanghaomiao.",
            "fi.iki.elonen.",
            "org.apache.commons.",
            "org.bouncycastle.",
            "org.sqlite.",
            "org.slf4j.",
            "org.mozilla.universalchardet.",
            "com.google.zxing.",
            "tv.engine."
        };

        SpiderClassLoader(URL[] urls, ClassLoader parent) {
            super(urls, parent);
        }

        @Override
        protected Class<?> loadClass(String name, boolean resolve) throws ClassNotFoundException {
            synchronized (getClassLoadingLock(name)) {
                Class<?> loaded = findLoadedClass(name);
                if (loaded != null) return loaded;

                if (shouldDelegateToParent(name)) {
                    try {
                        loaded = getParent().loadClass(name);
                        if (resolve) resolveClass(loaded);
                        return loaded;
                    } catch (ClassNotFoundException ignored) { }
                }

                try {
                    loaded = findClass(name);
                    if (resolve) resolveClass(loaded);
                    return loaded;
                } catch (ClassNotFoundException ignored) {
                    loaded = getParent().loadClass(name);
                    if (resolve) resolveClass(loaded);
                    return loaded;
                }
            }
        }

        private static boolean shouldDelegateToParent(String name) {
            // The host's SDK initializer only binds its Application; external
            // replacements may download native helpers before any catalog call.
            if(name.equals("com.github.catvod.spider.Init"))return true;
            for (String prefix : PARENT_FIRST_PREFIXES) {
                if (name.startsWith(prefix)) return true;
            }
            return false;
        }
    }

    static final class ReflectiveSpider {
        private final Object instance;
        private final ClassLoader classLoader;
        private final LoadedJar owner;
        private boolean destroyed;

        ReflectiveSpider(Object instance, LoadedJar owner) {
            this.instance = instance;
            this.classLoader = owner.classLoader;
            this.owner = owner;
        }

        void init(Context context, String ext) throws Exception {
            withContextLoader(() -> {
                if (invokeIfPresent("init", new Class<?>[]{Context.class, String.class}, context, ext != null ? ext : "")) return null;
                if (invokeIfPresent("init", new Class<?>[]{Context.class}, context)) return null;
                invokeIfPresent("init", new Class<?>[0]);
                return null;
            });
        }

        String homeContent(boolean filter) throws Exception {
            return withContextLoader(() -> {
                Object result = invoke("homeContent", new Class<?>[]{boolean.class}, filter);
                return result == null ? "" : String.valueOf(result);
            });
        }

        String homeVideoContent() throws Exception {
            return withContextLoader(() -> {
                Method m = findMethod("homeVideoContent");
                if (m == null) return "";
                Object result = invokeMethod(m);
                return result == null ? "" : String.valueOf(result);
            });
        }

        String categoryContent(String tid, String pg, boolean filter, HashMap<String, String> extend) throws Exception {
            return withContextLoader(() -> {
                Object result = invoke("categoryContent",
                    new Class<?>[]{String.class, String.class, boolean.class, HashMap.class},
                    tid, pg, filter, extend);
                return result == null ? "" : String.valueOf(result);
            });
        }

        String detailContent(List<String> ids) throws Exception {
            return withContextLoader(() -> {
                Object result = invoke("detailContent", new Class<?>[]{List.class}, ids);
                return result == null ? "" : String.valueOf(result);
            });
        }

        String searchContent(String keyword, boolean quick, String page) throws Exception {
            return withContextLoader(() -> {
                Method withPage = findMethod("searchContent", String.class, boolean.class, String.class);
                Method withoutPage = findMethod("searchContent", String.class, boolean.class);
                // Some site subclasses replace their parent's generic web search with a
                // two-argument API implementation. Respect that concrete override rather
                // than silently dispatching to the older inherited parser.
                boolean concreteTwo = withPage != null && withoutPage != null &&
                    withPage.getDeclaringClass() != withoutPage.getDeclaringClass() &&
                    withPage.getDeclaringClass().isAssignableFrom(withoutPage.getDeclaringClass());
                if (withPage != null && withPage.getDeclaringClass() != com.github.catvod.crawler.Spider.class && !concreteTwo) {
                    Object res = invokeMethod(withPage, keyword, quick, page);
                    return res == null ? "" : String.valueOf(res);
                }
                if (page == null || page.isEmpty() || "1".equals(page)) {
                    Object res = invoke("searchContent", new Class<?>[]{String.class, boolean.class}, keyword, quick);
                    return res == null ? "" : String.valueOf(res);
                }
                return "{\"list\":[]}";
            });
        }

        String playerContent(String flag, String id, List<String> vipFlags) throws Exception {
            return withContextLoader(() -> {
                Object result = invoke("playerContent", new Class<?>[]{String.class, String.class, List.class}, flag, id, vipFlags);
                return result == null ? "" : String.valueOf(result);
            });
        }

        void destroy() {
            synchronized (this) {
                if (destroyed) return;
                destroyed = true;
            }
            try {
                withContextLoader(() -> {
                    invokeIfPresent("destroy", new Class<?>[0]);
                    return null;
                });
            } catch (Throwable error) {
                System.err.println("[ExternalJarLoader] Spider destroy failed: " + error.getClass().getSimpleName());
            } finally {
                owner.release();
            }
        }

        String liveContent(String url) throws Exception {
            return withContextLoader(() -> {
                Object result = invoke("liveContent", new Class<?>[]{String.class}, url);
                return result == null ? "" : String.valueOf(result);
            });
        }

        private <T> T withContextLoader(ThrowingSupplier<T> supplier) throws Exception {
            ClassLoader previous = Thread.currentThread().getContextClassLoader();
            Thread.currentThread().setContextClassLoader(classLoader);
            try {
                return supplier.get();
            } finally {
                Thread.currentThread().setContextClassLoader(previous);
            }
        }

        private boolean invokeIfPresent(String name, Class<?>[] types, Object... args) throws Exception {
            Method m = findMethod(name, types);
            if (m == null) return false;
            invokeMethod(m, args);
            return true;
        }

        private Object invoke(String name, Class<?>[] types, Object... args) throws Exception {
            Method m = findMethod(name, types);
            if (m == null) throw new NoSuchMethodException(instance.getClass().getName() + "." + name);
            return invokeMethod(m, args);
        }

        private Method findMethod(String name, Class<?>... types) {
            try {
                return instance.getClass().getMethod(name, types);
            } catch (NoSuchMethodException ignored) {
                for (Class<?> c = instance.getClass(); c != null; c = c.getSuperclass()) {
                    try {
                        Method m = c.getDeclaredMethod(name, types);
                        m.setAccessible(true);
                        return m;
                    } catch (NoSuchMethodException ignoredAgain) { }
                }
                return null;
            }
        }

        private Object invokeMethod(Method m, Object... args) throws Exception {
            try {
                m.setAccessible(true);
                return m.invoke(instance, args);
            } catch (InvocationTargetException ex) {
                Throwable cause = ex.getTargetException();
                if (cause instanceof Exception e) throw e;
                if (cause instanceof Error err) throw err;
                throw new RuntimeException(cause);
            }
        }

        @FunctionalInterface
        private interface ThrowingSupplier<T> {
            T get() throws Exception;
        }
    }
}
