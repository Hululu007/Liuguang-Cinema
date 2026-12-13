package tv.engine;

import java.nio.file.*;
import java.util.*;
import java.util.concurrent.TimeUnit;
import java.util.zip.*;

/** Verifies actual cache reuse across separate JVMs and different engine containers. */
public final class RuntimeCacheRegression {
    private static void check(boolean value,String name) {
        if(!value)throw new AssertionError(name);System.out.println("PASS "+name);
    }
    private static long count(Path profile)throws Exception {
        try(var files=Files.list(profile.resolve("jar-cache/jvm"))) {return files.filter(p->p.toString().endsWith(".jar")).count();}
    }
    private static void load(Path engine,Path reference,Path profile,Path output,String label)throws Exception {
        Path helper=Path.of(RuntimeCacheRegression.class.getProtectionDomain().getCodeSource().getLocation().toURI());
        Path java=Path.of(System.getProperty("java.home"),"bin","java.exe");
        if(!Files.isRegularFile(java))java=java.resolveSibling("java");
        var command=List.of(java.toString(),"-Dtv.engine.allowLocalJars=true","-Xmx384m","-cp",helper+System.getProperty("path.separator")+engine,
                RuntimeCacheRegression.class.getName(),"--load",reference.toString(),profile.toString());
        var process=new ProcessBuilder(command).redirectErrorStream(true).redirectOutput(output.resolve(label+".log").toFile()).start();
        if(!process.waitFor(45,TimeUnit.SECONDS)){process.destroyForcibly();throw new AssertionError("Cache child timed out: "+label);}
        check(process.exitValue()==0,"Cache fixture loads with "+label);
    }
    public static void main(String[] args)throws Exception {
        if(args.length==3&&args[0].equals("--load")) {
            System.setProperty("tv.spider.dataDir",args[2]);
            try {
                new ExternalJarLoader(new DesktopApplication()).createSpider(Path.of(args[1]).toUri().toString(),"csp_FirstAidCAT");
                System.exit(0);
            }catch(Throwable failure){System.err.println(Bridge.errorResponse("cache-fixture",failure));System.exit(1);}
        }
        Path reference=Path.of(args[0]).toAbsolutePath();Path root=Path.of(args[1]).toAbsolutePath();Files.createDirectories(root);
        Path profile=Files.createTempDirectory(root,"profile-");
        Path engine=Path.of(ExternalJarLoader.class.getProtectionDomain().getCodeSource().getLocation().toURI());
        Path copy=root.resolve("engine-identical-copy.jar");Files.copy(engine,copy,StandardCopyOption.REPLACE_EXISTING);
        load(engine,reference,profile,root,"original");check(count(profile)==1,"The first engine creates one converted cache entry");
        load(copy,reference,profile,root,"same-content-new-path");check(count(profile)==1,"Changing only the engine path reuses its converted cache");
        Path changed=root.resolve("engine-marker-next.jar");
        try(var input=new ZipFile(copy.toFile());var output=new ZipOutputStream(Files.newOutputStream(changed))) {
            for(var entry:Collections.list(input.entries())) {
                if(entry.isDirectory())continue;output.putNextEntry(new ZipEntry(entry.getName()));
                try(var stream=input.getInputStream(entry)){stream.transferTo(output);}output.closeEntry();
            }
            output.putNextEntry(new ZipEntry("runtime-cache-regression-marker"));output.write(new byte[]{1});output.closeEntry();
        }
        Files.move(changed,copy,StandardCopyOption.REPLACE_EXISTING);
        load(copy,reference,profile,root,"changed-content-same-path");check(count(profile)==2,"Changing engine content invalidates its old conversion at the same path");
        load(engine,reference,profile,root,"original-again");check(count(profile)==2,"Returning to an unchanged engine reuses its own cache");
        System.out.println("8 engine cache checks passed");
    }
}
