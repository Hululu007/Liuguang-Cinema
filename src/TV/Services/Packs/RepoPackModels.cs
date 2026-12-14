using System.Text.Json;
using System.Text.Json.Serialization;
using TV.Models;

namespace TV.Services.Packs;

internal enum RepoPackCatalogSource { Online, Cached, Bundled }

internal sealed record RepoPackCatalog(RepoPackManifest Manifest, RepoPackCatalogSource Source, DateTimeOffset CheckedAt);

public sealed class RepoPackManifest
{
    [JsonPropertyName("aliases")] public Dictionary<string, string> Aliases { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    [JsonPropertyName("schemaVersion")] public int SchemaVersion { get; set; } = 1;
    [JsonPropertyName("updatedAt")] public string UpdatedAt { get; set; } = string.Empty;
    [JsonPropertyName("packs")] public List<RepoPackManifestEntry> Packs { get; set; } = [];
}

public sealed class RepoPackManifestEntry
{
    [JsonPropertyName("repositorySignature")] public List<string> RepositorySignature { get; set; } = [];
    [JsonPropertyName("matchRepositoryUrls")] public List<string> MatchRepositoryUrls { get; set; } = [];
    [JsonPropertyName("autoInstall")] public bool AutoInstall { get; set; } = true;
    [JsonPropertyName("repositoryFingerprints")] public List<string> RepositoryFingerprints { get; set; } = [];
    [JsonPropertyName("id")] public string Id { get; set; } = string.Empty;
    [JsonPropertyName("name")] public string Name { get; set; } = string.Empty;
    [JsonPropertyName("version")] public string Version { get; set; } = "1.0.0";
    [JsonPropertyName("description")] public string Description { get; set; } = string.Empty;
    [JsonPropertyName("matchHosts")] public List<string> MatchHosts { get; set; } = [];
    [JsonPropertyName("matchUrlKeywords")] public List<string> MatchUrlKeywords { get; set; } = [];
    [JsonPropertyName("matchSiteApis")] public List<string> MatchSiteApis { get; set; } = [];
    [JsonPropertyName("downloadUrl")] public string DownloadUrl { get; set; } = string.Empty;
    [JsonPropertyName("sha256")] public string Sha256 { get; set; } = string.Empty;
    [JsonPropertyName("sizeBytes")] public long SizeBytes { get; set; }
    [JsonPropertyName("siteCount")] public int SiteCount { get; set; }
}

public sealed class RepoPackDefinition
{
    [JsonPropertyName("repositorySignature")] public List<string> RepositorySignature { get; set; } = [];
    [JsonPropertyName("matchRepositoryUrls")] public List<string> MatchRepositoryUrls { get; set; } = [];
    [JsonPropertyName("repositoryFingerprints")] public List<string> RepositoryFingerprints { get; set; } = [];
    [JsonPropertyName("extensions")] public RepoPackExtensions? Extensions { get; set; }
    [JsonPropertyName("id")] public string Id { get; set; } = string.Empty;
    [JsonPropertyName("name")] public string Name { get; set; } = string.Empty;
    [JsonPropertyName("version")] public string Version { get; set; } = "1.0.0";
    [JsonPropertyName("description")] public string Description { get; set; } = string.Empty;
    [JsonPropertyName("matchHosts")] public List<string> MatchHosts { get; set; } = [];
    [JsonPropertyName("matchSiteApis")] public List<string> MatchSiteApis { get; set; } = [];
    [JsonPropertyName("restrictToRepository")] public bool RestrictToRepository { get; set; }
    [JsonPropertyName("sites")] public List<RepoPackSiteRule> Sites { get; set; } = [];
    [JsonPropertyName("lives")] public List<LiveSource> Lives { get; set; } = [];
}

public sealed class RepoPackSiteRule
{
    [JsonPropertyName("reuseIdentities")] public List<string> ReuseIdentities { get; set; } = [];
    [JsonPropertyName("verification")] public string Verification { get; set; } = "unverified";
    [JsonPropertyName("features")] public List<string> Features { get; set; } = [];
    [JsonPropertyName("protocol"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] public JsonElement Protocol { get; set; }
    [JsonPropertyName("requires")] public List<string> Requires { get; set; } = [];
    [JsonPropertyName("priority")] public int Priority { get; set; }
    [JsonPropertyName("matchExtContains")] public string MatchExtContains { get; set; } = string.Empty;
    [JsonPropertyName("mergeExt"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] public JsonElement MergeExt { get; set; }
    [JsonPropertyName("headers"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] public JsonElement Headers { get; set; }
    [JsonPropertyName("api")] public string Api { get; set; } = string.Empty;
    [JsonPropertyName("key")] public string Key { get; set; } = string.Empty;
    [JsonPropertyName("kind")] public string Kind { get; set; } = string.Empty; // alias | js | cms | bili-preset | info
    [JsonPropertyName("unadaptable")] public bool Unadaptable { get; set; }
    [JsonPropertyName("reason")] public string Reason { get; set; } = string.Empty;
    [JsonPropertyName("overrideUniversal")] public bool OverrideUniversal { get; set; }
    [JsonPropertyName("aliasApi")] public string AliasApi { get; set; } = string.Empty;
    [JsonPropertyName("aliasExt"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] public JsonElement AliasExt { get; set; }
    [JsonPropertyName("scriptFile")] public string ScriptFile { get; set; } = string.Empty;
    [JsonPropertyName("endpoint")] public string Endpoint { get; set; } = string.Empty;
    [JsonPropertyName("typeFilter")] public string TypeFilter { get; set; } = string.Empty;
    [JsonPropertyName("preferredFlag")] public string PreferredFlag { get; set; } = string.Empty;
    [JsonPropertyName("categories")] public List<RepoPackCategoryPreset> Categories { get; set; } = [];
    [JsonPropertyName("defaultKeyword")] public string DefaultKeyword { get; set; } = string.Empty;
    [JsonPropertyName("title")] public string Title { get; set; } = string.Empty;
    [JsonPropertyName("message")] public string Message { get; set; } = string.Empty;
}

/// <summary>Older clients ignore this entire object and run only the legacy sites array.</summary>
public sealed class RepoPackExtensions
{
    [JsonPropertyName("schemaVersion")] public int SchemaVersion { get; set; } = 1;
    [JsonPropertyName("sites")] public List<RepoPackSiteRule> Sites { get; set; } = [];
}

public sealed class RepoPackCategoryPreset
{
    [JsonPropertyName("id")] public string Id { get; set; } = string.Empty;
    [JsonPropertyName("name")] public string Name { get; set; } = string.Empty;
}

public enum RepoPackInstallOrigin { Local, Online }
public sealed record InstalledRepoPack(RepoPackDefinition Definition, string DirectoryPath, DateTimeOffset InstalledAt,
    RepoPackInstallOrigin Origin = RepoPackInstallOrigin.Local, string? ManifestUrl = null, bool IsLegacyUnstamped = false);

public sealed record RepoPackAutoInstallResult(bool Matched, bool Installed, string? PackName, string? Version, string? RouteLabel, string Message);

public sealed record RepoPackUpgradeSummary(
    int CheckedCount,
    int UpgradedCount,
    int FailedCount,
    IReadOnlyList<string> UpgradedNames,
    IReadOnlyList<string> FailedNames)
{
    public bool VerifiedOnline { get; init; }
}
