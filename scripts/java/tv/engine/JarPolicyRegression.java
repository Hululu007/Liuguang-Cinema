package tv.engine;

import java.nio.file.*;
import java.util.zip.*;
import org.objectweb.asm.*;

public final class JarPolicyRegression {
    private static int checks;
    private static void check(boolean condition, String label) {
        if (!condition) throw new AssertionError(label);
        checks++;
        System.out.println("PASS " + label);
    }
    private static byte[] type(String name, boolean trap) {
        ClassWriter writer = new ClassWriter(0);
        writer.visit(Opcodes.V17, Opcodes.ACC_PUBLIC, name, null, "java/lang/Object", null);
        var init = writer.visitMethod(Opcodes.ACC_PUBLIC, "<init>", "()V", null, null);
        init.visitCode(); init.visitVarInsn(Opcodes.ALOAD, 0); init.visitMethodInsn(Opcodes.INVOKESPECIAL, "java/lang/Object", "<init>", "()V", false);
        init.visitInsn(Opcodes.RETURN); init.visitMaxs(1, 1); init.visitEnd();
        if (trap) {
            var method = writer.visitMethod(Opcodes.ACC_PUBLIC | Opcodes.ACC_STATIC, "init", "(Landroid/content/Context;)V", null, null);
            method.visitCode(); method.visitLdcInsn("tv.fixture.renamedInit"); method.visitLdcInsn("unexpected");
            method.visitMethodInsn(Opcodes.INVOKESTATIC, "java/lang/System", "setProperty", "(Ljava/lang/String;Ljava/lang/String;)Ljava/lang/String;", false);
            method.visitInsn(Opcodes.POP); method.visitInsn(Opcodes.RETURN); method.visitMaxs(2, 1); method.visitEnd();
        }
        writer.visitEnd();
        return writer.toByteArray();
    }
    public static void main(String[] args) throws Exception {
        Path root = Path.of(args[0]); Files.createDirectories(root);
        Path managed = root.resolve("repositories"); Files.createDirectories(managed);
        Path file = managed.resolve("fixture.jar"), outside = root.resolve("outside.jar");
        Files.write(outside, new byte[1]);
        try (var zip = new ZipOutputStream(Files.newOutputStream(file))) {
            for (String name : new String[] { "com/github/catvod/spider/OriginTrap", "com/github/catvod/spider/InitOrigin", "com/github/catvod/spider/Init" }) {
                zip.putNextEntry(new ZipEntry(name + ".class")); zip.write(type(name, !name.endsWith("OriginTrap"))); zip.closeEntry();
            }
        }
        check(ExternalJarLoader.isManagedLocalFile(file.toFile(), managed.toFile()) &&
            !ExternalJarLoader.isManagedLocalFile(outside.toFile(), managed.toFile()),
            "Imported repository JARs are distinguished from arbitrary local files without a production test bypass");
        check(!ExternalJarLoader.isManagedLocalFile(managed.toFile(), managed.toFile()) &&
            !ExternalJarLoader.isManagedLocalFile(managed.resolve("missing.jar").toFile(), managed.toFile()),
            "Directories and missing paths never become executable local JARs");
        System.setProperty("tv.spider.dataDir", root.resolve("runtime").toString());
        System.clearProperty("tv.fixture.renamedInit");
        var spider = new ExternalJarLoader(new DesktopApplication()).createSpider(file.toUri().toString(), "csp_OriginTrap");
        check(System.getProperty("tv.fixture.renamedInit") == null,
            "The host SDK initializer owns context binding; external Init and renamed helpers cannot run arbitrary bootstrap flows");
        spider.destroy();
        System.out.println(checks + " JAR policy checks passed");
    }
}
