package tv.engine;

import java.io.*;
import java.nio.file.*;
import java.security.MessageDigest;
import java.util.*;
import java.util.zip.*;
import org.objectweb.asm.*;

/** Substitutes only native methods whose supplied reference implementation is identified and verified. */
final class PortableNativeCryptoRewriter {
    private static final String OWNER = "com/github/catvod/spider/MyCrypto";
    private static final Map<String,String> DESCRIPTORS=Map.of(
            "extDe","(Ljava/lang/String;)[B","md5","([B)[B","sha1","([B)[B","sha256","([B)[B",
            "hmacSha1","([B[B)[B","hmacSha256","([B[B)[B","MyXo","([B)[B","czlc","([B)[B");
    private static final String REFERENCE_SHA256 = "e5e49ae06c57452eadcfc86fe67b38ad0536da68abaa658df5b44c8bb2abb5cf";
    static final String CURRENT_REFERENCE_SHA256 = "045140a75ec7d76632e804a7be9991b6055e67fa1f8cc3188736e2ebd11b7c60";
    private static final Map<String,String> CIPHERS = Map.of(
            "aesCbcEncrypt", "([B[B[B)[B", "aesCbcDecrypt", "([B[B[B)[B",
            "aesEcbEncrypt", "([B[B)[B", "aesEcbDecrypt", "([B[B)[B");

    static boolean rewrite(File source) throws IOException {
        byte[] replacement;
        byte[] contextReplacement = null;
        try (var archive = new ZipFile(source)) {
            final boolean currentProfile;
            var library = archive.getEntry("assets/awenc-v8.so");
            var type = archive.getEntry(OWNER + ".class");
            if (library == null || type == null || library.getSize() > 8 * 1024 * 1024 || type.getSize() > 8 * 1024 * 1024) return false;
            try (var input = archive.getInputStream(library)) {
                String digest;
                try { digest = HexFormat.of().formatHex(MessageDigest.getInstance("SHA-256").digest(input.readNBytes(8 * 1024 * 1024 + 1))); }
                catch (java.security.NoSuchAlgorithmException impossible) { throw new IOException(impossible); }
                currentProfile = digest.equals(CURRENT_REFERENCE_SHA256);
                if (!currentProfile && !digest.equals(REFERENCE_SHA256)) return false;
            }
            byte[] original;
            try (var input = archive.getInputStream(type)) { original = input.readNBytes(8 * 1024 * 1024 + 1); }
            if (original.length > 8 * 1024 * 1024) throw new IOException("Native bridge class exceeds limit");
            var reader = new ClassReader(original);
            if (!reader.getClassName().equals(OWNER)) return false;
            var changed = new boolean[1];
            var writer = new ClassWriter(0);
            reader.accept(new ClassVisitor(Opcodes.ASM9, writer) {
                @Override public MethodVisitor visitMethod(int access, String name, String descriptor, String signature, String[] exceptions) {
                    String expected = DESCRIPTORS.get(name);
                    if (expected == null && currentProfile) expected = CIPHERS.get(name);
                    if (!descriptor.equals(expected) ||
                            (access & (Opcodes.ACC_STATIC | Opcodes.ACC_NATIVE)) != (Opcodes.ACC_STATIC | Opcodes.ACC_NATIVE))
                        return super.visitMethod(access, name, descriptor, signature, exceptions);
                    changed[0] = true;
                    var method = super.visitMethod(access & ~Opcodes.ACC_NATIVE, name, descriptor, signature, exceptions);
                    method.visitCode();
                    int arguments=Type.getArgumentTypes(descriptor).length;
                    for(int index=0;index<arguments;index++)method.visitVarInsn(Opcodes.ALOAD,index);
                    String target = name.equals("extDe") ? "decodeAmnsExt" : currentProfile && name.equals("czlc") ? "czlcCurrent" : name;
                    method.visitMethodInsn(Opcodes.INVOKESTATIC,"tv/engine/PortableNativeCrypto",target,descriptor,false);
                    method.visitInsn(Opcodes.ARETURN);
                    method.visitMaxs(arguments,arguments); method.visitEnd();
                    return null;
                }
            }, 0);
            if (!changed[0]) return false;
            replacement = writer.toByteArray();
            if (currentProfile) {
                var contextType = archive.getEntry("com/github/catvod/spider/AwInit.class");
                if (contextType != null) {
                    byte[] bytes;
                    try (var input = archive.getInputStream(contextType)) { bytes = input.readNBytes(8 * 1024 * 1024 + 1); }
                    if (bytes.length > 8 * 1024 * 1024) throw new IOException("Host context class exceeds limit");
                    contextReplacement = bindCurrentHostContext(bytes);
                }
            }
        } catch (RuntimeException malformed) { throw new IOException("Invalid native bridge metadata", malformed); }
        Path temporary = Files.createTempFile(source.toPath().getParent(), "crypto-", ".tmp");
        try {
            try (var input = new ZipFile(source); var output = new ZipOutputStream(Files.newOutputStream(temporary))) {
                long[] expanded = {0};
                for (var entry : Collections.list(input.entries())) {
                    ArchiveSafety.validateEntryName(entry.getName());
                    if (entry.isDirectory()) continue;
                    output.putNextEntry(new ZipEntry(entry.getName()));
                    if (entry.getName().equals(OWNER + ".class")) {
                        ArchiveSafety.accountBytes(expanded, replacement.length);
                        output.write(replacement);
                    } else if (contextReplacement != null && entry.getName().equals("com/github/catvod/spider/AwInit.class")) {
                        ArchiveSafety.accountBytes(expanded, contextReplacement.length);
                        output.write(contextReplacement);
                    } else {
                        ArchiveSafety.copyEntry(input, entry, output, expanded);
                    }
                    output.closeEntry();
                }
            }
            Files.move(temporary, source.toPath(), StandardCopyOption.REPLACE_EXISTING);
        } finally { Files.deleteIfExists(temporary); }
        return true;
    }

    /** The identified SDK expects the owning Application, not its Android bootstrap side effects. */
    private static byte[] bindCurrentHostContext(byte[] original) throws IOException {
        var reader = new ClassReader(original);
        if (!reader.getClassName().equals("com/github/catvod/spider/AwInit")) throw new IOException("Invalid host context owner");
        var writer = new ClassWriter(0);
        reader.accept(new ClassVisitor(Opcodes.ASM9, writer) {
            @Override public MethodVisitor visitMethod(int access, String name, String descriptor, String signature, String[] exceptions) {
                if (!name.equals("context") || !descriptor.equals("()Landroid/app/Application;") ||
                    (access & (Opcodes.ACC_PUBLIC | Opcodes.ACC_STATIC | Opcodes.ACC_NATIVE)) != (Opcodes.ACC_PUBLIC | Opcodes.ACC_STATIC))
                    return super.visitMethod(access,name,descriptor,signature,exceptions);
                var method=super.visitMethod(access,name,descriptor,signature,exceptions);
                method.visitCode();
                method.visitMethodInsn(Opcodes.INVOKESTATIC,"android/app/ActivityThread","currentApplication","()Landroid/app/Application;",false);
                method.visitInsn(Opcodes.ARETURN);method.visitMaxs(1,0);method.visitEnd();
                return null;
            }
        },0);
        return writer.toByteArray();
    }
}
