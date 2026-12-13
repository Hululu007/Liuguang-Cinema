package tv.engine;

import com.google.gson.*;
import java.nio.file.*;
import java.net.*;
import java.util.*;
import java.util.zip.*;
import org.objectweb.asm.*;

/** All expected outputs are captured from the supplied native code with owned synthetic inputs. */
public final class NativeChallengeRegression {
    private static int checks;
    private static void check(boolean value,String label){if(!value)throw new AssertionError(label);checks++;System.out.println("PASS "+label);}
    private static byte[] bytes(JsonElement value){return value.isJsonNull()?null:HexFormat.of().parseHex(value.getAsString());}
    private static void vectors(Class<?> implementation,JsonArray cases,String label)throws Exception {
        vectors(implementation,cases,label,"czlc");
    }
    private static void vectors(Class<?> implementation,JsonArray cases,String label,String method)throws Exception {
        int index=0;
        for(var element:cases) {
            var sample=element.getAsJsonObject();
            byte[] input=bytes(sample.getAsJsonArray("inputsHex").get(0)),copy=input==null?null:input.clone();
            byte[] result=(byte[])implementation.getMethod(method,byte[].class).invoke(null,(Object)input);
            check(Arrays.equals(result,bytes(sample.get("outputHex")))&&Arrays.equals(input,copy),label+" original oracle and unchanged input "+index++);
        }
    }
    private static Path archive(Path root,byte[] library,boolean isStatic)throws Exception {
        var writer=new ClassWriter(0);String owner="com/github/catvod/spider/MyCrypto";
        writer.visit(Opcodes.V17,Opcodes.ACC_PUBLIC,owner,null,"java/lang/Object",null);
        writer.visitMethod(Opcodes.ACC_PUBLIC|Opcodes.ACC_NATIVE|(isStatic?Opcodes.ACC_STATIC:0),"czlc","([B)[B",null,null).visitEnd();
        writer.visitMethod(Opcodes.ACC_PUBLIC|Opcodes.ACC_STATIC|Opcodes.ACC_NATIVE,"czlc","(Ljava/lang/String;)[B",null,null).visitEnd();
        writer.visitMethod(Opcodes.ACC_PUBLIC|Opcodes.ACC_STATIC|Opcodes.ACC_NATIVE,"unverifiedCipher","([B[B[B)[B",null,null).visitEnd();
        writer.visitField(Opcodes.ACC_PUBLIC|Opcodes.ACC_STATIC,"initialized","I",null,null).visitEnd();
        var initializer=writer.visitMethod(Opcodes.ACC_STATIC,"<clinit>","()V",null,null);initializer.visitCode();initializer.visitIntInsn(Opcodes.BIPUSH,9);
        initializer.visitFieldInsn(Opcodes.PUTSTATIC,owner,"initialized","I");initializer.visitInsn(Opcodes.RETURN);initializer.visitMaxs(1,0);initializer.visitEnd();writer.visitEnd();
        Path file=Files.createTempFile(root,"native-challenge-",".jar");
        try(var zip=new ZipOutputStream(Files.newOutputStream(file))) {
            zip.putNextEntry(new ZipEntry(owner+".class"));zip.write(writer.toByteArray());zip.closeEntry();
            if(library!=null){zip.putNextEntry(new ZipEntry("assets/awenc-v8.so"));zip.write(library);zip.closeEntry();}
        }
        return file;
    }
    public static void main(String[] args)throws Exception {
        byte[] library=NativeOracleFixture.library(args[2]);
        var fixture=NativeOracleFixture.load(args[0],library);var cases=fixture.getAsJsonArray("cases");
        check(cases.size()>=145,"Independent inputs cover lengths, positive/negative words, signed wrap, seed normalization and random sequences");
        boolean current=NativeOracleFixture.current(library);
        vectors(PortableNativeCrypto.class,cases,"Portable",current?"czlcCurrent":"czlc");
        if(current) {
            var legacy=JsonParser.parseString(Files.readString(Path.of(args[0]))).getAsJsonObject().getAsJsonArray("cases");
            vectors(PortableNativeCrypto.class,legacy,"Legacy ABI preserved");
            vectors(PortableNativeCrypto.class,NativeOracleFixture.extra(Path.of(args[0]).getParent(),"czlc"),"Additional native overflow inputs","czlcCurrent");
        }
        boolean bounded=false;try{PortableNativeCrypto.czlc(new byte[32*1024*1024+1]);}catch(IllegalArgumentException expected){bounded=true;}
        check(bounded,"Oversized vectors fail before integer processing");
        Path root=Path.of(args[1]);Files.createDirectories(root);
        check(HexFormat.of().formatHex(java.security.MessageDigest.getInstance("SHA-256").digest(library)).equals(fixture.get("referenceLibrarySha256").getAsString()),"The original library matches the oracle identity");
        Path known=archive(root,library,true);check(PortableNativeCryptoRewriter.rewrite(known.toFile()),"Only the known static byte-array ABI bridges");
        try(var loader=new URLClassLoader(new URL[]{known.toUri().toURL()},NativeChallengeRegression.class.getClassLoader())) {
            var type=Class.forName("com.github.catvod.spider.MyCrypto",true,loader);vectors(type,cases,"Rewritten JVM");
            check(type.getField("initialized").getInt(null)==9,"Original initialization still executes");
            check(java.lang.reflect.Modifier.isNative(type.getMethod("czlc",String.class).getModifiers()),"Unverified descriptor remains native");
            check(java.lang.reflect.Modifier.isNative(type.getMethod("unverifiedCipher",byte[].class,byte[].class,byte[].class).getModifiers()),"Other unverified native operations remain native");
        }
        Path instance=archive(root,library,false);byte[] original=Files.readAllBytes(instance);
        check(!PortableNativeCryptoRewriter.rewrite(instance.toFile())&&Arrays.equals(original,Files.readAllBytes(instance)),"Instance ABI remains byte-for-byte unchanged");
        byte[] unknown=library.clone();unknown[unknown.length-1]^=1;Path changed=archive(root,unknown,true);original=Files.readAllBytes(changed);
        check(!PortableNativeCryptoRewriter.rewrite(changed.toFile())&&Arrays.equals(original,Files.readAllBytes(changed)),"Changed library cannot activate the transform");
        check(!PortableNativeCryptoRewriter.rewrite(archive(root,null,true).toFile()),"Missing native reference cannot activate the transform");
        System.out.println(checks+" native challenge checks passed");
    }
}
