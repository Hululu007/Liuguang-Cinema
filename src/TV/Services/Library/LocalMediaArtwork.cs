using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Xml;
using System.Xml.Linq;
using StorageFile = Windows.Storage.StorageFile;
using Windows.Storage.FileProperties;
using Windows.Storage.Streams;
using TV.Models;
using TV.Services.Imaging;
using TV.Services.Metadata;
using TV.Services.Persistence;
using TV.Services.Playback;

namespace TV.Services.Library;

internal sealed class LocalMediaArtwork(DoubanService metadata, Lazy<SeekThumbnailService> thumbnails)
{
    private static readonly SemaphoreSlim ThumbnailSlots = new(2, 2);
    internal const int MaxPictureBytes = 6 * 1024 * 1024;
    internal sealed record Description(string Title, string Year, string Summary, string Picture, string? SubjectId = null);

    internal async Task<Description> ReadAsync(string path, string? titleHint, CancellationToken token, bool coverOnly = false)
    {
        var local = await Task.Run(() => ReadLocal(path, titleHint, token), token).ConfigureAwait(false);
        if (AudioMedia.IsAudio(path) || (local.Picture.Length > 0 && (coverOnly || local.Summary.Length > 0))) return local;
        if (coverOnly && local.Picture.Length == 0 &&
            await Task.Run(() => ReadVideoThumbnailAsync(path, token), token).ConfigureAwait(false) is { } thumbnail)
            return local with { Picture = thumbnail };
        try
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            deadline.CancelAfter(TimeSpan.FromSeconds(8));
            var match = await metadata.GetExactLocalMetadataAsync(MediaMatching.Parse(local.Title, yearHint: local.Year), deadline.Token)
                .ConfigureAwait(false);
            return match is null ? local : local with
            {
                Summary = local.Summary.Length > 0 ? local.Summary : match.Summary,
                Picture = local.Picture.Length > 0 ? local.Picture : match.Picture,
                SubjectId = match.SubjectId
            };
        }
        catch (Exception ex) when (!token.IsCancellationRequested && ex is HttpRequestException or IOException or System.Text.Json.JsonException or OperationCanceledException)
        {
            Diagnostics.Log("媒体库在线资料: " + ex.GetType().Name);
            return local;
        }
    }

    internal static Description ReadLocal(string path, string? titleHint, CancellationToken token)
    {
        var identity = MediaMatching.Parse(string.IsNullOrWhiteSpace(titleHint) ? Path.GetFileNameWithoutExtension(path) : titleHint);
        var rawTitle = identity.CleanTitle.Length > 1 ? identity.CleanTitle : Path.GetFileNameWithoutExtension(path);
        var description = new Description(rawTitle, identity.Year?.ToString(CultureInfo.InvariantCulture) ?? "", "", "");
        if (!IsDiskPath(path) || !File.Exists(path)) return description;

        var stem = Path.Combine(Path.GetDirectoryName(path)!, Path.GetFileNameWithoutExtension(path));
        var video = new FileInfo(path);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData(Encoding.UTF8.GetBytes(path + "\n" + video.LastWriteTimeUtc.Ticks.ToString(CultureInfo.InvariantCulture) + "\n" + video.Length.ToString(CultureInfo.InvariantCulture)));
        byte[]? art = null;
        try
        {
            using var tags = TagLib.File.Create(path, TagLib.ReadStyle.None);
            var tag = tags.Tag;
            var cover = tag.Pictures.FirstOrDefault(picture => picture.Type == TagLib.PictureType.FrontCover) ?? tag.Pictures.FirstOrDefault();
            if (cover?.Data.Count is > 12 and <= MaxPictureBytes && ImageCacheService.LooksLikeImage(cover.Data.Data)) art = cover.Data.Data;
            description = description with
            {
                Title = CleanLocalText(tag.Title, 160) is { Length: > 0 } title ? title : description.Title,
                Year = tag.Year is >= 1888 and <= 2100 ? tag.Year.ToString(CultureInfo.InvariantCulture) : description.Year,
                Summary = CleanLocalText(tag.Comment, 2400)
            };
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or TagLib.UnsupportedFormatException or TagLib.CorruptFileException or ArgumentOutOfRangeException or NullReferenceException) { }
        token.ThrowIfCancellationRequested();
        try
        {
            var nfo = new FileInfo(stem + ".nfo");
            if (nfo.Exists && nfo.Length is > 0 and <= 256 * 1024)
            {
                using var reader = XmlReader.Create(nfo.FullName, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, MaxCharactersInDocument = 256 * 1024 });
                if (XDocument.Load(reader).Root is { } root)
                    description = description with
                    {
                        Title = CleanLocalText(root.Element("title")?.Value, 160) is { Length: > 0 } title ? title : description.Title,
                        Year = int.TryParse(root.Element("year")?.Value, out var year) && year is >= 1888 and <= 2100 ? year.ToString(CultureInfo.InvariantCulture) : description.Year,
                        Summary = CleanLocalText(root.Element("plot")?.Value, 2400) is { Length: > 0 } plot ? plot : description.Summary
                    };
            }
            if (art is null)
            {
                foreach (var suffix in new[] { ".jpg", ".png", ".webp", ".jpeg", "-poster.jpg", "-poster.png", "-poster.webp" })
                {
                    var sidecar = new FileInfo(stem + suffix);
                    if (!sidecar.Exists || sidecar.Length is <= 12 or > MaxPictureBytes) continue;
                    var bytes = File.ReadAllBytes(sidecar.FullName);
                    if (bytes.Length <= MaxPictureBytes && ImageCacheService.LooksLikeImage(bytes)) { art = bytes; break; }
                }
            }
            if (art is not null)
            {
                token.ThrowIfCancellationRequested();
                hash.AppendData(art);
                var key = Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant();
                description = description with { Picture = CachePicture(key, art) };
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or XmlException) { }
        return description;
    }

    internal static bool IsDiskPath(string path) =>
        path.Length >= 3 && char.IsAsciiLetter(path[0]) && path[1] == ':' && path[2] is '\\' or '/' &&
        !path.AsSpan(2).Contains(':') && !path.Contains('\0') && Path.IsPathFullyQualified(path);

    // Ask Windows for an existing cover first. When it only has a generic icon, use the
    // idle preview decoder on a recognized local container. Never fetch a playlist here.
    private async Task<string?> ReadVideoThumbnailAsync(string path, CancellationToken token)
    {
        if (!IsDiskPath(path) || !LocalMediaService.IsSupportedMedia(path) || AudioMedia.IsAudio(path) ||
            Path.GetExtension(path).Equals(".iso", StringComparison.OrdinalIgnoreCase)) return null;
        await ThumbnailSlots.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var source = new FileInfo(path);
            if (new DriveInfo(path[..1]).DriveType is not (DriveType.Fixed or DriveType.Removable) ||
                !source.Exists || source.Length < 1024 || (source.Attributes & (FileAttributes.Offline | FileAttributes.ReparsePoint)) != 0)
                return null;
            var stamp = FormattableString.Invariant($"thumbnail-v1\n{source.FullName}\n{source.Length}\n{source.LastWriteTimeUtc.Ticks}");
            var key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(stamp))).ToLowerInvariant();
            if (File.Exists(ImagePath(key))) return "tv-artwork://local/" + key;
            var bytes = await WindowsThumbnailAsync(source, token).ConfigureAwait(false);
            if (bytes is null)
            {
                token.ThrowIfCancellationRequested();
                var demux = PreviewDemuxer(source.FullName);
                if (demux is null) return null;
                bytes = await thumbnails.Value.CaptureLocalArtworkAsync(source.FullName, demux, token).ConfigureAwait(false);
            }
            token.ThrowIfCancellationRequested();
            return bytes is { Length: > 12 and <= MaxPictureBytes } ? CachePicture(key, bytes) : null;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or
            InvalidOperationException or OperationCanceledException or System.Runtime.InteropServices.COMException)
        {
            return null;
        }
        finally { ThumbnailSlots.Release(); }
    }

    private static async Task<byte[]?> WindowsThumbnailAsync(FileInfo source, CancellationToken token)
    {
        try
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            deadline.CancelAfter(TimeSpan.FromMilliseconds(850));
            var file = await StorageFile.GetFileFromPathAsync(source.FullName).AsTask(deadline.Token).ConfigureAwait(false);
            using var image = await file.GetThumbnailAsync(ThumbnailMode.VideosView, 512, ThumbnailOptions.ReturnOnlyIfCached)
                .AsTask(deadline.Token).ConfigureAwait(false);
            if (image is not { Type: ThumbnailType.Image, Size: > 12 and <= MaxPictureBytes, OriginalWidth: >= 80 }) return null;
            using var reader = new DataReader(image.GetInputStreamAt(0));
            var length = (uint)image.Size;
            if (await reader.LoadAsync(length).AsTask(deadline.Token).ConfigureAwait(false) != length) return null;
            var bytes = new byte[length];
            reader.ReadBytes(bytes);
            deadline.Token.ThrowIfCancellationRequested();
            return ImageCacheService.LooksLikeImage(bytes) ? bytes : null;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or
            InvalidOperationException or OperationCanceledException or System.Runtime.InteropServices.COMException)
        {
            return null;
        }
    }

    internal static string? PreviewDemuxer(string path)
    {
        if (!IsDiskPath(path) || !LocalMediaService.IsSupportedMedia(path)) return null;
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        Span<byte> header = stackalloc byte[12];
        if (stream.ReadAtLeast(header, header.Length, throwOnEndOfStream: false) < header.Length) return null;
        if (header[4..8].SequenceEqual("ftyp"u8)) return "mp4";
        if (header[..4].SequenceEqual(new byte[] { 0x1A, 0x45, 0xDF, 0xA3 })) return "mkv";
        return header[..4].SequenceEqual("RIFF"u8) && header[8..].SequenceEqual("AVI "u8) ? "avi" : null;
    }

    private static string CachePicture(string key, byte[] art)
    {
        Directory.CreateDirectory(AppPaths.Images);
        var target = ImagePath(key);
        if (!File.Exists(target))
        {
            var temp = target + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try { File.WriteAllBytes(temp, art); File.Move(temp, target, overwrite: true); }
            finally { try { File.Delete(temp); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { } }
        }
        return "tv-artwork://local/" + key;
    }

    internal static string ImagePath(string key) => Path.Combine(AppPaths.Images, "local-" + key + ".img");

    private static string CleanLocalText(string? value, int limit)
    {
        var text = PlaybackParsing.StripHtml(value ?? "").Trim();
        return text.Length <= limit ? text : text[..limit];
    }
}
