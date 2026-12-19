[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$AppDirectory,
    [Parameter(Mandatory)][string]$Media,
    [Parameter(Mandatory)][string]$OutputDirectory,
    [ValidateRange(20,600)][int]$Seconds = 90,
    [switch]$AutomaticQuality,
    [switch]$DecodeToMemory,
    [switch]$SoftwareDecoding,
    [switch]$HardwareDecoding
)
$ErrorActionPreference = 'Stop'
Set-Location -LiteralPath (Split-Path -Parent $PSScriptRoot)
$app = (Resolve-Path -LiteralPath $AppDirectory).Path
$output = (New-Item -ItemType Directory -Force -Path $OutputDirectory).FullName
$dotnet = (Resolve-Path '.dotnet/dotnet.exe').Path
$sdk = & $dotnet --version
$ref = Get-ChildItem '.dotnet/packs/Microsoft.NETCore.App.Ref' -Directory | Sort-Object { [version]$_.Name } -Descending | Select-Object -First 1
$references = Get-ChildItem (Join-Path $ref.FullName 'ref/net10.0') -Filter '*.dll' | ForEach-Object { '/reference:"{0}"' -f $_.FullName }
Import-Module "$PSScriptRoot/WorkspaceStorage.psm1"
$run = New-CinemaTestRun -Purpose playback-stress
$oldRoot = $env:TV_DATA_ROOT
try {
    $env:TV_DATA_ROOT = Join-Path $run.Path 'profile'
    $testBuild = Join-Path $run.Path 'TV.ReleaseRegression.dll'
    $assembly = Join-Path $app ('TV.PlaybackStress.' + [guid]::NewGuid().ToString('N') + '.dll')
    $responseFile = Join-Path $run.Path 'compiler.rsp'
    @('/nologo','/target:exe','/nullable:enable','/langversion:latest',('/out:"{0}"' -f $testBuild),
        ('/reference:"{0}/TV.dll"' -f $app),('/reference:"{0}/LibVLCSharp.dll"' -f $app),('/reference:"{0}/CommunityToolkit.Mvvm.dll"' -f $app)) +
        $references + ('"{0}/playback-stress-driver.cs"' -f $PSScriptRoot) + ('"{0}/playback-stability-regressions.cs"' -f $PSScriptRoot) |
        Set-Content -LiteralPath $responseFile -Encoding utf8
    & "$PSScriptRoot/Build-RegressionTool.ps1" -Tool playback-stress -Dotnet $dotnet -Compiler ".dotnet/sdk/$sdk/Roslyn/bincore/csc.dll" -ResponseFile $responseFile -OutputFile $testBuild
    Copy-Item -LiteralPath $testBuild -Destination $assembly
    try {
        $mediaAddress = $Media
        $uri = $null
        if (-not ([Uri]::TryCreate($Media, [UriKind]::Absolute, [ref]$uri) -and $uri.Scheme -in @('http','https'))) { $mediaAddress = (Resolve-Path -LiteralPath $Media).Path }
        $arguments = @('exec','--runtimeconfig',"$app/TV.runtimeconfig.json",'--depsfile',"$app/TV.deps.json",$assembly,$run.Path,$mediaAddress,[string]$Seconds)
        if ($DecodeToMemory) { $arguments += 'decode-to-memory' }
        if ($AutomaticQuality) { $arguments += 'automatic' }
        if ($SoftwareDecoding) { $arguments += 'software' }
        if ($HardwareDecoding) { $arguments += 'hardware' }
        & $dotnet @arguments
        $exitCode = $LASTEXITCODE
    } finally { Remove-Item -LiteralPath $assembly -Force }
    exit $exitCode
} finally {
    $env:TV_DATA_ROOT = $oldRoot
    try {
        foreach ($file in (Get-ChildItem -LiteralPath $run.Path -File)) {
            if ($file.Name -eq 'playback-stress.json' -or $file.Name -match '^preview-[\w-]+\.bmp$') {
                Copy-Item -LiteralPath $file.FullName -Destination $output
            }
        }
    } finally { Close-CinemaTestRun -Run $run }
}
