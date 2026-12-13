package tv.engine;

import java.nio.file.*;
import java.net.*;
import java.util.zip.*;
import java.util.*;
import java.lang.reflect.*;
import org.objectweb.asm.*;

public final class AdapterExecutionRegression {
    private static int checks;
    private static void check(boolean value,String label){if(!value)throw new AssertionError(label);checks++;System.out.println("PASS "+label);}
    private static byte[] fixture(){
        var writer=new ClassWriter(0);writer.visit(Opcodes.V17,Opcodes.ACC_PUBLIC,"fixture/ExecutableCalls",null,"java/lang/Object",null);
        var exec=writer.visitMethod(Opcodes.ACC_PUBLIC|Opcodes.ACC_STATIC,"exec","()Ljava/lang/Process;",null,null);
        exec.visitCode();exec.visitMethodInsn(Opcodes.INVOKESTATIC,"java/lang/Runtime","getRuntime","()Ljava/lang/Runtime;",false);
        exec.visitLdcInsn("liuguang-test-command-that-does-not-exist");exec.visitMethodInsn(Opcodes.INVOKEVIRTUAL,"java/lang/Runtime","exec","(Ljava/lang/String;)Ljava/lang/Process;",false);
        exec.visitInsn(Opcodes.ARETURN);exec.visitMaxs(2,0);exec.visitEnd();
        var load=writer.visitMethod(Opcodes.ACC_PUBLIC|Opcodes.ACC_STATIC,"load","()V",null,null);
        load.visitCode();load.visitLdcInsn("liuguang-test-library-that-does-not-exist");load.visitMethodInsn(Opcodes.INVOKESTATIC,"java/lang/System","loadLibrary","(Ljava/lang/String;)V",false);
        load.visitInsn(Opcodes.RETURN);load.visitMaxs(1,0);load.visitEnd();
        var handle=writer.visitMethod(Opcodes.ACC_PUBLIC|Opcodes.ACC_STATIC,"handle","()Ljava/lang/invoke/MethodHandle;",null,null);
        handle.visitCode();handle.visitLdcInsn(new Handle(Opcodes.H_INVOKEVIRTUAL,"java/lang/Runtime","exec","(Ljava/lang/String;)Ljava/lang/Process;",false));
        handle.visitInsn(Opcodes.ARETURN);handle.visitMaxs(1,0);handle.visitEnd();
        var safe=writer.visitMethod(Opcodes.ACC_PUBLIC|Opcodes.ACC_STATIC,"catalog","()Ljava/lang/String;",null,null);
        safe.visitCode();safe.visitLdcInsn("{\"list\":[]}");safe.visitInsn(Opcodes.ARETURN);safe.visitMaxs(1,0);safe.visitEnd();writer.visitEnd();return writer.toByteArray();
    }
    public static void main(String[] args)throws Throwable {
        Path root=Path.of(args[0]);Files.createDirectories(root);Path original=root.resolve("fixture.jar");
        try(var out=new ZipOutputStream(Files.newOutputStream(original))){
            for(var entry:Map.of("fixture/ExecutableCalls.class",fixture(),"assets/native.so",new byte[]{0x7f,'E','L','F'},
                    "assets/pvideo",new byte[]{0x7f,'E','L','F'},"assets/data.bin",new byte[]{1,2,3},"assets/rule.json","{}".getBytes()).entrySet()){
                out.putNextEntry(new ZipEntry(entry.getKey()));out.write(entry.getValue());out.closeEntry();
            }
        }
        byte[] source=Files.readAllBytes(original);var guarded=AdapterBytecodePolicy.prepare(original.toFile(),root.resolve("guarded").toFile());
        var updated=AdapterBytecodePolicy.prepare(original.toFile(),root.resolve("guarded").toFile(),"updated-policy-runtime");
        check(!guarded.equals(updated),"An engine update invalidates guarded caches for ordinary JVM archives too");
        check(Arrays.equals(source,Files.readAllBytes(original)),"Original external archives remain unchanged; policy uses a derived cache");
        try(var zip=new ZipFile(guarded)){
            check(zip.getEntry("assets/native.so")==null&&zip.getEntry("assets/pvideo")==null,"Named and extensionless ELF helpers are excluded before adapters can extract them");
            check(zip.getEntry("assets/data.bin")!=null&&zip.getEntry("assets/rule.json")!=null,"Ordinary protocol data and declarative rules remain available");
        }
        try(var loader=new URLClassLoader(new URL[]{guarded.toURI().toURL()},AdapterExecutionRegression.class.getClassLoader())){
            var type=Class.forName("fixture.ExecutableCalls",true,loader);
            for(String name:List.of("exec","load")){
                Throwable caught=null;try{type.getMethod(name).invoke(null);}catch(InvocationTargetException error){caught=error.getCause();}
                check(caught instanceof AdapterExecutionPolicy.Blocked,"External "+name+" calls are refused before reaching OS APIs");
                var response=Bridge.errorResponse("fixture",caught);
                check(response.get("errorCode").getAsString().equals("external-operation-blocked"),"A blocked "+name+" operation has an explicit safe UI reason");
            }
            var handle=(java.lang.invoke.MethodHandle)type.getMethod("handle").invoke(null);boolean blocked=false;
            try{Process ignored=(Process)handle.invokeExact(Runtime.getRuntime(),"liuguang-test-command-that-does-not-exist");}catch(AdapterExecutionPolicy.Blocked expected){blocked=true;}
            check(blocked,"Direct method handles cannot bypass the process-operation rewrite");
            check(type.getMethod("catalog").invoke(null).equals("{\"list\":[]}"),"Safe catalog bytecode retains its original behavior");
        }
        System.out.println(checks+" adapter execution checks passed");
    }
}
