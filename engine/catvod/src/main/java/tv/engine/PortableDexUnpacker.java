package tv.engine;

import java.io.IOException;
import java.io.InputStream;
import java.io.ByteArrayInputStream;
import java.nio.ByteBuffer;
import java.nio.ByteOrder;
import java.security.MessageDigest;
import java.util.Arrays;
import java.util.List;
import java.util.Map;
import java.util.LinkedHashMap;
import java.util.zip.Adler32;
import java.util.zip.ZipEntry;
import java.util.zip.ZipFile;
import java.util.zip.ZipInputStream;
import javax.crypto.Cipher;
import javax.crypto.spec.IvParameterSpec;
import javax.crypto.spec.SecretKeySpec;

/** Reads recognized portable DEX/ZIP envelopes without loading or executing Android libraries. */
final class PortableDexUnpacker {
    private static final int LIMIT = 32 * 1024 * 1024;
    // Public envelope-format mask, not a site credential. The per-file key is
    // carried by the first eight bytes and the first half of its suffix.
    private static final byte[] SPLIT_KEY_MASK = java.util.HexFormat.of().parseHex("34753737626077706c6d6f6d6a6b6b78");
    record Payload(byte[] dex, Map<String, byte[]> resources) { }
    private static final byte[] AES_SBOX_PREFIX = {
        0x63, 0x7c, 0x77, 0x7b, (byte)0xf2, 0x6b, 0x6f, (byte)0xc5,
        0x30, 0x01, 0x67, 0x2b, (byte)0xfe, (byte)0xd7, (byte)0xab, 0x76,
        (byte)0xca, (byte)0x82, (byte)0xc9, 0x7d, (byte)0xfa, 0x59, 0x47, (byte)0xf0
    };

    static byte[] unpack(ZipFile archive) throws IOException {
        Payload payload = unpackPayload(archive);
        return payload == null ? null : payload.dex();
    }

    static Payload unpackPayload(ZipFile archive) throws IOException {
        ZipEntry payload = archive.getEntry("assets/hban.fuck");
        if (payload == null) {
            Payload guard = unpackGuardZip(archive);
            return guard != null ? guard : unpackSplitKeyZip(archive);
        }
        byte[] encrypted = read(archive, payload, LIMIT);
        if (encrypted.length == 0 || encrypted.length % 16 != 0)
            throw new IOException("Invalid packed DEX block length");
        for (String name : List.of("assets/huaban-x86.so", "assets/huaban-v8.so", "assets/huaban-v7.so")) {
            ZipEntry entry = archive.getEntry(name);
            if (entry == null) continue;
            byte[] library = read(archive, entry, 4 * 1024 * 1024);
            if (library.length < 4 || library[0] != 0x7f || library[1] != 'E' || library[2] != 'L' || library[3] != 'F') continue;
            // The recognized tiny-AES envelope places its 32-byte key and 16-byte IV before its tables.
            int attempts = 0;
            for (int offset = 80; offset <= library.length - AES_SBOX_PREFIX.length && attempts < 8; offset++) {
                if (!Arrays.equals(library, offset, offset + AES_SBOX_PREFIX.length, AES_SBOX_PREFIX, 0, AES_SBOX_PREFIX.length)) continue;
                attempts++;
                byte[] plain = decrypt(encrypted, Arrays.copyOfRange(library, offset - 80, offset - 48), Arrays.copyOfRange(library, offset - 48, offset - 32));
                if (plain != null) return new Payload(plain, Map.of());
            }
        }
        throw new IOException("Packed DEX envelope is not recognized or its integrity check failed");
    }

    private static Payload unpackGuardZip(ZipFile archive) throws IOException {
        int inspected = 0;
        for (var entries = archive.entries(); entries.hasMoreElements();) {
            var entry = entries.nextElement();
            if (!entry.getName().startsWith("assets/") || !entry.getName().endsWith(".guard")) continue;
            if (++inspected > 8) throw new IOException("Too many portable payload candidates");
            byte[] bytes = read(archive, entry, LIMIT);
            if (bytes.length < 22) continue;
            int end;
            if (bytes[0] == 'P' && bytes[1] == 'K' && bytes[2] == 3 && bytes[3] == 4) {
                // The first family exchanges 1<->6 and 2<->5 across the complete ZIP.
                end = findEndRecord(bytes, 2, 1);
                if (end < 0) continue;
                for (int i = 0; i < bytes.length; i++) bytes[i] = switch (bytes[i]) {
                    case 1 -> 6; case 6 -> 1; case 2 -> 5; case 5 -> 2; default -> bytes[i];
                };
            } else {
                // Another family composes a substitution, XOR and byte rotation.
                // Both families are identified by format and integrity, never by warehouse URL.
                if (decodeRotatedByte(bytes[0]) != 'P' || decodeRotatedByte(bytes[1]) != 'K' ||
                        decodeRotatedByte(bytes[2]) != 3 || decodeRotatedByte(bytes[3]) != 4) continue;
                for (int i = 0; i < bytes.length; i++) bytes[i] = (byte)decodeRotatedByte(bytes[i]);
                end = findEndRecord(bytes, 5, 6);
                if (end < 0) throw new IOException("Invalid rotated portable ZIP end record");
            }
            return readPortableZip(bytes, end);
        }
        return null;
    }

    private static Payload unpackSplitKeyZip(ZipFile archive) throws IOException {
        int candidates = 0;
        for (var entries = archive.entries(); entries.hasMoreElements();) {
            var entry = entries.nextElement();
            if (entry.isDirectory() || !entry.getName().endsWith(".amns")) continue;
            if (++candidates > 8) throw new IOException("Too many portable payload candidates");
            byte[] encoded = read(archive, entry, LIMIT);
            if (encoded.length < 54) continue;
            byte[] key = new byte[16];
            for (int i = 0; i < key.length; i++)
                key[i] = (byte)(SPLIT_KEY_MASK[i] ^ encoded[i < 8 ? i : encoded.length - 24 + i]);
            if (((encoded[16] ^ key[0]) & 255) != 'P' || ((encoded[17] ^ key[1] ^ 1) & 255) != 'K' ||
                    ((encoded[18] ^ key[2] ^ 2) & 255) != 3 || ((encoded[19] ^ key[3] ^ 3) & 255) != 4) continue;
            byte[] plain = new byte[encoded.length - 32];
            for (int i = 0; i < plain.length; i++) plain[i] = (byte)(encoded[16 + i] ^ key[i & 15] ^ i);
            int end = findEndRecord(plain, 5, 6);
            if (end < 0) throw new IOException("Invalid split-key portable ZIP end record");
            return readPortableZip(plain, end);
        }
        return null;
    }

    private static Payload readPortableZip(byte[] bytes, int end) throws IOException {
        ByteBuffer directory = ByteBuffer.wrap(bytes).order(ByteOrder.LITTLE_ENDIAN);
        int count = Short.toUnsignedInt(directory.getShort(end + 10));
        long centralSize = Integer.toUnsignedLong(directory.getInt(end + 12));
        long centralOffset = Integer.toUnsignedLong(directory.getInt(end + 16));
        int comment = Short.toUnsignedInt(directory.getShort(end + 20));
        if (end + 22L + comment != bytes.length || count < 1 || count > 512 || centralSize < 46 ||
                directory.getShort(end + 4) != 0 || directory.getShort(end + 6) != 0 ||
                Short.toUnsignedInt(directory.getShort(end + 8)) != count ||
                centralOffset + centralSize != end || centralOffset >= bytes.length - 4 ||
                directory.getInt((int)centralOffset) != 0x02014b50)
            throw new IOException("Invalid portable ZIP directory");
        Map<String, Long> checksums = new LinkedHashMap<>();
        int offset = (int)centralOffset;
        for (int i = 0; i < count; i++) {
            if (offset > end - 46 || directory.getInt(offset) != 0x02014b50)
                throw new IOException("Incomplete portable ZIP directory");
            int nameSize = Short.toUnsignedInt(directory.getShort(offset + 28));
            int extraSize = Short.toUnsignedInt(directory.getShort(offset + 30));
            int commentSize = Short.toUnsignedInt(directory.getShort(offset + 32));
            long next = offset + 46L + nameSize + extraSize + commentSize;
            long localOffset = Integer.toUnsignedLong(directory.getInt(offset + 42));
            if (next > end || localOffset > centralOffset - 30 || directory.getShort(offset + 34) != 0 ||
                    directory.getInt((int)localOffset) != 0x04034b50)
                throw new IOException("Invalid portable ZIP directory entry");
            String name = new String(bytes, offset + 46, nameSize, java.nio.charset.StandardCharsets.UTF_8);
            ArchiveSafety.validateEntryName(name);
            if (checksums.putIfAbsent(name, Integer.toUnsignedLong(directory.getInt(offset + 16))) != null)
                throw new IOException("Duplicate portable ZIP directory entry");
            offset = (int)next;
        }
        if (offset != end) throw new IOException("Unexpected portable ZIP directory data");
        byte[] dex = null;
        long expanded = 0;
        int actualCount = 0;
        Map<String, byte[]> resources = new LinkedHashMap<>();
        var names = new java.util.HashSet<String>();
        try (var stream = new ZipInputStream(new ByteArrayInputStream(bytes))) {
            for (ZipEntry nested; (nested = stream.getNextEntry()) != null;) {
                if (++actualCount > 512) throw new IOException("Too many portable ZIP entries");
                String name = nested.getName();
                ArchiveSafety.validateEntryName(name);
                if (!names.add(name)) throw new IOException("Duplicate portable ZIP resource name");
                byte[] content = stream.readNBytes(LIMIT + 1);
                expanded += content.length;
                if (content.length > LIMIT || expanded > 96L * 1024 * 1024) throw new IOException("Portable ZIP exceeds expansion limit");
                stream.closeEntry(); // Includes the ZIP entry CRC check.
                var crc = new java.util.zip.CRC32(); crc.update(content);
                Long expectedCrc = checksums.get(name);
                if (expectedCrc == null || expectedCrc != crc.getValue())
                    throw new IOException("Portable ZIP directory CRC mismatch");
                if (nested.getName().equals("classes.dex")) {
                    if (dex != null || !validDex(content)) throw new IOException("Invalid portable DEX integrity");
                    dex = content;
                } else if (nested.getName().matches("classes[0-9]+\\.dex"))
                    throw new IOException("Portable multidex payload requires a supported complete conversion");
                else if (!nested.isDirectory() && !name.startsWith("META-INF/")) resources.put(name, content);
            }
        }
        if (actualCount != count || dex == null) throw new IOException("Incomplete portable ZIP payload");
        return new Payload(dex, Map.copyOf(resources));
    }

    private static int findEndRecord(byte[] bytes, int third, int fourth) {
        for (int i = bytes.length - 22; i >= Math.max(0, bytes.length - 65557); i--)
            if (bytes[i] == 'P' && bytes[i + 1] == 'K' && bytes[i + 2] == third && bytes[i + 3] == fourth) return i;
        return -1;
    }

    private static int decodeRotatedByte(byte value) {
        int plain = switch (Byte.toUnsignedInt(value)) { case 2 -> 9; case 9 -> 2; case 4 -> 8; case 8 -> 4; default -> Byte.toUnsignedInt(value); };
        plain ^= 0x5f;
        return ((plain >>> 1) | (plain << 7)) & 255;
    }

    private static byte[] decrypt(byte[] encrypted, byte[] key, byte[] iv) {
        try {
            Cipher probe = Cipher.getInstance("AES/CBC/NoPadding");
            probe.init(Cipher.DECRYPT_MODE, new SecretKeySpec(key, "AES"), new IvParameterSpec(iv));
            if (!magic(probe.doFinal(encrypted, 0, 16))) return null;
            Cipher cipher = Cipher.getInstance("AES/CBC/PKCS5Padding");
            cipher.init(Cipher.DECRYPT_MODE, new SecretKeySpec(key, "AES"), new IvParameterSpec(iv));
            byte[] plain = cipher.doFinal(encrypted);
            return validDex(plain) ? plain : null;
        } catch (Exception ignored) { return null; }
    }

    static boolean validDex(byte[] bytes) {
        if (bytes.length < 112 || bytes.length > LIMIT || !magic(bytes)) return false;
        ByteBuffer header = ByteBuffer.wrap(bytes).order(ByteOrder.LITTLE_ENDIAN);
        if (header.getInt(32) != bytes.length || header.getInt(36) != 112 || header.getInt(40) != 0x12345678) return false;
        try {
            MessageDigest signature = MessageDigest.getInstance("SHA-1");
            signature.update(bytes, 32, bytes.length - 32);
            if (!MessageDigest.isEqual(Arrays.copyOfRange(bytes, 12, 32), signature.digest())) return false;
            Adler32 checksum = new Adler32();
            checksum.update(bytes, 12, bytes.length - 12);
            return Integer.toUnsignedLong(header.getInt(8)) == checksum.getValue();
        } catch (Exception ignored) { return false; }
    }

    private static boolean magic(byte[] bytes) {
        return bytes.length >= 8 && bytes[0] == 'd' && bytes[1] == 'e' && bytes[2] == 'x' && bytes[3] == '\n' &&
            bytes[4] == '0' && bytes[5] >= '0' && bytes[5] <= '9' && bytes[6] >= '0' && bytes[6] <= '9' && bytes[7] == 0;
    }

    private static byte[] read(ZipFile archive, ZipEntry entry, int limit) throws IOException {
        return ArchiveSafety.readEntry(archive, entry, limit);
    }
}
