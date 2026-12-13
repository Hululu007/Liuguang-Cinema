package tv.engine;

import java.io.*;
import java.nio.file.*;
import java.security.MessageDigest;
import java.util.*;
import java.util.concurrent.atomic.*;
import java.util.zip.ZipFile;
import okhttp3.*;

/** Real wrapper metadata with a deterministic in-memory HTTP transport. */
public final class PortableResourceRegression {
    private static int checks;
    private static void check(boolean value,String label) {
        if(!value)throw new AssertionError(label);checks++;System.out.println("PASS "+label);
    }
    private static boolean rejects(File wrapper,File cache,OkHttpClient http) throws Exception {
        try{PortableResourceLoader.resolve(wrapper,cache,http);return false;}catch(IOException expected){return true;}
    }
    public static void main(String[] args)throws Exception {
        File wrapper=Path.of(args[0]).toFile();byte[] resource=Files.readAllBytes(Path.of(args[1]));
        var metadata=PortableResourceLoader.describe(wrapper);
        check(metadata!=null&&!metadata.manifests().isEmpty()&&metadata.manifests().size()<=8&&!metadata.userAgent().isBlank(),
                "Real AMNS wrapper retains its declared bounded manifest list and source User-Agent");
        check(PortableResourceLoader.describe(Path.of(args[1]).toFile())==null,
                "An already materialized resource is not treated as another dynamic wrapper");
        String digest=HexFormat.of().formatHex(MessageDigest.getInstance("MD5").digest(resource));
        var requests=new AtomicInteger();var payloadRequests=new AtomicInteger();var mode=new AtomicReference<>("valid");
        var headers=new AtomicBoolean(true);
        OkHttpClient http=new OkHttpClient.Builder().addInterceptor(chain->{
            Request request=chain.request();requests.incrementAndGet();
            headers.compareAndSet(true,metadata.userAgent().equals(request.header("User-Agent"))&&request.header("Authorization")==null&&request.header("Cookie")==null);
            boolean payload=request.url().host().equals("fixture.invalid");
            String state=mode.get();byte[] body;
            if(payload){payloadRequests.incrementAndGet();body=resource.clone();if(state.equals("corrupt"))body[body.length/2]^=1;}
            else {
                String md5=state.equals("wrong-digest")?"0".repeat(32):digest;
                String url=state.equals("invalid-url")?"file:///private/resource.jar":"https://fixture.invalid/resource.jar";
                body=("{\"md5\":\""+md5+"\",\"url\":\""+url+"\"}").getBytes(java.nio.charset.StandardCharsets.UTF_8);
                if(state.equals("oversized"))body=new byte[65537];
            }
            return new Response.Builder().request(request).protocol(Protocol.HTTP_1_1).code(200).message("fixture")
                    .body(ResponseBody.create(body,MediaType.get("application/octet-stream"))).build();
        }).build();
        Path root=Path.of(args[2]);Files.createDirectories(root);File cache=Files.createTempDirectory(root,"resource-").toFile();
        File restored=PortableResourceLoader.resolve(wrapper,cache,http);
        check(requests.get()==2&&payloadRequests.get()==1&&restored.isFile(),"The resource manifest and its pinned payload are fetched once");
        try(var zip=new ZipFile(restored)) {check(PortableDexUnpacker.validDex(PortableDexUnpacker.unpack(zip)),"Downloaded content is accepted only after ZIP and DEX integrity checks");}
        System.setProperty("tv.spider.dataDir",root.resolve("runtime").toString());
        var loader=new ExternalJarLoader(new DesktopApplication());
        File converted=loader.materializeArchive(restored,wrapper);
        try(var zip=new ZipFile(converted);var original=new ZipFile(wrapper)) {
            byte[] marker=original.getInputStream(original.getEntry("assets/woshinidie.bin")).readAllBytes();
            check(zip.getEntry("com/github/catvod/spider/Libvio.class")!=null&&zip.getEntry("assets/my.html")!=null&&
                    Arrays.equals(marker,zip.getInputStream(zip.getEntry("assets/woshinidie.bin")).readAllBytes()),
                    "Actual resource conversion preserves both restored inner assets and the original wrapper's asset bytes");
        }
        Path changedWrapper=root.resolve("changed-wrapper.jar");
        try(var original=new ZipFile(wrapper);var output=new java.util.zip.ZipOutputStream(Files.newOutputStream(changedWrapper))) {
            for(var entry:Collections.list(original.entries())) {
                if(entry.isDirectory())continue;
                output.putNextEntry(new java.util.zip.ZipEntry(entry.getName()));
                byte[] bytes=original.getInputStream(entry).readAllBytes();
                if(entry.getName().equals("assets/woshinidie.bin"))bytes[0]^=1;
                output.write(bytes);output.closeEntry();
            }
        }
        File changed=loader.materializeArchive(restored,changedWrapper.toFile());
        check(!changed.equals(converted),"Changing only outer wrapper resource content invalidates the combined conversion cache");
        check(loader.materializeArchive(restored,wrapper).equals(converted),"An unchanged wrapper and payload reuse their original combined cache entry");
        PortableResourceLoader.resolve(wrapper,cache,http);
        check(requests.get()==3&&payloadRequests.get()==1,"Unchanged verified resources are reused after refreshing the manifest");
        Files.write(restored.toPath(),new byte[]{1,2,3});PortableResourceLoader.resolve(wrapper,cache,http);
        check(payloadRequests.get()==2&&Arrays.equals(resource,Files.readAllBytes(restored.toPath())),"Corrupt cached resources are replaced with the checksum-pinned content");
        for(String state:List.of("wrong-digest","corrupt","invalid-url","oversized")) {
            mode.set(state);File empty=Files.createTempDirectory(root,state+"-").toFile();
            check(rejects(wrapper,empty,http),"Resource restoration rejects "+state);
            try(var files=Files.list(empty.toPath())){check(files.findAny().isEmpty(),"Failed "+state+" does not publish a partial cache artifact");}
        }
        check(headers.get(),"Dynamic resource downloads retain only their declared User-Agent and carry no account headers");
        http.connectionPool().evictAll();http.dispatcher().executorService().shutdownNow();
        System.out.println(checks+" portable resource checks passed");
    }
}
