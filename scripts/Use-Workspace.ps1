#requires -Version 7.2
# Dot-source in a test shell. This never installs, updates or cleans a tool.
[CmdletBinding()]
param([switch]$AndroidBuild)

& {
    $project = Split-Path -Parent $PSScriptRoot
    $tools = Join-Path $project '.tools'
    $paths = @()
    if (!$env:DOTNET_ROOT -and (Test-Path -LiteralPath "$project/.dotnet/dotnet.exe")) {
        $env:DOTNET_ROOT = (Get-Item -LiteralPath "$project/.dotnet").FullName
    }
    if ($env:DOTNET_ROOT) { $paths += $env:DOTNET_ROOT }
    # Prefer existing project caches. A new checkout can use the user's populated global caches.
    foreach ($entry in @{
        NUGET_PACKAGES = 'nuget-packages'
        NUGET_HTTP_CACHE_PATH = 'nuget-http'
        GRADLE_USER_HOME = 'gradle-home'
    }.GetEnumerator()) {
        $folder = Join-Path $tools $entry.Value
        if (![Environment]::GetEnvironmentVariable($entry.Key) -and (Test-Path -LiteralPath $folder -PathType Container)) {
            [Environment]::SetEnvironmentVariable($entry.Key,$folder)
        }
    }
    # Keep an explicitly configured desktop JDK. For Android builds a global
    # Java 8 installation cannot run Gradle, so reuse an installed modern JDK
    # in this process without editing the user's system environment.
    if (!$env:JAVA_HOME -or $AndroidBuild) {
        $candidates = @(
            if ($env:JAVA_HOME) { $env:JAVA_HOME }
            if ($env:ProgramFiles) {
                Get-ChildItem -Path "$env:ProgramFiles/Microsoft/jdk-21*" -Directory -ErrorAction SilentlyContinue |
                    Sort-Object LastWriteTimeUtc -Descending | ForEach-Object { $_.FullName }
            }
            Get-Command javac -CommandType Application -All -ErrorAction SilentlyContinue |
                ForEach-Object { Split-Path -Parent (Split-Path -Parent $_.Source) }
        )
        $jdkHome = $candidates | Select-Object -Unique | Where-Object {
            if (!(Test-Path -LiteralPath "$_/bin/javac.exe" -PathType Leaf)) { return $false }
            if (!$AndroidBuild) { return $true }
            if (!(Test-Path -LiteralPath "$_/release" -PathType Leaf)) { return $false }
            (Get-Content -LiteralPath "$_/release" -Raw) -match '(?m)^JAVA_VERSION="([0-9]+)' -and [int]$Matches[1] -ge 17
        } | Select-Object -First 1
        if ($jdkHome) { $env:JAVA_HOME = $jdkHome }
        elseif ($AndroidBuild) { throw 'Android builds require an installed JDK 17 or later. Set JAVA_HOME to an existing JDK.' }
    }
    if ($env:JAVA_HOME) { $paths += (Join-Path $env:JAVA_HOME 'bin') }
    if (!$env:ANDROID_HOME) {
        if ($env:ANDROID_SDK_ROOT) { $env:ANDROID_HOME = $env:ANDROID_SDK_ROOT }
        elseif (Test-Path -LiteralPath "$tools/android/platform-tools/adb.exe") { $env:ANDROID_HOME = Join-Path $tools 'android' }
    }
    if ($env:ANDROID_HOME) {
        $paths += Join-Path $env:ANDROID_HOME 'platform-tools'
        if (!$env:ANDROID_SDK_ROOT) { $env:ANDROID_SDK_ROOT = $env:ANDROID_HOME }
        foreach ($entry in @{ ANDROID_AVD_HOME = 'avd'; ANDROID_USER_HOME = 'test-user' }.GetEnumerator()) {
            $folder = Join-Path $env:ANDROID_HOME $entry.Value
            if (![Environment]::GetEnvironmentVariable($entry.Key) -and (Test-Path -LiteralPath $folder -PathType Container)) {
                [Environment]::SetEnvironmentVariable($entry.Key,$folder)
            }
        }
    }
    if (!$env:TV_FFMPEG) {
        $local = Get-ChildItem -Path "$tools/ffmpeg-qa/imageio_ffmpeg/binaries/ffmpeg*.exe" -File -ErrorAction SilentlyContinue |
            Select-Object -First 1
        $system = Get-Command ffmpeg -CommandType Application -ErrorAction SilentlyContinue | Select-Object -First 1
        if ($system) { $env:TV_FFMPEG = $system.Source }
        elseif ($local) { $env:TV_FFMPEG = $local.FullName }
    }
    $existing = $env:PATH -split [Regex]::Escape([IO.Path]::PathSeparator)
    $prepend = @($paths | Where-Object { $_ -notin $existing -and (Test-Path -LiteralPath $_ -PathType Container) })
    if ($prepend.Count) { $env:PATH = ($prepend + @($env:PATH)) -join [IO.Path]::PathSeparator }
}
