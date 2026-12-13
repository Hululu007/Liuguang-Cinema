package tv.engine;

import java.io.File;
import java.io.IOException;
import java.io.InputStream;
import java.nio.file.Files;
import java.nio.file.StandardCopyOption;
import java.util.ArrayDeque;
import java.util.Collections;
import java.util.HashMap;
import java.util.HashSet;
import java.util.List;
import java.util.Map;
import java.util.Set;
import java.util.zip.ZipEntry;
import java.util.zip.ZipFile;
import java.util.zip.ZipOutputStream;
import org.objectweb.asm.ClassReader;
import org.objectweb.asm.ClassVisitor;
import org.objectweb.asm.ClassWriter;
import org.objectweb.asm.MethodVisitor;
import org.objectweb.asm.Opcodes;

/** Rebuilds JVM verification frames using class metadata, without loading source classes. */
final class JvmFrameRepair {
    private static final String OBJECT = "java/lang/Object";
    private static final String[] PARENT_FIRST_PREFIXES = {
        "java/", "javax/", "jdk/", "sun/", "com/sun/", "org/w3c/", "org/xml/", "org/ietf/", "org/jcp/",
        "android/", "androidx/", "dalvik/", "okhttp3/", "okio/", "com/google/gson/", "org/json/",
        "org/jsoup/", "cn/wanghaomiao/", "fi/iki/elonen/", "org/apache/commons/", "org/bouncycastle/",
        "org/sqlite/", "org/slf4j/", "org/mozilla/universalchardet/", "com/google/zxing/", "tv/engine/"
    };
    private record TypeInfo(String parent, List<String> interfaces, boolean isInterface) { }
    private final Map<String, TypeInfo> types = new HashMap<>();

    private void index(byte[] bytes) {
        var reader = new ClassReader(bytes);
        types.put(reader.getClassName(), new TypeInfo(reader.getSuperName(), List.of(reader.getInterfaces()), (reader.getAccess() & Opcodes.ACC_INTERFACE) != 0));
    }

    private TypeInfo type(String name) {
        TypeInfo known = types.get(name);
        if (known != null) return known;
        try (InputStream input = JvmFrameRepair.class.getClassLoader().getResourceAsStream(name + ".class")) {
            if (input != null) {
                byte[] bytes = input.readNBytes(ArchiveSafety.MAX_CLASS_BYTES + 1);
                if (bytes.length > ArchiveSafety.MAX_CLASS_BYTES) throw new IOException("Parent class exceeds metadata limit");
                index(bytes);
                return types.get(name);
            }
        } catch (IOException unavailable) {
            // Missing parent metadata is handled conservatively as Object below.
        }
        var unknown = new TypeInfo(name.equals(OBJECT) ? null : OBJECT, List.of(), false);
        types.put(name, unknown);
        return unknown;
    }

    private static boolean parentFirst(String internalName) {
        for (String prefix : PARENT_FIRST_PREFIXES) if (internalName.startsWith(prefix)) return true;
        return false;
    }

    private static boolean array(String name) { return name.startsWith("["); }
    private static String component(String array) {
        String value = array.substring(1);
        return value.startsWith("L") ? value.substring(1, value.length() - 1) : value;
    }
    private static boolean primitive(String name) { return name.length() == 1 && "ZBCSIJFD".contains(name); }

    private boolean assignable(String target, String value) {
        if (target.equals(value) || target.equals(OBJECT)) return true;
        if (array(value)) {
            if (target.equals("java/lang/Cloneable") || target.equals("java/io/Serializable")) return true;
            if (!array(target)) return false;
            String a = component(target), b = component(value);
            return primitive(a) || primitive(b) ? a.equals(b) : assignable(a, b);
        }
        if (array(target)) return false;
        var pending = new ArrayDeque<String>();
        var seen = new HashSet<String>();
        pending.add(value);
        while (!pending.isEmpty() && seen.size() < 4096) {
            String current = pending.removeFirst();
            if (!seen.add(current)) continue;
            if (current.equals(target)) return true;
            TypeInfo info = type(current);
            if (info.parent != null) pending.add(info.parent);
            pending.addAll(info.interfaces);
        }
        return false;
    }

    private String common(String first, String second) {
        if (assignable(first, second)) return first;
        if (assignable(second, first)) return second;
        if (array(first) && array(second)) {
            String a = component(first), b = component(second);
            if (primitive(a) || primitive(b)) return OBJECT;
            String parent = common(a, b);
            return "[" + (array(parent) ? parent : "L" + parent + ";");
        }
        if (array(first) || array(second) || type(first).isInterface || type(second).isInterface) return OBJECT;
        var seen = new HashSet<String>();
        for (String parent = type(first).parent; parent != null && seen.add(parent); parent = type(parent).parent) {
            if (assignable(parent, second)) return parent;
        }
        return OBJECT;
    }

    private byte[] frames(byte[] bytes) {
        var reader = new ClassReader(bytes);
        var privateMethods = new HashSet<String>();
        var needsV18 = new boolean[]{false};
        var isIface = (reader.getAccess() & Opcodes.ACC_INTERFACE) != 0;
        reader.accept(new ClassVisitor(Opcodes.ASM9) {
            @Override public MethodVisitor visitMethod(int access, String name, String descriptor, String signature, String[] exceptions) {
                if ((access & Opcodes.ACC_PRIVATE) != 0) privateMethods.add(name + descriptor);
                if (isIface && !"<clinit>".equals(name) && (access & Opcodes.ACC_ABSTRACT) == 0) needsV18[0] = true;
                return new MethodVisitor(Opcodes.ASM9) {
                    @Override public void visitMethodInsn(int opcode, String owner, String mName, String mDesc, boolean isInterface) {
                        if ((opcode == Opcodes.INVOKESTATIC || opcode == Opcodes.INVOKESPECIAL) &&
                                !isInterface && owner != null && !array(owner) && type(owner).isInterface) needsV18[0] = true;
                    }
                };
            }
        }, ClassReader.SKIP_DEBUG | ClassReader.SKIP_FRAMES);

        var writer = new ClassWriter(ClassWriter.COMPUTE_FRAMES | ClassWriter.COMPUTE_MAXS) {
            @Override protected String getCommonSuperClass(String first, String second) { return common(first, second); }
        };
        var className = reader.getClassName();
        var superName = reader.getSuperName();
        var repair = new ClassVisitor(Opcodes.ASM9, writer) {
            @Override public void visit(int version, int access, String name, String signature, String sup, String[] interfaces) {
                int major = version & 0xFFFF;
                int effective = needsV18[0] && major < Opcodes.V1_8 ? Opcodes.V1_8 : version;
                super.visit(effective, access, name, signature, sup, interfaces);
            }
            @Override public MethodVisitor visitMethod(int access, String name, String descriptor, String signature, String[] exceptions) {
                var next = super.visitMethod(access, name, descriptor, signature, exceptions);
                return new MethodVisitor(Opcodes.ASM9, next) {
                    @Override public void visitMethodInsn(int opcode, String owner, String mName, String mDesc, boolean isInterface) {
                        String targetOwner = owner;
                        boolean targetInterface = isInterface;
                        if (opcode == Opcodes.INVOKESPECIAL && superName != null && !isIface && className.equals(targetOwner) &&
                                !"<init>".equals(mName) && !privateMethods.contains(mName + mDesc)) targetOwner = superName;
                        if ((opcode == Opcodes.INVOKESTATIC || opcode == Opcodes.INVOKESPECIAL) && !targetInterface &&
                                targetOwner != null && !array(targetOwner) && type(targetOwner).isInterface) targetInterface = true;
                        super.visitMethodInsn(opcode, targetOwner, mName, mDesc, targetInterface);
                    }
                };
            }
        };
        reader.accept(repair, ClassReader.SKIP_FRAMES);
        return writer.toByteArray();
    }

    static void repair(File source) throws IOException {
        var metadata = new JvmFrameRepair();
        var temporary = Files.createTempFile(source.toPath().getParent(), "frames-", ".tmp");
        try {
            try (var input = new ZipFile(source)) {
                List<? extends ZipEntry> entries = Collections.list(input.entries());
                for (ZipEntry entry : entries) {
                    ArchiveSafety.validateEntryName(entry.getName());
                    if (!entry.getName().endsWith(".class")) continue;
                    String internalName = entry.getName().substring(0, entry.getName().length() - 6);
                    if (parentFirst(internalName)) continue;
                    metadata.index(ArchiveSafety.readEntry(input, entry, ArchiveSafety.MAX_CLASS_BYTES));
                }
                long[] expanded = {0};
                try (var output = new ZipOutputStream(Files.newOutputStream(temporary))) {
                    for (ZipEntry entry : entries) {
                        ArchiveSafety.validateEntryName(entry.getName());
                        if (entry.isDirectory()) continue;
                        output.putNextEntry(new ZipEntry(entry.getName()));
                        if (entry.getName().endsWith(".class")) {
                            String internalName = entry.getName().substring(0, entry.getName().length() - 6);
                            byte[] original = ArchiveSafety.readEntry(input, entry, ArchiveSafety.MAX_CLASS_BYTES);
                            byte[] repaired = parentFirst(internalName) ? original : metadata.frames(original);
                            ArchiveSafety.accountBytes(expanded, repaired.length);
                            output.write(repaired);
                        } else {
                            ArchiveSafety.copyEntry(input, entry, output, expanded);
                        }
                        output.closeEntry();
                    }
                }
            }
            Files.move(temporary, source.toPath(), StandardCopyOption.REPLACE_EXISTING);
        } catch (RuntimeException failure) {
            throw new IOException("Converted class verification frames could not be rebuilt", failure);
        } finally {
            Files.deleteIfExists(temporary);
        }
    }
}
