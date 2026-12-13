package tv.engine;

import com.google.gson.*;
import java.io.*;
import java.net.*;
import java.nio.file.*;
import java.security.MessageDigest;
import java.util.*;
import java.util.zip.*;
import org.objectweb.asm.*;

/** Oracle vectors come from the original native code, never from the portable implementation. */
public final class NativeCryptoRegression {
    private static int checks;
    private static void check(boolean value,String label) {
        if(!value)throw new AssertionError(label);checks++;System.out.println("PASS "+label);
    }
    private static Path archive(Path root,byte[] library,String descriptor)throws Exception {
        var writer=new ClassWriter(0);
        writer.visit(Opcodes.V17,Opcodes.ACC_PUBLIC,"com/github/catvod/spider/MyCrypto",null,"java/lang/Object",null);
        writer.visitMethod(Opcodes.ACC_PUBLIC|Opcodes.ACC_STATIC|Opcodes.ACC_NATIVE,"extDe",descriptor,null,null).visitEnd();
        writer.visitMethod(Opcodes.ACC_PUBLIC|Opcodes.ACC_STATIC|Opcodes.ACC_NATIVE,"get","([B)[B",null,null).visitEnd();writer.visitEnd();
        Path file=Files.createTempFile(root,"native-crypto-",".jar");
        try(var zip=new ZipOutputStream(Files.newOutputStream(file))) {
            zip.putNextEntry(new ZipEntry("com/github/catvod/spider/MyCrypto.class"));zip.write(writer.toByteArray());zip.closeEntry();
            var host=new ClassWriter(0);host.visit(Opcodes.V17,Opcodes.ACC_PUBLIC,"com/github/catvod/spider/AwInit",null,"java/lang/Object",null);
            var context=host.visitMethod(Opcodes.ACC_PUBLIC|Opcodes.ACC_STATIC,"context","()Landroid/app/Application;",null,null);
            context.visitCode();context.visitInsn(Opcodes.ACONST_NULL);context.visitInsn(Opcodes.ARETURN);context.visitMaxs(1,0);context.visitEnd();
            var init=host.visitMethod(Opcodes.ACC_PUBLIC|Opcodes.ACC_STATIC,"init","(Landroid/content/Context;)V",null,null);
            init.visitCode();init.visitTypeInsn(Opcodes.NEW,"java/lang/AssertionError");init.visitInsn(Opcodes.DUP);
            init.visitMethodInsn(Opcodes.INVOKESPECIAL,"java/lang/AssertionError","<init>","()V",false);init.visitInsn(Opcodes.ATHROW);init.visitMaxs(2,1);init.visitEnd();host.visitEnd();
            zip.putNextEntry(new ZipEntry("com/github/catvod/spider/AwInit.class"));zip.write(host.toByteArray());zip.closeEntry();
            if(library!=null) {zip.putNextEntry(new ZipEntry("assets/awenc-v8.so"));zip.write(library);zip.closeEntry();}
        }
        return file;
    }
    public static void main(String[] args)throws Exception {
        byte[] reference=args.length>2?NativeOracleFixture.library(args[2]):null;
        var fixture=NativeOracleFixture.load(args[0],reference);
        var cases=fixture.getAsJsonArray("cases");
        for(int i=0;i<cases.size();i++) {
            var sample=cases.get(i).getAsJsonObject();
            byte[] expected=sample.get("outputHex").isJsonNull()?null:HexFormat.of().parseHex(sample.get("outputHex").getAsString());
            check(Arrays.equals(expected,PortableNativeCrypto.decodeAmnsExt(sample.get("input").getAsString())),
                    "Original native configuration oracle case "+i);
        }
        check(PortableNativeCrypto.decodeAmnsExt(null)==null,"Null configurations do not fabricate decoded content");
        boolean bounded=false;try{PortableNativeCrypto.decodeAmnsExt("0".repeat(32*1024*1024+1));}catch(IllegalArgumentException expected){bounded=true;}
        check(bounded,"Oversized source configurations fail before allocating an output buffer");
        Path root=Path.of(args[1]);Files.createDirectories(root);
        if(args.length>2) {
            byte[] library=reference;
            check(HexFormat.of().formatHex(MessageDigest.getInstance("SHA-256").digest(library)).equals(fixture.get("referenceLibrarySha256").getAsString()),
                    "The supplied library is the exact reference used by the native oracle");
            Path known=archive(root,library,"(Ljava/lang/String;)[B");
            check(PortableNativeCryptoRewriter.rewrite(known.toFile()),"A recognized reference ABI receives the portable method bridge");
            var host=new DesktopApplication();
            try(var loader=new URLClassLoader(new URL[]{known.toUri().toURL()},NativeCryptoRegression.class.getClassLoader())) {
                Class<?> type=Class.forName("com.github.catvod.spider.MyCrypto",true,loader);
                var sample=cases.get(6).getAsJsonObject();
                byte[] actual=(byte[])type.getMethod("extDe",String.class).invoke(null,sample.get("input").getAsString());
                check(Arrays.equals(actual,HexFormat.of().parseHex(sample.get("outputHex").getAsString())),
                        "Rewritten JVM bytecode executes the original native result without loading the library");
                check(java.lang.reflect.Modifier.isNative(type.getMethod("get",byte[].class).getModifiers()),
                        "Unverified native operations remain untouched and cannot report fake success");
                var context=Class.forName("com.github.catvod.spider.AwInit",true,loader).getMethod("context").invoke(null);
                check(NativeOracleFixture.current(library)?context==host:context==null,
                        "Only the observed SDK binds its context accessor to the actual owning host without executing init helpers");
            }
            byte[] unknown=library.clone();unknown[unknown.length-1]^=1;
            Path changed=archive(root,unknown,"(Ljava/lang/String;)[B");byte[] before=Files.readAllBytes(changed);
            check(!PortableNativeCryptoRewriter.rewrite(changed.toFile())&&Arrays.equals(before,Files.readAllBytes(changed)),
                    "An unknown library is preserved byte-for-byte instead of receiving an unverified algorithm");
            check(!PortableNativeCryptoRewriter.rewrite(archive(root,library,"()[B").toFile()),"A different native method descriptor cannot activate the bridge");
            check(!PortableNativeCryptoRewriter.rewrite(archive(root,null,"(Ljava/lang/String;)[B").toFile()),"A method name alone cannot authorize native substitution");
        }
        if(args.length>4) {
            byte[] actual=PortableNativeCrypto.decodeAmnsExt(Files.readString(Path.of(args[3])));
            check(Arrays.equals(actual,Files.readAllBytes(Path.of(args[4])))&&JsonParser.parseString(new String(actual,java.nio.charset.StandardCharsets.UTF_8)).isJsonObject(),
                    "Actual encrypted catalog configuration matches the native JSON result byte-for-byte");
        }
        System.out.println(checks+" native crypto checks passed");
    }
}
