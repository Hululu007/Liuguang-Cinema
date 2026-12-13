package tv.engine;

import java.io.File;
import java.util.concurrent.TimeUnit;
import okhttp3.OkHttpClient;

/** Materializes the checksummed resource advertised by a supplied wrapper for repeatable offline regressions. */
public final class ReferenceResourceSnapshot {
    public static void main(String[] args) throws Exception {
        if (args.length != 2) throw new IllegalArgumentException("Usage: ReferenceResourceSnapshot <wrapper.jar> <snapshot-directory>");
        OkHttpClient client = PublicHttp.secureBuilder(new OkHttpClient.Builder())
            .connectTimeout(10, TimeUnit.SECONDS).readTimeout(20, TimeUnit.SECONDS).callTimeout(60, TimeUnit.SECONDS).build();
        try {
            File resource = PortableResourceLoader.resolve(new File(args[0]), new File(args[1]), client);
            System.out.println(resource.getCanonicalPath());
        } finally {
            client.dispatcher().executorService().shutdownNow();
            client.connectionPool().evictAll();
        }
    }
}
