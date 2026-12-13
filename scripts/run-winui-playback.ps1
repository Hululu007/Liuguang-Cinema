[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$AppDirectory,
    [Parameter(Mandatory)][string]$FixtureDirectory,
    [Parameter(Mandatory)][string]$OutputDirectory,
    [Parameter(Mandatory)][ValidateSet('AiGua','Qmdj','Aiyf')][string]$Site,
    [Parameter(Mandatory)][ValidateRange(1, 63)][int]$Processors,
    [switch]$Hover,
    [ValidateSet('software','hardware')][string[]]$Modes = @('software','hardware')
)
# Only use a disposable, signed-out test configuration. Never point this at the installed profile.
$ErrorActionPreference = 'Stop'
$app = (Resolve-Path -LiteralPath $AppDirectory).Path
$fixture = (Resolve-Path -LiteralPath $FixtureDirectory).Path
if (!(Test-Path -LiteralPath "$fixture/winui-qa.fixture" -PathType Leaf)) { throw 'Missing disposable fixture marker.' }
if (![Text.Encoding]::UTF8.GetString([IO.File]::ReadAllBytes("$app/TV.dll")).Contains('ExerciseWindowPlaybackAsync')) {
    throw 'Build with -p:WinUIPlaybackQA=true before using the interactive test runner.'
}
if ($Processors -gt [Environment]::ProcessorCount) { throw 'Processor budget exceeds the available logical CPUs.' }
$profiles = @()
foreach ($mode in $Modes) {
    $root = (New-Item -ItemType Directory -Path (Join-Path $OutputDirectory "$Site-$mode-$Processors")).FullName
    Copy-Item -LiteralPath "$fixture/tv.db","$fixture/config","$fixture/repositories" -Destination $root -Recurse
    New-Item -ItemType File -Path "$root/winui-qa.fixture" | Out-Null
    $start = [Diagnostics.ProcessStartInfo]::new("$app/TV.exe")
    $start.WorkingDirectory = $app
    $start.UseShellExecute = $false
    $start.Environment['TV_DATA_ROOT'] = $root
    $start.Environment['TV_QA_SITE'] = $Site
    $start.Environment['TV_QA_MODE'] = $mode
    $start.Environment['TV_QA_HOVER'] = if ($Hover) { '1' } else { '0' }
    $start.Environment['DOTNET_PROCESSOR_COUNT'] = [string]$Processors
    $process = [Diagnostics.Process]::Start($start)
    try {
        $process.ProcessorAffinity = [IntPtr]((1L -shl $Processors) - 1)
        if (!$process.WaitForExit(115000)) { throw 'Main window did not close within 115 seconds.' }
        if ($process.ExitCode -ne 0) { throw "TV.exe exited with code $($process.ExitCode)." }
    } finally { $process.Dispose() }
    $profiles += $root
}
& "$PSScriptRoot/check-winui-playback.ps1" -Profile $profiles -Hover:$Hover
