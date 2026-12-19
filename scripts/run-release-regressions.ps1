[CmdletBinding()]
param(
    [string]$AppDirectory = 'src/TV/bin/x64/Release/net10.0-windows10.0.19041.0/win-x64',
    [string]$OutputDirectory = 'artifacts/qa-release',
    [switch]$VerifyDefaultService,
    [switch]$RepositoryAdaptationOnly,
    [switch]$DesktopOnly,
    [switch]$PreferencesOnly,
    [switch]$WidgetsOnly,
    [switch]$VerifyWidgetNetwork,
    [switch]$VerifyCastDiscovery,
    [switch]$VerifyPublishedWidgets,
    [string]$WidgetPath,
    [ValidateRange(1, 64)][int]$WidgetModule,
    [ValidateRange(1, 150)][int]$WidgetCategory,
    [switch]$ShaderOnly,
    [switch]$VerifyPython,
    [switch]$VerifyBundledRuntimes,
    [switch]$DecodeToMemory,
    [ValidateSet('separate','unified','single','proxy','proxy-hinted','proxy-dash','proxy-compatible','proxy-recovery','proxy-reserve','proxy-pause','proxy-wake')][string]$ClockMode,
    [ValidateSet('steady','short','long','audio','early','jitter','outage')][string]$ClockNetwork = 'steady',
    [string]$PlaybackStressMedia,
    [switch]$PlaybackStressAutoQuality,
    [ValidateRange(20, 600)][int]$PlaybackStressSeconds = 90
)

$ErrorActionPreference = 'Stop'
if ($WidgetCategory -and !$WidgetModule) { throw '-WidgetCategory requires -WidgetModule.' }
if ($WidgetModule -and !$WidgetPath) { throw '-WidgetModule requires -WidgetPath.' }
if ($WidgetPath) {
    if ($VerifyDefaultService -or $RepositoryAdaptationOnly -or $PreferencesOnly -or $DesktopOnly -or $WidgetsOnly -or
        $VerifyWidgetNetwork -or $VerifyCastDiscovery -or $VerifyPublishedWidgets -or $ShaderOnly -or $VerifyPython -or
        $VerifyBundledRuntimes -or $PlaybackStressMedia -or $DecodeToMemory) {
        throw 'Run -WidgetPath separately from regression checks.'
    }
    $source = Get-Item -LiteralPath $WidgetPath
    if ($source.PSIsContainer -or $source.Extension -ine '.js') { throw 'Supply one local .js script.' }
    $WidgetPath = $source.FullName
}
$root = Split-Path -Parent $PSScriptRoot
Set-Location -LiteralPath $root
$app = (Get-Item -LiteralPath $AppDirectory).FullName
Import-Module "$PSScriptRoot/WorkspaceStorage.psm1"
$run = New-CinemaTestRun -Purpose release
$profile = $run.Path
$oldRoot = $env:TV_DATA_ROOT
try {
    $env:TV_DATA_ROOT = Join-Path $profile 'profile'
    $dotnet = if (Test-Path '.dotnet/dotnet.exe') { (Get-Item '.dotnet/dotnet.exe').FullName } else { (Get-Command dotnet).Source }
    $sdk = & $dotnet --version
    if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
    $dotnetHome = Split-Path -Parent $dotnet
    $ref = Get-ChildItem -LiteralPath (Join-Path $dotnetHome 'packs/Microsoft.NETCore.App.Ref') -Directory |
        Where-Object { $_.Name -match '^10\.\d+\.\d+(?:[-+].*)?$' } |
        Sort-Object { [version][regex]::Match($_.Name, '^\d+\.\d+\.\d+').Value } -Descending |
        Select-Object -First 1
    if (-not $ref) { throw 'No .NET 10 reference pack was found.' }
    $references = Get-ChildItem -LiteralPath (Join-Path $ref.FullName 'ref/net10.0') -Filter '*.dll' |
        ForEach-Object { '/reference:"{0}"' -f $_.FullName }
    $torrentReferences = Get-ChildItem -LiteralPath $app -Filter 'MonoTorrent*.dll' -File |
        ForEach-Object { '/reference:"{0}"' -f $_.FullName }
    $shaderReferences = Get-ChildItem -LiteralPath $app -Filter 'SharpDX*.dll' -File |
        ForEach-Object { '/reference:"{0}"' -f $_.FullName }
    $assemblyName = 'TV.ReleaseRegression.dll'
    $testBuild = Join-Path $profile $assemblyName
    # Keep the assembly identity required by InternalsVisibleTo while using a unique copied filename.
    $assembly = Join-Path $app ('TV.ReleaseRegression.' + [Guid]::NewGuid().ToString('N') + '.dll')
    $responseFile = Join-Path $profile 'compile.rsp'
    $regressionExitCode = 1
    @('/nologo', '/target:exe', '/nullable:enable', '/langversion:latest',
        ('/out:"{0}"' -f $testBuild), ('/reference:"{0}/TV.dll"' -f $app), ('/reference:"{0}/LibVLCSharp.dll"' -f $app),
        ('/reference:"{0}/CommunityToolkit.Mvvm.dll"' -f $app)) +
        $references + $torrentReferences + $shaderReferences + ('"{0}/release-regressions.cs"' -f $PSScriptRoot) +
        ('"{0}/playback-stability-regressions.cs"' -f $PSScriptRoot) +
        ('"{0}/av-clock-regressions.cs"' -f $PSScriptRoot) +
        ('"{0}/repository-adaptation-regressions.cs"' -f $PSScriptRoot) +
        ('"{0}/site-link-regressions.cs"' -f $PSScriptRoot) +
        ('"{0}/comment-regressions.cs"' -f $PSScriptRoot) +
        ('"{0}/search-regressions.cs"' -f $PSScriptRoot) +
        ('"{0}/desktop-regressions.cs"' -f $PSScriptRoot) +
        ('"{0}/widget-regressions.cs"' -f $PSScriptRoot) +
        ('"{0}/casting-regressions.cs"' -f $PSScriptRoot) +
        ('"{0}/debug-regressions.cs"' -f $PSScriptRoot) +
        ('"{0}/amns-native-regressions.cs"' -f $PSScriptRoot) +
        ('"{0}/shader-regressions.cs"' -f $PSScriptRoot) |
        Set-Content -LiteralPath $responseFile -Encoding utf8
    & "$PSScriptRoot/Build-RegressionTool.ps1" -Tool release -Dotnet $dotnet -Compiler (Join-Path $dotnetHome "sdk/$sdk/Roslyn/bincore/csc.dll") -ResponseFile $responseFile -OutputFile $testBuild
    [IO.File]::Copy($testBuild, $assembly, $false)
    try {
        $launchArgs = @('exec', '--runtimeconfig', (Join-Path $app 'TV.runtimeconfig.json'),
            '--depsfile', (Join-Path $app 'TV.deps.json'), $assembly, $profile)
        if ($WidgetPath) { $launchArgs += @('--widget-probe', $WidgetPath, [string]$WidgetModule, [string]$WidgetCategory) }
        if ($VerifyDefaultService) { $launchArgs += '--verify-default-service' }
        if ($RepositoryAdaptationOnly) { $launchArgs += '--repository-adaptation-only' }
        if ($DesktopOnly) { $launchArgs += '--desktop-only' }
        if ($PreferencesOnly) { $launchArgs += '--preferences-only' }
        if ($WidgetsOnly) { $launchArgs += '--widgets-only' }
        if ($VerifyCastDiscovery) { $launchArgs += '--verify-cast-discovery' }
        if ($VerifyWidgetNetwork) { $launchArgs += '--widget-network' }
        if ($VerifyPublishedWidgets) { $launchArgs += '--published-widgets' }
        if ($ShaderOnly) { $launchArgs += '--shader-only' }
        if ($VerifyPython) { $launchArgs += '--verify-python' }
        if ($DecodeToMemory) { $launchArgs += '--decode-to-memory' }
        if ($ClockMode) { $launchArgs += @('--split-clock',$ClockMode,$ClockNetwork,[string]$PlaybackStressSeconds) }
        if ($VerifyBundledRuntimes) { $launchArgs += '--verify-bundled-runtimes' }
        if ($PlaybackStressMedia) {
            $stressUri = $null
            $stressAddress = if ([Uri]::TryCreate($PlaybackStressMedia, [UriKind]::Absolute, [ref]$stressUri) -and $stressUri.Scheme -in @('http','https')) {
                $stressUri.AbsoluteUri
            } else { (Get-Item -LiteralPath $PlaybackStressMedia).FullName }
            $launchArgs += @('--playback-stress', $stressAddress, [string]$PlaybackStressSeconds)
            if ($PlaybackStressAutoQuality) { $launchArgs += '--playback-stress-auto-quality' }
        }
        & $dotnet @launchArgs
        $regressionExitCode = $LASTEXITCODE
    }
    finally { Remove-Item -LiteralPath $assembly -Force }
    exit $regressionExitCode
} finally {
    $env:TV_DATA_ROOT = $oldRoot
    try {
        if ($PlaybackStressMedia) {
            $reports = @(Get-ChildItem -LiteralPath $profile -File |
                Where-Object { $_.Name -eq 'playback-stress.json' -or $_.Name -match '^preview-[\w-]+\.bmp$' })
            if ($reports.Count) {
                $output = (New-Item -ItemType Directory -Path (Join-Path $OutputDirectory (Split-Path $profile -Leaf))).FullName
                foreach ($report in $reports) { Copy-Item -LiteralPath $report.FullName -Destination $output }
            }
        }
    } finally { Close-CinemaTestRun -Run $run }
}
