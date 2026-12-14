# Only receive the Process object created by the current runner. Never
# enumerate or stop other instances, including the user's installed player.
function Close-WinUIFixtureProcess {
    param(
        [Parameter(Mandatory)][System.Diagnostics.Process]$Process,
        [Parameter(Mandatory)][string]$Root
    )
    try {
        if ($Process.HasExited) { return }
        if ($Process.StartInfo.Environment['TV_DATA_ROOT'] -ne $Root -or
            !(Test-Path -LiteralPath (Join-Path $Root 'winui-qa.fixture') -PathType Leaf)) {
            throw 'A test process outlived its fixture. Its identity could not be confirmed.'
        }
        [void]$Process.CloseMainWindow()
        if (!$Process.WaitForExit(10000)) {
            $Process.Kill()
            if (!$Process.WaitForExit(5000)) { throw 'The isolated test process did not terminate.' }
        }
    } finally { $Process.Dispose() }
}

# Used only by the QA build. Keep the file:// root inside the copied test profile.
function Copy-WinUIFixture {
    param(
        [Parameter(Mandatory)][string]$AppDirectory,
        [Parameter(Mandatory)][string]$Source,
        [Parameter(Mandatory)][string]$Destination
    )
    $from = (Resolve-Path -LiteralPath $Source).Path
    $to = (Resolve-Path -LiteralPath $Destination).Path
    if (!(Test-Path -LiteralPath "$from/winui-qa.fixture" -PathType Leaf) -or
        $from -eq $to -or (Get-ChildItem -Force -LiteralPath $to | Select-Object -First 1)) {
        throw 'Use a marked disposable source and a fresh destination.'
    }
    Copy-Item -LiteralPath "$from/tv.db","$from/config","$from/repositories" -Destination $to -Recurse
    if (Test-Path -LiteralPath "$from/packs") { Copy-Item -LiteralPath "$from/packs" -Destination $to -Recurse }
    foreach ($name in 'SQLitePCLRaw.core','SQLitePCLRaw.provider.e_sqlite3','SQLitePCLRaw.batteries_v2','Microsoft.Data.Sqlite') {
        [void][Reflection.Assembly]::LoadFrom((Join-Path $AppDirectory "$name.dll"))
    }
    [SQLitePCL.Batteries_V2]::Init()
    $builder = [Microsoft.Data.Sqlite.SqliteConnectionStringBuilder]::new()
    $builder.DataSource = Join-Path $to 'tv.db'
    $builder.Pooling = $false
    $conn = [Microsoft.Data.Sqlite.SqliteConnection]::new($builder.ConnectionString)
    try {
        $conn.Open()
        $cmd = $conn.CreateCommand()
        $cmd.CommandText = "SELECT value FROM settings WHERE key='source.imports';"
        $before = [string]$cmd.ExecuteScalar()
        $after = $before
        foreach ($folder in 'repositories','packs') {
            $prefix = ([Uri](Join-Path $from $folder)).AbsoluteUri + '/'
            $newPrefix = ([Uri](Join-Path $to $folder)).AbsoluteUri + '/'
            $after = $after.Replace($prefix,$newPrefix)
        }
        if ($after -cne $before) {
            $oldUrls = @((ConvertFrom-Json -InputObject $before -AsHashtable) | ForEach-Object { $_['Url'] })
            $newUrls = @((ConvertFrom-Json -InputObject $after -AsHashtable) | ForEach-Object { $_['Url'] })
            $cmd.CommandText = "UPDATE settings SET value = @data WHERE key = 'source.imports';"
            [void]$cmd.Parameters.AddWithValue('@data',$after)
            [void]$cmd.ExecuteNonQuery()
            for ($j = 0; $j -lt $oldUrls.Count; $j++) {
                if ($newUrls[$j] -ceq $oldUrls[$j]) { continue }
                $ids = @($oldUrls[$j], $newUrls[$j]) | ForEach-Object {
                    'repo-' + [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData(
                        [Text.Encoding]::UTF8.GetBytes($_.Trim()))).Substring(0,12).ToLowerInvariant()
                }
                $cmd.Parameters.Clear()
                $cmd.CommandText = @"
UPDATE settings SET value=@new WHERE key='source.activeRepo' AND value=@old;
UPDATE settings SET key='source.homeSite.' || @new WHERE key='source.homeSite.' || @old;
"@
                [void]$cmd.Parameters.AddWithValue('@old',$ids[0])
                [void]$cmd.Parameters.AddWithValue('@new',$ids[1])
                [void]$cmd.ExecuteNonQuery()
            }
        }
        $cmd.Dispose()
    } finally { $conn.Dispose() }
    New-Item -ItemType File -Path "$to/winui-qa.fixture" | Out-Null
}
