package tv.engine;

import com.google.gson.*;
import java.nio.file.*;
import java.net.URLClassLoader;
import java.util.*;
import java.util.zip.*;
import org.objectweb.asm.*;

/** Independent current-ELF AES observations, including malformed ciphertext rejection. */
public final class NativeCipherRegression {
    private static int checks;
    private static void check(boolean value,String label) {
        if(!value)throw new AssertionError(label);checks++;System.out.println("PASS "+label);
    }
    private static Path archive(Path root,byte[] library)throws Exception {
        var writer=new ClassWriter(0);String owner="com/github/catvod/spider/MyCrypto";
        writer.visit(Opcodes.V17,Opcodes.ACC_PUBLIC,owner,null,"java/lang/Object",null);
        for(String name:List.of("aesCbcEncrypt","aesCbcDecrypt","aesEcbEncrypt","aesEcbDecrypt"))
            writer.visitMethod(Opcodes.ACC_PUBLIC|Opcodes.ACC_STATIC|Opcodes.ACC_NATIVE,name,
                name.contains("Cbc")?"([B[B[B)[B":"([B[B)[B",null,null).visitEnd();
        writer.visitMethod(Opcodes.ACC_PUBLIC|Opcodes.ACC_STATIC|Opcodes.ACC_NATIVE,"aesCbcDecrypt","(Ljava/lang/String;)[B",null,null).visitEnd();
        writer.visitMethod(Opcodes.ACC_PUBLIC|Opcodes.ACC_STATIC|Opcodes.ACC_NATIVE,"unverifiedCipher","([B[B[B)[B",null,null).visitEnd();
        writer.visitEnd();Path file=Files.createTempFile(root,"native-ciphers-",".jar");
        try(var zip=new ZipOutputStream(Files.newOutputStream(file))) {
            zip.putNextEntry(new ZipEntry(owner+".class"));zip.write(writer.toByteArray());zip.closeEntry();
            zip.putNextEntry(new ZipEntry("assets/awenc-v8.so"));zip.write(library);zip.closeEntry();
        }
        return file;
    }
    private static void vectors(Class<?> type,JsonArray cases,String label)throws Exception {
        int index=0;
        for(var element:cases) {
            var sample=element.getAsJsonObject();var values=sample.getAsJsonArray("inputsHex");
            Object[] inputs=new Object[values.size()];byte[][] originals=new byte[values.size()][];
            Class<?>[] types=new Class<?>[values.size()];Arrays.fill(types,byte[].class);
            for(int i=0;i<values.size();i++){byte[] bytes=HexFormat.of().parseHex(values.get(i).getAsString());inputs[i]=bytes;originals[i]=bytes.clone();}
            byte[] actual=(byte[])type.getMethod(sample.get("method").getAsString(),types).invoke(null,inputs);
            byte[] expected=sample.get("outputHex").isJsonNull()?null:HexFormat.of().parseHex(sample.get("outputHex").getAsString());
            boolean unchanged=true;for(int i=0;i<inputs.length;i++)unchanged&=Arrays.equals((byte[])inputs[i],originals[i]);
            check(Arrays.equals(actual,expected)&&unchanged,label+" independent AES output and unchanged inputs "+index++);
        }
    }
    public static void main(String[] args)throws Exception {
        Path root=Path.of(args[0]);Files.createDirectories(root);byte[] library=NativeOracleFixture.library(args[1]);
        check(NativeOracleFixture.current(library),"AES bridge is tested against the observed exact ARM64 library");
        var cases=NativeOracleFixture.extra(Path.of(args[2]).getParent(),"aes");
        check(cases.size()==118,"AES observations cover 128/192/256-bit keys, empty/aligned/unaligned payloads and corrupt ciphertext");
        vectors(PortableNativeCrypto.class,cases,"Portable");
        Path known=archive(root,library);check(PortableNativeCryptoRewriter.rewrite(known.toFile()),"Only the observed AES ABI receives portable implementations");
        try(var loader=new URLClassLoader(new java.net.URL[]{known.toUri().toURL()},NativeCipherRegression.class.getClassLoader())) {
            var type=Class.forName("com.github.catvod.spider.MyCrypto",true,loader);vectors(type,cases,"Rewritten JVM");
            check(java.lang.reflect.Modifier.isNative(type.getMethod("aesCbcDecrypt",String.class).getModifiers()),"A different cipher descriptor remains native");
            check(java.lang.reflect.Modifier.isNative(type.getMethod("unverifiedCipher",byte[].class,byte[].class,byte[].class).getModifiers()),"Unobserved cipher operations remain native");
        }
        byte[] unknown=library.clone();unknown[unknown.length-1]^=1;Path changed=archive(root,unknown);byte[] before=Files.readAllBytes(changed);
        check(!PortableNativeCryptoRewriter.rewrite(changed.toFile())&&Arrays.equals(before,Files.readAllBytes(changed)),"Unknown libraries cannot activate AES substitution");
        boolean rejected=false;try{PortableNativeCrypto.aesCbcEncrypt(new byte[1],new byte[16],new byte[15]);}catch(IllegalArgumentException expected){rejected=true;}
        check(rejected,"An invalid CBC IV cannot silently select ECB or fabricate ciphertext");
        System.out.println(checks+" native cipher checks passed");
    }
}
