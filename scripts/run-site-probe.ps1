[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$OutputDirectory,
    [string]$AppDirectory,
    [string]$Config = '-',
    [string[]]$SiteKey,
    [string[]]$ImportUrl,
    [string]$LocalRepository,
    [string]$RepositoryId,
    [string]$RepositoryName,
    [string[]]$RepoPack,
    [switch]$AllowExternal,
    [switch]$RoutesOnly,
    [switch]$ManifestOnly,
    [string]$SearchTerm,
    [ValidateRange(2, 60)][int]$RequestTimeoutSeconds = 15,
    [string]$LiveChannel,
    [string]$VodId,
    [ValidateRange(0, 10000)][int]$EpisodeIndex = 0,
    [switch]$DecodeSample,
    [switch]$AllLines,
    [switch]$DecodeAllLines
)

$ErrorActionPreference = 'Stop'
if ($ManifestOnly -and (@($ImportUrl).Count -ne 1 -or $AllowExternal -or $RoutesOnly -or $DecodeSample -or $DecodeAllLines -or $LocalRepository -or $RepoPack -or $Config -ne '-')) {
    throw 'ManifestOnly accepts one import address, without component preparation or site queries.'
}
if ($RoutesOnly -and ($AllowExternal -or $ImportUrl -or $DecodeSample -or $DecodeAllLines)) {
    throw 'RoutesOnly expects a local repository and no live or external execution.'
}
Set-Location (Split-Path -Parent $PSScriptRoot)
$dotnet = (Get-Item -LiteralPath '.dotnet/dotnet.exe').FullName
$directories = if ($AppDirectory) { @($AppDirectory) } else {
    'src/TV/bin/x64/Release/net10.0-windows10.0.19041.0/win-x64',
    'src/TV/bin/Release/net10.0-windows10.0.19041.0/win-x64'
}
$appCandidates = @($directories | Where-Object { Test-Path -LiteralPath (Join-Path $_ 'TV.dll') } |
    Sort-Object { (Get-Item -LiteralPath (Join-Path $_ 'TV.dll')).LastWriteTimeUtc } -Descending)
if ($appCandidates.Count -eq 0) { throw 'TV.dll not found under src/TV/bin/(x64/)Release/... Build TV.csproj first.' }
$app = (Get-Item -LiteralPath $appCandidates[0]).FullName
if ($Config -ne '-') { $Config = (Get-Item -LiteralPath $Config).FullName }
$report = (New-Item -ItemType Directory -Force -Path $OutputDirectory).FullName
$sdk = & $dotnet --version
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
$ref = Get-ChildItem '.dotnet/packs/Microsoft.NETCore.App.Ref' -Directory |
    Sort-Object { [version]$_.Name } -Descending | Select-Object -First 1
$platformReferences = Get-ChildItem (Join-Path $ref.FullName 'ref/net10.0') -Filter '*.dll' |
    ForEach-Object { '/reference:"{0}"' -f $_.FullName }
$assembly = Join-Path $app "SiteAudit-$([guid]::NewGuid().ToString('N')).dll"
Import-Module "$PSScriptRoot/WorkspaceStorage.psm1"
$run = New-CinemaTestRun -Purpose site-probe
$oldRoot = $env:TV_DATA_ROOT
try {
    $env:TV_DATA_ROOT = Join-Path $run.Path 'profile'
    $testBuild = Join-Path $run.Path 'SiteAudit.dll'
    $responseFile = Join-Path $run.Path 'compiler.rsp'
    $arguments = @('/nologo','/target:exe','/nullable:enable','/langversion:latest',
        ('/out:"{0}"' -f $testBuild), ('/reference:"{0}/TV.dll"' -f $app),
        ('/reference:"{0}/CommunityToolkit.Mvvm.dll"' -f $app), ('/reference:"{0}/LibVLCSharp.dll"' -f $app))
    $arguments + $platformReferences + ('"{0}/site-probe.cs"' -f $PSScriptRoot) |
        Set-Content -LiteralPath $responseFile -Encoding UTF8
    try {
        & "$PSScriptRoot/Build-RegressionTool.ps1" -Tool site-probe -Dotnet $dotnet -Compiler ".dotnet/sdk/$sdk/Roslyn/bincore/csc.dll" -ResponseFile $responseFile -OutputFile $testBuild
        [IO.File]::Copy($testBuild,$assembly,$false)
        $hostArguments = @('exec', '--runtimeconfig', "$app/TV.runtimeconfig.json", '--depsfile', "$app/TV.deps.json",
            $assembly, $Config, $env:TV_DATA_ROOT) + $SiteKey
        foreach ($url in $ImportUrl) { $hostArguments += "--import=$url" }
        if ($LocalRepository) { $hostArguments += "--local=$((Get-Item -LiteralPath $LocalRepository).FullName)" }
        foreach ($pack in $RepoPack) { $hostArguments += "--pack=$((Get-Item -LiteralPath $pack).FullName)" }
        if ($AllowExternal) { $hostArguments += '--allow-external' }
        if ($ManifestOnly) { $hostArguments += '--manifest-only' }
        if ($RoutesOnly) { $hostArguments += '--routes-only' }
        if ($RepositoryId) { $hostArguments += "--repository-id=$RepositoryId" }
        if ($RepositoryName) { $hostArguments += "--repository-name=$RepositoryName" }
        if ($SearchTerm) { $hostArguments += "--search-term=$SearchTerm" }
        $hostArguments += "--request-timeout=$RequestTimeoutSeconds"
        if ($LiveChannel) { $hostArguments += "--live-channel=$LiveChannel" }
        if ($VodId) { $hostArguments += "--vod-id=$VodId" }
        $hostArguments += "--episode-index=$EpisodeIndex"
        if ($DecodeSample) { $hostArguments += '--decode-sample' }
        if ($AllLines) { $hostArguments += '--all-lines' }
        if ($DecodeAllLines) { $hostArguments += '--decode-all-lines' }
        $previousErrorActionPreference = $ErrorActionPreference
        $ErrorActionPreference = 'Continue'
        $probeStartedAt = [DateTimeOffset]::UtcNow
        & $dotnet @hostArguments 1> (Join-Path $report 'probe.jsonl') 2> (Join-Path $report 'probe.stderr')
        $probeExitCode = $LASTEXITCODE
        $ErrorActionPreference = $previousErrorActionPreference
        $engineJar = Join-Path $app 'runtime/catvod-engine.jar'
        $validRecords = 0
        $parseErrors = 0
        foreach ($line in Get-Content -LiteralPath (Join-Path $report 'probe.jsonl')) {
            if ([string]::IsNullOrWhiteSpace($line)) { continue }
            try {
                $record = $line | ConvertFrom-Json -ErrorAction Stop
                $fields = @($record.PSObject.Properties.Name)
                $required = if ($ManifestOnly) { 'Groups','Backups','Sites','Lives','Uz' } else { 'Key','Home','Category','Search','Detail','Play' }
                if ($required | Where-Object { $_ -notin $fields }) { $parseErrors++ }
                else { $validRecords++ }
            }
            catch { $parseErrors++ }
        }
        [ordered]@{
            startedAtUtc = $probeStartedAt.ToString('o')
            finishedAtUtc = [DateTimeOffset]::UtcNow.ToString('o')
            exitCode = $probeExitCode
            recordCount = $validRecords
            parseErrors = $parseErrors
            decodeMode = if ($DecodeSample -or $DecodeAllLines) { 'software/dummy' } else { 'none' }
            appDirectory = $app
            engineSha256 = if (Test-Path -LiteralPath $engineJar) { (Get-FileHash -LiteralPath $engineJar -Algorithm SHA256).Hash.ToLowerInvariant() } else { $null }
        } | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $report 'run-result.json') -Encoding utf8
        exit $probeExitCode
    }
    finally {
        if (Test-Path -LiteralPath $assembly) { Remove-Item -LiteralPath $assembly }
    }
} finally {
    $env:TV_DATA_ROOT = $oldRoot
    Close-CinemaTestRun -Run $run
}
