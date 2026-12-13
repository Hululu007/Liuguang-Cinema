package tv.engine;

import java.io.*;
import java.nio.file.*;
import java.security.MessageDigest;
import java.util.*;
import java.util.zip.*;
import org.objectweb.asm.*;

/** A compatibility guard for direct executable operations; this is not an OS sandbox. */
final class AdapterBytecodePolicy {
    private static final String POLICY="tv/engine/AdapterExecutionPolicy";
    private record Target(String name,String descriptor){}
    private static Target target(String owner,String name,String descriptor) {
        if(owner.equals("java/lang/Runtime") && name.equals("exec") && descriptor.endsWith(")Ljava/lang/Process;"))
            return new Target(name,"(Ljava/lang/Runtime;"+descriptor.substring(1));
        if(owner.equals("java/lang/ProcessBuilder") && name.equals("start") && descriptor.equals("()Ljava/lang/Process;"))
            return new Target(name,"(Ljava/lang/ProcessBuilder;)Ljava/lang/Process;");
        if(owner.equals("java/lang/ProcessBuilder") && name.equals("startPipeline") && descriptor.equals("(Ljava/util/List;)Ljava/util/List;"))
            return new Target(name,descriptor);
        if((owner.equals("java/lang/System") || owner.equals("java/lang/Runtime")) &&
                (name.equals("load") || name.equals("loadLibrary")) && descriptor.equals("(Ljava/lang/String;)V"))
            return new Target(name,owner.endsWith("Runtime")?"(Ljava/lang/Runtime;Ljava/lang/String;)V":descriptor);
        return null;
    }
    private static Handle guard(Handle handle,boolean[] changed) {
        Target target=target(handle.getOwner(),handle.getName(),handle.getDesc());
        if(target==null)return handle;
        changed[0]=true;return new Handle(Opcodes.H_INVOKESTATIC,POLICY,target.name,target.descriptor,false);
    }
    static byte[] rewrite(byte[] original) {
        var reader=new ClassReader(original);var writer=new ClassWriter(reader,0);boolean[] changed={false};
        reader.accept(new ClassVisitor(Opcodes.ASM9,writer){
            @Override public MethodVisitor visitMethod(int access,String name,String descriptor,String signature,String[] exceptions){
                return new MethodVisitor(Opcodes.ASM9,super.visitMethod(access,name,descriptor,signature,exceptions)){
                    @Override public void visitMethodInsn(int opcode,String owner,String method,String desc,boolean itf){
                        Target target=target(owner,method,desc);
                        if(target==null){super.visitMethodInsn(opcode,owner,method,desc,itf);return;}
                        changed[0]=true;super.visitMethodInsn(Opcodes.INVOKESTATIC,POLICY,target.name,target.descriptor,false);
                    }
                    @Override public void visitLdcInsn(Object value){super.visitLdcInsn(value instanceof Handle handle?guard(handle,changed):value);}
                    @Override public void visitInvokeDynamicInsn(String method,String desc,Handle bootstrap,Object... arguments){
                        Object[] guarded=arguments.clone();for(int i=0;i<guarded.length;i++)if(guarded[i] instanceof Handle h)guarded[i]=guard(h,changed);
                        super.visitInvokeDynamicInsn(method,desc,guard(bootstrap,changed),guarded);
                    }
                };
            }
        },0);
        return changed[0]?writer.toByteArray():original;
    }
    private static boolean executable(String name,byte[] bytes){
        String lower=name.toLowerCase(Locale.ROOT);
        if(lower.matches(".*\\.(?:exe|dll|so|dylib|com|scr|bat|cmd|ps1)$"))return true;
        if(bytes.length>=4 && bytes[0]==0x7f && bytes[1]=='E' && bytes[2]=='L' && bytes[3]=='F')return true;
        if(bytes.length>=64 && bytes[0]=='M' && bytes[1]=='Z'){
            long pe=Integer.toUnsignedLong(java.nio.ByteBuffer.wrap(bytes,60,4).order(java.nio.ByteOrder.LITTLE_ENDIAN).getInt());
            return pe<=bytes.length-4 && bytes[(int)pe]=='P' && bytes[(int)pe+1]=='E' && bytes[(int)pe+2]==0 && bytes[(int)pe+3]==0;
        }
        return false;
    }
    static File prepare(File source,File directory)throws IOException {
        return prepare(source,directory,"v1");
    }
    static File prepare(File source,File directory,String runtimeIdentity)throws IOException {
        ArchiveSafety.validateArchive(source);
        directory.mkdirs();
        String hash;
        try(var input=Files.newInputStream(source.toPath())){
            var digest=MessageDigest.getInstance("SHA-256");byte[] buffer=new byte[16384];int count;
            while((count=input.read(buffer))!=-1)digest.update(buffer,0,count);
            digest.update(runtimeIdentity.getBytes(java.nio.charset.StandardCharsets.UTF_8));
            hash=HexFormat.of().formatHex(digest.digest());
        }catch(java.security.NoSuchAlgorithmException impossible){throw new IOException(impossible);}
        Path output=directory.toPath().resolve(hash+"-no-exec-v1.jar");
        if(Files.isRegularFile(output))return output.toFile();
        Path temporary=Files.createTempFile(directory.toPath(),"guard-",".tmp");
        try{
            try(var input=new ZipFile(source);var target=new ZipOutputStream(Files.newOutputStream(temporary))){
                long[] expanded={0};
                for(var entry:Collections.list(input.entries())){
                    String name=entry.getName();ArchiveSafety.validateEntryName(name);if(entry.isDirectory())continue;
                    if(name.startsWith("META-INF/") && name.matches("(?i).*\\.(?:SF|DSA|RSA)$"))continue;
                    byte[] bytes=ArchiveSafety.readEntry(input,entry,name.endsWith(".class")?ArchiveSafety.MAX_CLASS_BYTES:ArchiveSafety.MAX_ENTRY_BYTES);ArchiveSafety.accountBytes(expanded,bytes.length);
                    if(executable(name,bytes))continue;
                    if(name.endsWith(".class"))bytes=rewrite(bytes);
                    target.putNextEntry(new ZipEntry(name));target.write(bytes);target.closeEntry();
                }
            }
            ArchiveSafety.validateArchive(temporary.toFile());Files.move(temporary,output,StandardCopyOption.REPLACE_EXISTING);
            return output.toFile();
        }finally{Files.deleteIfExists(temporary);}
    }
}
