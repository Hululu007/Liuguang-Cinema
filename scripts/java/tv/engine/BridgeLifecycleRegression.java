package tv.engine;

import com.google.gson.*;
import java.nio.file.*;
import java.nio.charset.StandardCharsets;
import java.util.*;
import java.util.concurrent.*;
import java.util.zip.*;

/** The dedicated IPC host must exit when its owner closes input, even if an adapter owns threads. */
public final class BridgeLifecycleRegression {
    private static int checks;
    private static void check(boolean value,String label){if(!value)throw new AssertionError(label);checks++;System.out.println("PASS "+label);}
    private static Path fixture(Path root)throws Exception {
        Path source=root.resolve("source/com/github/catvod/spider/EofFixture.java"),classes=root.resolve("classes");Files.createDirectories(source.getParent());Files.createDirectories(classes);
        Files.writeString(source,"""
                package com.github.catvod.spider;
                public final class EofFixture extends com.github.catvod.crawler.Spider {
                    public String homeContent(boolean filter) {
                        Thread worker=new Thread(()->{try{Thread.sleep(600000);}catch(InterruptedException ignored){}},"fixture-non-daemon");
                        worker.setDaemon(false);worker.start();
                        try{Thread.sleep(200);}catch(InterruptedException interrupted){throw new IllegalStateException("fixture request was interrupted",interrupted);}
                        return "{\\\"class\\\":[],\\\"list\\\":[]}";
                    }
                }
                """);
        var compiler=javax.tools.ToolProvider.getSystemJavaCompiler();
        if(compiler==null||compiler.run(null,null,null,"-encoding","UTF-8","-classpath",System.getProperty("java.class.path"),"-d",classes.toString(),source.toString())!=0)throw new AssertionError("Lifecycle fixture compilation failed");
        Path jar=root.resolve("source.jar");try(var output=new ZipOutputStream(Files.newOutputStream(jar))){output.putNextEntry(new ZipEntry("com/github/catvod/spider/EofFixture.class"));output.write(Files.readAllBytes(classes.resolve("com/github/catvod/spider/EofFixture.class")));output.closeEntry();}return jar;
    }
    private static void run(Path root,Path fixture,boolean loadAdapter,boolean oneShot)throws Exception {
        Path java=Path.of(System.getProperty("java.home"),"bin","java.exe");if(!Files.exists(java))java=java.resolveSibling("java");
        Path engine=Path.of(Bridge.class.getProtectionDomain().getCodeSource().getLocation().toURI());
        var builder=new ProcessBuilder(java.toString(),"-Xmx128m","-Dtv.engine.allowLocalJars=true","-jar",engine.toString()).redirectError(root.resolve("engine.stderr").toFile());
        builder.environment().put("TV_SPIDER_DATA_DIR",root.resolve("profile").toString());var process=builder.start();
        try {
            if(loadAdapter) {
                var request=new JsonObject();request.addProperty("requestId","lifecycle");request.addProperty("api","csp_EofFixture");request.addProperty("key","fixture");request.addProperty("action","home");request.addProperty("jar",fixture.toUri().toString());
                process.getOutputStream().write((request+"\n").getBytes(StandardCharsets.UTF_8));process.getOutputStream().flush();
                if(oneShot)process.getOutputStream().close();
                var reader=process.inputReader(StandardCharsets.UTF_8);
                String line=CompletableFuture.supplyAsync(()->{try{return reader.readLine();}catch(java.io.IOException error){throw new CompletionException(error);}}).get(10,TimeUnit.SECONDS);
                check(line!=null&&JsonParser.parseString(line).getAsJsonObject().get("success").getAsBoolean(),oneShot?
                        "One-shot stdin still completes its accepted request before the host exits":"An actual adapter starts its non-daemon thread and completes a real IPC request");
            }
            process.getOutputStream().close();boolean exited=process.waitFor(8,TimeUnit.SECONDS);
            check(exited,loadAdapter?"Closing IPC terminates adapter-owned threads and releases the dedicated host":"An unused IPC host exits promptly after input closes");
            check(process.exitValue()==0,"A clean IPC close reports a successful process exit");
        }finally{if(process.isAlive()){process.destroyForcibly();process.waitFor(5,TimeUnit.SECONDS);}}
    }
    public static void main(String[] args)throws Exception {
        Path output=Path.of(args[0]).toAbsolutePath();Files.createDirectories(output);Path root=Files.createTempDirectory(output,"lifecycle-");Path jar=fixture(root);
        Path empty=root.resolve("empty"),adapter=root.resolve("adapter"),oneShot=root.resolve("one-shot");Files.createDirectories(empty);Files.createDirectories(adapter);Files.createDirectories(oneShot);
        run(empty,jar,false,false);run(adapter,jar,true,false);run(oneShot,jar,true,true);System.out.println(checks+" bridge lifecycle checks passed");
    }
}
