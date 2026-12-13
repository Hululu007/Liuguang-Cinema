package tv.engine;

import java.io.IOException;
import java.net.InetAddress;
import java.util.List;

public final class PublicHttpRegression {
    private static int checks;
    private static void check(boolean condition, String label) {
        if (!condition) throw new AssertionError(label);
        checks++;
        System.out.println("PASS " + label);
    }
    private static boolean rejects(String json) {
        try { PublicHttp.parsePublicDns(json, "example.invalid"); return false; }
        catch (IOException expected) { return true; }
    }
    public static void main(String[] args) throws Exception {
        var fake = InetAddress.getByName("198.18.0.24");
        check(!PublicHttp.isPublicAddress(fake) && PublicHttp.needsPublicDnsFallback("example.invalid", List.of(fake)),
            "Synthetic proxy DNS addresses are resolved again rather than admitted as public sockets");
        check(!PublicHttp.needsPublicDnsFallback("198.18.0.24", List.of(fake)) &&
            !PublicHttp.needsPublicDnsFallback("media.local", List.of(fake)) &&
            !PublicHttp.needsPublicDnsFallback("example.invalid", List.of(fake, InetAddress.getByName("127.0.0.1"))),
            "Literal fake-IP, local hostnames and mixed private responses cannot enable the DNS fallback");
        String json = "{\"Status\":0,\"Question\":[{\"name\":\"example.invalid.\",\"type\":1}],\"Answer\":[{\"type\":1,\"data\":\"8.8.8.8\"}]}";
        check(PublicHttp.parsePublicDns(json, "example.invalid").equals(List.of(InetAddress.getByName("8.8.8.8"))),
            "Encrypted DNS accepts only validated public address bytes for the original question");
        check(PublicHttp.parsePublicDns(json.replace("[{\"name\":\"example.invalid.\",\"type\":1}]", "{\"name\":\"example.invalid.\",\"type\":1}"), "example.invalid").size() == 1,
            "AliDNS object and standard array question envelopes are both supported");
        check(rejects(json.replace("8.8.8.8", "127.0.0.1")) && rejects(json.replace("8.8.8.8", "198.18.0.24")) &&
            rejects(json.replace("example.invalid", "other.invalid")) && rejects(json.replace("8.8.8.8", "localhost")),
            "Encrypted DNS cannot introduce loopback, synthetic, mismatched-question or hostname answers");
        check(rejects("{}") && rejects("{\"Status\":0,\"Question\":[],\"Answer\":null}"),
            "Missing or malformed encrypted DNS payloads fail explicitly");
        System.out.println(checks + " public HTTP checks passed");
    }
}
