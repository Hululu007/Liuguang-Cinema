package com.github.catvod.net;

import android.text.TextUtils;

import java.io.ByteArrayOutputStream;
import java.io.IOException;
import java.io.InputStream;
import java.nio.charset.Charset;
import java.nio.charset.StandardCharsets;
import java.util.Map;

import okhttp3.FormBody;
import okhttp3.HttpUrl;
import okhttp3.MediaType;
import okhttp3.OkHttpClient;
import okhttp3.Request;
import okhttp3.RequestBody;
import okhttp3.Response;
import okhttp3.ResponseBody;

class OkRequest {
    private static final int MAX_RESPONSE_BYTES = 16 * 1024 * 1024;

    private final Map<String, String> header;
    private final Map<String, String> params;
    private final String method;
    private final String json;
    private Request request;
    private String url;

    OkRequest(String method, String url, Map<String, String> params, Map<String, String> header) {
        this(method, url, params, null, header);
    }

    OkRequest(String method, String url, String json, Map<String, String> header) {
        this(method, url, null, json, header);
    }

    private OkRequest(String method, String url, Map<String, String> params, String json, Map<String, String> header) {
        this.url = url;
        this.json = json;
        this.method = method;
        this.params = params;
        this.header = header;
        getInstance();
    }

    private void getInstance() {
        Request.Builder builder = new Request.Builder();
        if (method.equals(OkHttp.GET) && params != null) setParams();
        if (method.equals(OkHttp.POST)) builder.post(getRequestBody());
        if (header != null) for (Map.Entry<String, String> entry : header.entrySet()) {
            if (entry.getKey() != null && entry.getValue() != null) builder.addHeader(entry.getKey(), entry.getValue());
        }
        request = builder.url(url).build();
    }

    private RequestBody getRequestBody() {
        if (!TextUtils.isEmpty(json)) return RequestBody.create(MediaType.get("application/json; charset=utf-8"), json);
        FormBody.Builder formBody = new FormBody.Builder();
        if (params != null) for (Map.Entry<String, String> entry : params.entrySet()) formBody.add(entry.getKey(), entry.getValue());
        return formBody.build();
    }

    private void setParams() {
        HttpUrl parsed = HttpUrl.parse(url);
        if (parsed == null) throw new IllegalArgumentException("Invalid request URL");
        HttpUrl.Builder target = parsed.newBuilder();
        for (Map.Entry<String, String> entry : params.entrySet()) {
            target.addQueryParameter(entry.getKey(), entry.getValue() == null ? "" : entry.getValue());
        }
        url = target.build().toString();
    }

    public OkResult execute(OkHttpClient client) {
        try (Response response = client.newCall(request).execute()) {
            Map<String, java.util.List<String>> headers = response.headers().toMultimap();
            ResponseBody body = response.body();
            if (body == null) return new OkResult(response.code(), "", headers);
            long declared = body.contentLength();
            if (declared > MAX_RESPONSE_BYTES) return new OkResult();
            byte[] bytes;
            try (InputStream input = body.byteStream(); ByteArrayOutputStream output = new ByteArrayOutputStream()) {
                byte[] buffer = new byte[8192];
                int total = 0;
                int read;
                while ((read = input.read(buffer, 0, Math.min(buffer.length, MAX_RESPONSE_BYTES + 1 - total))) != -1) {
                    if (read == 0) continue;
                    total += read;
                    if (total > MAX_RESPONSE_BYTES) return new OkResult();
                    output.write(buffer, 0, read);
                }
                bytes = output.toByteArray();
            }
            Charset charset = body.contentType() == null ? StandardCharsets.UTF_8 : body.contentType().charset(StandardCharsets.UTF_8);
            if (bytes.length >= 3 && (bytes[0] & 0xff) == 0xef && (bytes[1] & 0xff) == 0xbb && (bytes[2] & 0xff) == 0xbf) {
                return new OkResult(response.code(), new String(bytes, 3, bytes.length - 3, StandardCharsets.UTF_8), headers);
            }
            return new OkResult(response.code(), new String(bytes, charset), headers);
        } catch (IOException error) {
            return new OkResult();
        }
    }
}
