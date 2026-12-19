# Create a signed-out, offline source for Copy-WinUIFixture. Never import a user profile.
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$AppDirectory,
    [Parameter(Mandatory)][string]$Destination
)
$ErrorActionPreference = 'Stop'
$app = (Resolve-Path -LiteralPath $AppDirectory).Path
if (![Text.Encoding]::UTF8.GetString([IO.File]::ReadAllBytes("$app/TV.dll")).Contains('CheckDesktopLifecycleAsync')) {
    throw 'Build a separate WinUIPlaybackQA application first.'
}
if (Test-Path -LiteralPath $Destination) { throw 'Use a new disposable fixture directory.' }
$root = (New-Item -ItemType Directory -Path $Destination).FullName
foreach ($name in 'config', 'repositories') {
    [void][IO.Directory]::CreateDirectory((Join-Path $root $name))
}
# Exercise the active repository selector with one real, managed local feed.
# Copy-WinUIFixture rewrites both the URL and its repository ID for each run.
$folder = [IO.Directory]::CreateDirectory((Join-Path $root 'repositories/layout')).FullName
$url = ([Uri](Join-Path $folder 'config.json')).AbsoluteUri
$document = @{ sites = @(@{ key = 'layout'; name = '本地片单'; type = 3; api = 'csp_HBcms10CAT'; ext = './catalog.json' }) }
$document | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath (Join-Path $folder 'config.json') -Encoding utf8NoBOM
@{ list = @(@{ vod_id = '1'; vod_name = '测试短片' }) } | ConvertTo-Json -Depth 8 |
    Set-Content -LiteralPath (Join-Path $folder 'catalog.json') -Encoding utf8NoBOM
$imports = ConvertTo-Json -InputObject @(@{ Url = $url; Name = '离线测试'; Document = $document }) -Depth 8
$repo = 'repo-' + [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData(
    [Text.Encoding]::UTF8.GetBytes($url))).Substring(0,12).ToLowerInvariant()
foreach ($library in 'SQLitePCLRaw.core','SQLitePCLRaw.provider.e_sqlite3','SQLitePCLRaw.batteries_v2','Microsoft.Data.Sqlite') {
    [void][Reflection.Assembly]::LoadFrom((Join-Path $app "$library.dll"))
}
[SQLitePCL.Batteries_V2]::Init()
$builder = [Microsoft.Data.Sqlite.SqliteConnectionStringBuilder]::new()
$builder.DataSource = Join-Path $root 'tv.db'
$builder.Pooling = $false
$conn = [Microsoft.Data.Sqlite.SqliteConnection]::new($builder.ConnectionString)
try {
    $conn.Open()
    $cmd = $conn.CreateCommand()
    try {
        $cmd.CommandText = @"
CREATE TABLE settings (key TEXT PRIMARY KEY, value TEXT NOT NULL);
INSERT INTO settings VALUES ('source.autoRefresh', 'false'), ('vod.recommendations', '0');
INSERT INTO settings VALUES ('source.imports', @imports), ('source.activeRepo', @repo);
"@
        [void]$cmd.Parameters.AddWithValue('@imports',$imports)
        [void]$cmd.Parameters.AddWithValue('@repo',$repo)
        [void]$cmd.ExecuteNonQuery()
    } finally { $cmd.Dispose() }
} finally { $conn.Dispose() }
New-Item -ItemType File -Path (Join-Path $root 'winui-qa.fixture') | Out-Null
$root
