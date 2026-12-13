package tv.engine;

import java.io.File;
import java.io.IOException;
import java.io.InputStream;
import java.io.OutputStream;
import java.util.Enumeration;
import java.util.HashSet;
import java.util.Set;
import java.util.jar.JarFile;
import java.util.zip.ZipEntry;
import java.util.zip.ZipFile;

/** Actual-stream ZIP limits and portable entry-name checks shared by every rewrite stage. */
final class ArchiveSafety {
    static final long MAX_EXPANDED_BYTES = 96L * 1024 * 1024;
    static final int MAX_ENTRY_BYTES = 32 * 1024 * 1024;
    static final int MAX_CLASS_BYTES = 8 * 1024 * 1024;
    private static final int MAX_ENTRIES = 20_000;

    private ArchiveSafety() { }

    static void validateEntryName(String name) throws IOException {
        if (name == null || name.isEmpty() || name.startsWith("/") || name.contains("..") ||
                name.indexOf('\\') >= 0 || name.indexOf(':') >= 0 || name.indexOf('\0') >= 0) {
            throw new IOException("Unsafe ZIP entry name");
        }
    }

    static void validateArchive(File file) throws IOException {
        long total = 0;
        Set<String> names = new HashSet<>();
        try (JarFile zip = new JarFile(file)) {
            if (zip.size() > MAX_ENTRIES) throw new IOException("Spider JAR contains too many entries");
            Enumeration<java.util.jar.JarEntry> entries = zip.entries();
            while (entries.hasMoreElements()) {
                java.util.jar.JarEntry entry = entries.nextElement();
                String name = entry.getName();
                validateEntryName(name);
                if (!names.add(name)) throw new IOException("Duplicate ZIP entry name");
                int limit = "META-INF/MANIFEST.MF".equalsIgnoreCase(name) ? 1024 * 1024 : MAX_ENTRY_BYTES;
                long declared = entry.getSize();
                if (declared > limit || declared > MAX_EXPANDED_BYTES) throw new IOException("ZIP entry exceeds size limit");
                if (entry.isDirectory()) continue;
                try (InputStream input = zip.getInputStream(entry)) {
                    long actual = copy(input, OutputStream.nullOutputStream(), limit, MAX_EXPANDED_BYTES - total);
                    total += actual;
                }
            }
            java.util.jar.Manifest manifest = zip.getManifest();
            if (manifest != null && manifest.getMainAttributes().getValue("Class-Path") != null) {
                throw new IOException("External JAR Class-Path is not supported");
            }
        }
    }

    static byte[] readEntry(ZipFile archive, ZipEntry entry, int limit) throws IOException {
        validateEntryName(entry.getName());
        long declared = entry.getSize();
        if (declared > limit) throw new IOException("ZIP entry exceeds size limit");
        try (InputStream input = archive.getInputStream(entry)) {
            java.io.ByteArrayOutputStream output = new java.io.ByteArrayOutputStream();
            copy(input, output, limit, limit);
            return output.toByteArray();
        }
    }

    static void copyEntry(ZipFile source, ZipEntry entry, OutputStream destination, long[] total) throws IOException {
        copyEntry(source, entry, destination, total, MAX_ENTRY_BYTES);
    }

    static void copyEntry(ZipFile source, ZipEntry entry, OutputStream destination, long[] total, int entryLimit) throws IOException {
        validateEntryName(entry.getName());
        long declared = entry.getSize();
        if (declared > entryLimit || declared > MAX_EXPANDED_BYTES - total[0]) throw new IOException("ZIP entry exceeds size limit");
        try (InputStream input = source.getInputStream(entry)) {
            long written = copy(input, destination, entryLimit, MAX_EXPANDED_BYTES - total[0]);
            total[0] += written;
        }
    }

    static void accountBytes(long[] total, long amount) throws IOException {
        if (amount < 0 || amount > MAX_ENTRY_BYTES || amount > MAX_EXPANDED_BYTES - total[0]) {
            throw new IOException("Expanded ZIP exceeds size limit");
        }
        total[0] += amount;
    }

    private static long copy(InputStream input, OutputStream output, int entryLimit, long remainingTotal) throws IOException {
        byte[] buffer = new byte[16_384];
        long entryTotal = 0;
        int read;
        while ((read = input.read(buffer)) != -1) {
            if (read == 0) continue;
            entryTotal += read;
            if (entryTotal > entryLimit || entryTotal > remainingTotal) throw new IOException("Actual expanded ZIP data exceeds size limit");
            output.write(buffer, 0, read);
        }
        return entryTotal;
    }
}
