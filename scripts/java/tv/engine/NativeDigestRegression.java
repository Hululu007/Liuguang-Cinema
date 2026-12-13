package tv.engine;

import com.google.gson.*;
import java.nio.file.*;
import java.net.*;
import java.util.*;
import java.util.zip.*;
import org.objectweb.asm.*;

/** Chosen-input outputs were captured from the identified native library, then independently checked. */
public final class NativeDigestRegression {
    private static int checks;
    private static void check(boolean value,String label){if(!value)throw new AssertionError(label);checks++;System.out.println("PASS "+label);}
    private static Path archive(Path root,byte[] library)throws Exception {
        return archive(root,library,false);
    }
    private static Path archive(Path root,byte[] library,boolean instanceSha1)throws Exception {
        var writer=new ClassWriter(0);writer.visit(Opcodes.V17,Opcodes.ACC_PUBLIC,"com/github/catvod/spider/MyCrypto",null,"java/lang/Object",null);
        for(String name:List.of("md5","sha1","sha256","hmacSha1","hmacSha256","MyXo"))writer.visitMethod(Opcodes.ACC_PUBLIC|Opcodes.ACC_NATIVE|(instanceSha1&&name.equals("sha1")?0:Opcodes.ACC_STATIC),name,name.startsWith("hmac")?"([B[B)[B":"([B)[B",null,null).visitEnd();
        writer.visitMethod(Opcodes.ACC_PUBLIC|Opcodes.ACC_STATIC|Opcodes.ACC_NATIVE,"sha256","(Ljava/lang/String;)[B",null,null).visitEnd();
        writer.visitMethod(Opcodes.ACC_PUBLIC|Opcodes.ACC_NATIVE,"hmacSha1","([B)[B",null,null).visitEnd();
        writer.visitMethod(Opcodes.ACC_PUBLIC|Opcodes.ACC_STATIC|Opcodes.ACC_NATIVE,"unverifiedCipher","([B[B[B)[B",null,null).visitEnd();
        writer.visitField(Opcodes.ACC_PUBLIC|Opcodes.ACC_STATIC,"initialized","I",null,null).visitEnd();
        var initializer=writer.visitMethod(Opcodes.ACC_STATIC,"<clinit>","()V",null,null);initializer.visitCode();initializer.visitIntInsn(Opcodes.BIPUSH,7);
        initializer.visitFieldInsn(Opcodes.PUTSTATIC,"com/github/catvod/spider/MyCrypto","initialized","I");initializer.visitInsn(Opcodes.RETURN);initializer.visitMaxs(1,0);initializer.visitEnd();writer.visitEnd();
        Path file=Files.createTempFile(root,"native-digests-",".jar");
        try(var zip=new ZipOutputStream(Files.newOutputStream(file))) {
            zip.putNextEntry(new ZipEntry("com/github/catvod/spider/MyCrypto.class"));zip.write(writer.toByteArray());zip.closeEntry();
            if(library!=null){zip.putNextEntry(new ZipEntry("assets/awenc-v8.so"));zip.write(library);zip.closeEntry();}
        }
        return file;
    }
    private static void vectors(Class<?> implementation,JsonArray cases,String label)throws Exception {
        int index=0;
        for(var element:cases) {
            var sample=element.getAsJsonObject();String method=sample.get("method").getAsString();var inputs=sample.getAsJsonArray("inputsHex");
            Object[] arguments=new Object[inputs.size()];Class<?>[] parameters=new Class<?>[inputs.size()];
            for(int i=0;i<inputs.size();i++){arguments[i]=HexFormat.of().parseHex(inputs.get(i).getAsString());parameters[i]=byte[].class;}
            byte[] result=(byte[])implementation.getMethod(method,parameters).invoke(null,arguments);
            check(Arrays.equals(result,HexFormat.of().parseHex(sample.get("outputHex").getAsString())),label+" native oracle "+index+++" "+method);
        }
    }
    public static void main(String[] args)throws Exception {
        byte[] library=NativeOracleFixture.library(args[2]);
        var fixture=NativeOracleFixture.load(args[0],library);var cases=fixture.getAsJsonArray("cases");
        vectors(PortableNativeCrypto.class,cases,"Portable");
        var bytesFixture=args.length>3?NativeOracleFixture.load(args[3],library):null;
        if(bytesFixture!=null){check(bytesFixture.get("referenceLibrarySha256").equals(fixture.get("referenceLibrarySha256")),"Byte and digest oracles identify the same actual library");vectors(PortableNativeCrypto.class,bytesFixture.getAsJsonArray("cases"),"Portable bytes");}
        byte[] message={0,1,-1,7},key={9,8,0,-1},copy=message.clone(),keyCopy=key.clone();PortableNativeCrypto.hmacSha256(message,key);PortableNativeCrypto.md5(message);PortableNativeCrypto.MyXo(message);
        check(Arrays.equals(copy,message)&&Arrays.equals(keyCopy,key),"Hash, HMAC and byte transforms leave source data and keys unchanged");
        boolean invalid=false;try{PortableNativeCrypto.sha1(null);}catch(NullPointerException expected){invalid=true;}
        check(invalid,"A null digest input cannot return a fabricated success value");
        byte[] oversized=new byte[32*1024*1024+1];boolean dataBound=false,keyBound=false;
        try{PortableNativeCrypto.sha256(oversized);}catch(IllegalArgumentException expected){dataBound=true;}
        try{PortableNativeCrypto.hmacSha1(message,oversized);}catch(IllegalArgumentException expected){keyBound=true;}
        check(dataBound&&keyBound,"Message and HMAC key bounds are checked before cryptographic execution");
        Path root=Path.of(args[1]);Files.createDirectories(root);
        check(HexFormat.of().formatHex(java.security.MessageDigest.getInstance("SHA-256").digest(library)).equals(fixture.get("referenceLibrarySha256").getAsString()),"Oracle reference library identity matches the supplied resource");
        Path known=archive(root,library);check(PortableNativeCryptoRewriter.rewrite(known.toFile()),"The verified native ABI receives its hash and HMAC bridges");
        try(var loader=new URLClassLoader(new URL[]{known.toUri().toURL()},NativeDigestRegression.class.getClassLoader())) {
            var type=Class.forName("com.github.catvod.spider.MyCrypto",true,loader);vectors(type,cases,"Rewritten JVM");
            if(bytesFixture!=null)vectors(type,bytesFixture.getAsJsonArray("cases"),"Rewritten JVM bytes");
            check(type.getField("initialized").getInt(null)==7,"The original class initializer still executes");
            check(java.lang.reflect.Modifier.isNative(type.getMethod("sha256",String.class).getModifiers()),"An unverified digest descriptor stays native");
            check(java.lang.reflect.Modifier.isNative(type.getMethod("hmacSha1",byte[].class).getModifiers()),"An instance method cannot activate a static native bridge");
            check(java.lang.reflect.Modifier.isNative(type.getMethod("unverifiedCipher",byte[].class,byte[].class,byte[].class).getModifiers()),"Unverified cipher methods remain untouched");
        }
        Path instance=archive(root,library,true);check(PortableNativeCryptoRewriter.rewrite(instance.toFile()),"Verified static digests still bridge alongside an unsupported instance variant");
        try(var loader=new URLClassLoader(new URL[]{instance.toUri().toURL()},NativeDigestRegression.class.getClassLoader())) {
            var type=Class.forName("com.github.catvod.spider.MyCrypto",true,loader);
            check(java.lang.reflect.Modifier.isNative(type.getMethod("sha1",byte[].class).getModifiers()),"The exact digest descriptor still cannot bridge when its static ABI flag is absent");
        }
        byte[] unknown=library.clone();unknown[unknown.length-1]^=1;Path changed=archive(root,unknown);byte[] original=Files.readAllBytes(changed);
        check(!PortableNativeCryptoRewriter.rewrite(changed.toFile())&&Arrays.equals(original,Files.readAllBytes(changed)),"A different native library cannot activate a digest bridge by method name");
        check(!PortableNativeCryptoRewriter.rewrite(archive(root,null).toFile()),"A missing native reference cannot activate the ABI bridge");
        System.out.println(checks+" native digest checks passed");
    }
}
