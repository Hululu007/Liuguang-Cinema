package tv.engine;

import com.google.gson.*;
import java.nio.file.*;
import java.security.MessageDigest;
import java.util.*;
import java.util.zip.ZipFile;

/** Selects independent observations for the exact library under test, preserving legacy oracles. */
final class NativeOracleFixture {
    static byte[] library(String source) throws Exception {
        try (var zip = new ZipFile(source)) {
            return Objects.requireNonNull(PortableDexUnpacker.unpackPayload(zip).resources().get("assets/awenc-v8.so"));
        }
    }
    static String hash(byte[] bytes) throws Exception {
        return HexFormat.of().formatHex(MessageDigest.getInstance("SHA-256").digest(bytes));
    }
    static boolean current(byte[] library) throws Exception {
        return library != null && hash(library).equals(PortableNativeCryptoRewriter.CURRENT_REFERENCE_SHA256);
    }
    static JsonObject observations(Path directory) throws Exception {
        var result = JsonParser.parseString(Files.readString(directory.resolve("amns-current-native-observations.json"))).getAsJsonObject();
        if (!result.get("librarySha256").getAsString().equals(PortableNativeCryptoRewriter.CURRENT_REFERENCE_SHA256))
            throw new AssertionError("Current native observations have the wrong ELF identity");
        return result;
    }
    static JsonObject load(String file, byte[] library) throws Exception {
        Path path = Path.of(file);
        byte[] original = Files.readAllBytes(path);
        var fixture = JsonParser.parseString(new String(original, java.nio.charset.StandardCharsets.UTF_8)).getAsJsonObject();
        if (library == null || hash(library).equals(fixture.get("referenceLibrarySha256").getAsString())) return fixture;
        if (!current(library)) throw new AssertionError("No independent native oracle for supplied ELF " + hash(library));
        var observed = observations(path.getParent()).getAsJsonObject("fixtures").getAsJsonObject(path.getFileName().toString());
        if (observed == null || !observed.get("sourceSha256").getAsString().equals(hash(original)))
            throw new AssertionError("Native observations do not match the original input fixture");
        var cases = fixture.getAsJsonArray("cases");
        var outputs = observed.getAsJsonArray("outputs");
        if (cases.size() != outputs.size()) throw new AssertionError("Incomplete native observations");
        for (int i = 0; i < cases.size(); i++) cases.get(i).getAsJsonObject().add("outputHex", outputs.get(i).deepCopy());
        fixture.addProperty("referenceLibrarySha256", hash(library));
        return fixture;
    }
    static JsonArray extra(Path directory, String prefix) throws Exception {
        var result = new JsonArray();
        for (var sample : observations(directory).getAsJsonArray("extraCases"))
            if (sample.getAsJsonObject().get("method").getAsString().startsWith(prefix)) result.add(sample.deepCopy());
        return result;
    }
}
