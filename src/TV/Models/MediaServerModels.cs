using System.Globalization;
using System.Text.Json.Serialization;

namespace TV.Models;

public enum MediaServerKind
{
    Emby = 0,
    Jellyfin = 1,
    WebDav = 2,
    Nas = 3
}

public sealed class MediaServerConfig
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public MediaServerKind Kind { get; set; } = MediaServerKind.Emby;
    public string Name { get; set; } = string.Empty;
    public string Address { get; set; } = string.Empty;
    public string Username { get; set; } = string.Empty;
    public string ProtectedSecret { get; set; } = string.Empty;
    public string ProtectedToken { get; set; } = string.Empty;
    public string UserId { get; set; } = string.Empty;
    public string RootPath { get; set; } = string.Empty;
    public bool UseApiKey { get; set; }
    public string ServerName { get; set; } = string.Empty;
    public string ServerVersion { get; set; } = string.Empty;
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;

    internal bool SameConnection(MediaServerConfig other) => Id == other.Id && Kind == other.Kind &&
        Address == other.Address && RootPath == other.RootPath && UserId == other.UserId &&
        Username == other.Username && UseApiKey == other.UseApiKey && ProtectedSecret == other.ProtectedSecret &&
        ProtectedToken == other.ProtectedToken;

    [JsonIgnore]
    public string KindLabel => Kind switch
    {
        MediaServerKind.Emby => "Emby",
        MediaServerKind.Jellyfin => "Jellyfin",
        MediaServerKind.WebDav => "WebDAV",
        MediaServerKind.Nas => "NAS",
        _ => "媒体库"
    };

    [JsonIgnore]
    public string DisplayName => !string.IsNullOrWhiteSpace(Name)
        ? Name.Trim()
        : (!string.IsNullOrWhiteSpace(ServerName) ? ServerName.Trim() : KindLabel);

    [JsonIgnore]
    public string DisplayEndpoint
    {
        get
        {
            if (Kind == MediaServerKind.Nas) return Address.Trim();
            if (Uri.TryCreate(Address, UriKind.Absolute, out var uri))
                return uri.IsDefaultPort ? $"{uri.Scheme}://{uri.Host}" : $"{uri.Scheme}://{uri.Host}:{uri.Port}";
            return Address.Trim();
        }
    }

    public MediaServerConfig Copy() => new()
    {
        Id = Id,
        Kind = Kind,
        Name = Name,
        Address = Address,
        Username = Username,
        ProtectedSecret = ProtectedSecret,
        ProtectedToken = ProtectedToken,
        UserId = UserId,
        RootPath = RootPath,
        UseApiKey = UseApiKey,
        ServerName = ServerName,
        ServerVersion = ServerVersion,
        CreatedAt = CreatedAt
    };

    public override string ToString() => DisplayName;
}

public sealed record MediaServerTestResult(
    bool Ok,
    string Message,
    string? ServerName = null,
    string? ServerVersion = null,
    string? UserId = null,
    string? AccessToken = null,
    int LatencyMs = 0);

public sealed record MediaServerView(string Id, string Name, string CollectionType)
{
    public override string ToString() => Name;
}

public sealed class MediaServerItem
{
    public string ServerId { get; init; } = string.Empty;
    public MediaServerKind ServerKind { get; init; }
    public string Id { get; init; } = string.Empty;
    public string Title { get; init; } = string.Empty;
    public string Subtitle { get; init; } = string.Empty;
    public string Overview { get; init; } = string.Empty;
    public string Picture { get; init; } = string.Empty;
    public bool IsFolder { get; init; }
    public bool IsSeries { get; init; }
    public bool IsMusic { get; init; }
    public string PathOrUrl { get; init; } = string.Empty;
    public int? Year { get; init; }
    public double? Rating { get; init; }
    public long SizeBytes { get; init; }
    public long DurationMs { get; init; }
    public string? MediaSourceId { get; init; }
    public IReadOnlyList<string> SubtitleUrls { get; init; } = [];

    public string CardSubtitle
    {
        get
        {
            if (!string.IsNullOrWhiteSpace(Subtitle)) return Subtitle;
            if (IsFolder) return "文件夹";
            var parts = new List<string>(3);
            if (IsSeries) parts.Add("剧集");
            else if (IsMusic) parts.Add("音频");
            if (Year is > 1900) parts.Add(Year.Value.ToString(CultureInfo.InvariantCulture));
            if (Rating is > 0) parts.Add(string.Create(CultureInfo.InvariantCulture, $"★ {Rating.Value:0.0}"));
            if (parts.Count == 0 && SizeBytes > 0) parts.Add(FormatSize(SizeBytes));
            return string.Join(" · ", parts);
        }
    }

    public string BadgeText => IsFolder ? "目录" : IsSeries ? "剧集" : IsMusic ? "音乐" : string.Empty;
    public string? NasLocalPath => ServerKind == MediaServerKind.Nas && !IsFolder ? PathOrUrl : null;
    public override string ToString() => Title;

    internal static string FormatSize(long bytes)
    {
        if (bytes >= 1024L * 1024 * 1024)
            return string.Create(CultureInfo.InvariantCulture, $"{bytes / (1024.0 * 1024 * 1024):0.##} GB");
        if (bytes >= 1024L * 1024)
            return string.Create(CultureInfo.InvariantCulture, $"{bytes / (1024.0 * 1024):0.#} MB");
        if (bytes >= 1024)
            return string.Create(CultureInfo.InvariantCulture, $"{bytes / 1024.0:0} KB");
        return string.Create(CultureInfo.InvariantCulture, $"{bytes} B");
    }
}

public sealed record MediaServerPage(
    IReadOnlyList<MediaServerItem> Items,
    int TotalCount,
    bool HasMore,
    string CurrentPath,
    string? ParentPath,
    string? Notice = null);

public sealed class MediaServerAuthException(string serverId, string message) : Exception(message)
{
    public string ServerId { get; } = serverId;
}
