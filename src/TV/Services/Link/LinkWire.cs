using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace TV.Services.Link;

internal static class LinkWire
{
    internal const int Port = 41765;
    internal const int CablePort = 41767;
    internal const int MaxBytes = 2 * 1024 * 1024;
    internal static string RandomKey() => Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
    internal static string Proof(string key, string nonce) =>
        Convert.ToHexStringLower(HMACSHA256.HashData(Convert.FromHexString(key), Encoding.UTF8.GetBytes("LGC1:" + nonce)));

    internal static bool IsKey(string value) => value.Length == 64 && value.All(char.IsAsciiHexDigit);
    internal static bool Matches(string expected, string actual) =>
        IsKey(expected) && IsKey(actual) && CryptographicOperations.FixedTimeEquals(Convert.FromHexString(expected), Convert.FromHexString(actual));

    internal static async Task<JsonElement> ReadAsync(Stream stream, CancellationToken token, int limit = MaxBytes)
    {
        var prefix = new byte[4];
        await stream.ReadExactlyAsync(prefix, token).ConfigureAwait(false);
        var size = BinaryPrimitives.ReadInt32BigEndian(prefix);
        if (size <= 0 || size > limit) throw new InvalidDataException("联动消息长度超限。");
        var data = GC.AllocateUninitializedArray<byte>(size);
        await stream.ReadExactlyAsync(data, token).ConfigureAwait(false);
        using var document = JsonDocument.Parse(data, new JsonDocumentOptions { MaxDepth = 24 });
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object) throw new InvalidDataException("联动消息无效。");
        return root.Clone();
    }

    internal static async Task WriteAsync(Stream stream, object message, CancellationToken token)
    {
        var data = JsonSerializer.SerializeToUtf8Bytes(message, JsonSerializerOptions.Web);
        if (data.Length is <= 0 or > MaxBytes) throw new InvalidDataException("联动请求过大。");
        // One write for small messages avoids two TLS records and a radio round trip
        // for the length prefix alone. Keep large media/catalogue replies bounded.
        if (data.Length<=16*1024-4)
        {
            var frame=GC.AllocateUninitializedArray<byte>(data.Length+4);
            BinaryPrimitives.WriteInt32BigEndian(frame,data.Length);
            data.CopyTo(frame,4);
            await stream.WriteAsync(frame,token).ConfigureAwait(false);
            return;
        }
        var prefix = new byte[4];
        BinaryPrimitives.WriteInt32BigEndian(prefix, data.Length);
        await stream.WriteAsync(prefix, token).ConfigureAwait(false);
        await stream.WriteAsync(data, token).ConfigureAwait(false);
    }

    internal static string String(this JsonElement obj, string key) =>
        obj.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString()! : string.Empty;
}
