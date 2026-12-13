package tv.engine;

import com.google.gson.*;
import java.nio.file.*;
import java.nio.charset.StandardCharsets;
import java.util.*;
import java.util.concurrent.*;
import java.util.zip.*;
import java.security.MessageDigest;

/** Executes both preparation-aware and legacy single-response requests against the real IPC process. */
public final class BridgePreparationRegression {
    private static int checks;
    private static void check(boolean value,String label){if(!value)throw new AssertionError(label);checks++;System.out.println("PASS "+label);}
    private static JsonObject line(java.io.BufferedReader reader)throws Exception {
        String value=CompletableFuture.supplyAsync(()->{try{return reader.readLine();}catch(java.io.IOException error){throw new CompletionException(error);}}).get(12,TimeUnit.SECONDS);
        if(value==null)throw new AssertionError("IPC ended without its expected response");return JsonParser.parseString(value).getAsJsonObject();
    }
    public static void main(String[] args)throws Exception {
        var fixturePath=Path.of(args[0]);var fixture=JsonParser.parseString(Files.readString(fixturePath)).getAsJsonObject();byte[] bytes=Base64.getDecoder().decode(fixture.get("classBase64").getAsString());
        var digest=MessageDigest.getInstance("SHA-256");
        check(HexFormat.of().formatHex(digest.digest(bytes)).equals(fixture.get("classSha256").getAsString()),"The offline preparation fixture matches its recorded bytecode digest");
        String source=Files.readString(fixturePath.resolveSibling("PreparedSource.java")).replace("\r\n","\n");
        check(HexFormat.of().formatHex(digest.digest(source.getBytes(StandardCharsets.UTF_8))).equals(fixture.get("sourceSha256").getAsString()),"The committed preparation fixture identifies its complete source");
        Path output=Path.of(args[1]).toAbsolutePath();Files.createDirectories(output);Path root=Files.createTempDirectory(output,"preparation-"),jar=root.resolve("source.jar");
        try(var zip=new ZipOutputStream(Files.newOutputStream(jar))){zip.putNextEntry(new ZipEntry(fixture.get("className").getAsString()+".class"));zip.write(bytes);zip.closeEntry();}
        Path engine=Path.of(Bridge.class.getProtectionDomain().getCodeSource().getLocation().toURI());
        try(var zip=new ZipFile(engine.toFile())){String manifest=new String(zip.getInputStream(zip.getEntry("META-INF/MANIFEST.MF")).readAllBytes(),StandardCharsets.UTF_8);check(manifest.contains("TV-Bridge-Preparation: 1"),"The actual engine declares its preparation protocol capability");}
        Path java=Path.of(System.getProperty("java.home"),"bin","java.exe");if(!Files.exists(java))java=java.resolveSibling("java");
        var builder=new ProcessBuilder(java.toString(),"-Xmx128m","-Dtv.engine.allowLocalJars=true","-jar",engine.toString()).redirectError(root.resolve("engine.stderr").toFile());builder.environment().put("TV_SPIDER_DATA_DIR",root.resolve("profile").toString());var process=builder.start();
        try {
            var writer=process.outputWriter(StandardCharsets.UTF_8);var reader=process.inputReader(StandardCharsets.UTF_8);
            for(int id=1;id<=4;id++) {
                var request=new JsonObject();request.addProperty("requestId",id);request.addProperty("key",id<3?"session":id==3?"legacy":"failure");request.addProperty("api","csp_PreparedSource");request.addProperty("action","home");request.addProperty("jar",jar.toUri().toString());
                request.addProperty("ext",id<3?"prepare-delay":id==3?"quick":"init-fails");if(id!=3)request.addProperty("reportPreparation",true);
                long start=System.nanoTime();writer.write(request+"\n");writer.flush();JsonObject first=line(reader);
                if(id<3) {
                    check(first.has("event")&&first.get("event").getAsString().equals("prepared")&&!first.has("success")&&first.get("requestId").getAsInt()==id,"A preparation event is correlated and cannot be mistaken for the final response "+id);
                    long elapsed=TimeUnit.NANOSECONDS.toMillis(System.nanoTime()-start);
                    check(id==1?elapsed>=5500:elapsed<3000,id==1?"Preparation is reported after actual delayed initialization":"A warm request reuses initialized source state and reports readiness promptly");
                    var result=line(reader);check(result.get("success").getAsBoolean()&&result.getAsJsonObject("data").get("calls").getAsInt()==id,"The prepared request still returns its own final data and session count "+id);
                } else if(id==3)check(first.get("success").getAsBoolean()&&!first.has("event"),"A legacy request without opt-in receives only its ordinary final response");
                else check(first.has("success")&&!first.get("success").getAsBoolean()&&!first.has("event"),"Failed initialization returns an error without a false readiness event");
            }
            process.getOutputStream().close();check(process.waitFor(8,TimeUnit.SECONDS)&&process.exitValue()==0,"The preparation-aware process also closes cleanly after IPC ends");
        }finally{if(process.isAlive()){process.destroyForcibly();process.waitFor(5,TimeUnit.SECONDS);}}
        System.out.println(checks+" bridge preparation checks passed");
    }
}
