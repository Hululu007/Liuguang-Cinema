[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$AppDirectory,
    [Parameter(Mandatory)][string]$FixtureDirectory,
    [Parameter(Mandatory)][string]$OutputDirectory,
    [Parameter(Mandatory)][ValidateSet('AiGua','Qmdj','Aiyf','CloudFixture')][string]$Site,
    [string]$Media,
    [Parameter(Mandatory)][ValidateRange(1, 63)][int]$Processors,
    [ValidateRange(0,120)][int]$SteadySeconds = 0,
    [switch]$Hover,
    [switch]$LongPause,
    [switch]$DecodeToMemory,
    [switch]$InspectPreviewBuffer,
    [switch]$TraceNative,
    [ValidateSet('software','hardware')][string[]]$Modes = @('software','hardware')
)
# Only use a disposable, signed-out test configuration. Never point this at the installed profile.
$ErrorActionPreference = 'Stop'
. "$PSScriptRoot/Copy-WinUIFixture.ps1"
if ($Hover -and $LongPause) { throw 'Use separate runs for hover and long pause.' }
if ($DecodeToMemory -and $Site -ne 'CloudFixture') { throw 'Use the controlled CloudFixture tone for the PCM reader.' }
if ($InspectPreviewBuffer -and !$Hover) { throw 'Preview buffer comparison requires -Hover.' }
if ($TraceNative -and $Site -ne 'CloudFixture') { throw 'Native tracing requires the controlled CloudFixture media.' }
if ($SteadySeconds -and ($SteadySeconds -lt 12 -or $Site -ne 'CloudFixture')) {
    throw 'Extended observation requires CloudFixture and 12 to 120 seconds.'
}
if ($Site -eq 'CloudFixture') {
    $sample = Get-Item -LiteralPath $Media
    if (!$sample.PSIsContainer -and $sample.Extension -eq '.mp4') { $Media = $sample.FullName }
    else { throw 'CloudFixture requires a test MP4 with a continuous tone.' }
}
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
    Copy-WinUIFixture -AppDirectory $app -Source $fixture -Destination $root
    $start = [Diagnostics.ProcessStartInfo]::new("$app/TV.exe")
    $start.WorkingDirectory = $app
    $start.UseShellExecute = $false
    $start.RedirectStandardError = $TraceNative.IsPresent
    $start.Environment['TV_QA_NATIVE_LOG'] = if ($TraceNative) { '1' } else { '0' }
    $start.Environment['TV_DATA_ROOT'] = $root
    $start.Environment['TV_QA_SITE'] = $Site
    $start.Environment['TV_QA_STEADY'] = [string]$SteadySeconds
    $start.Environment['TV_QA_EXPECT_UNAVAILABLE'] = '0'
    $start.Environment['TV_QA_PCM'] = if ($DecodeToMemory) { '1' } else { '0' }
    $start.Environment['TV_QA_INSPECT_BUFFER'] = if ($InspectPreviewBuffer) { '1' } else { '0' }
    if ($Site -eq 'CloudFixture') { $start.Environment['TV_QA_MEDIA'] = $Media }
    $start.Environment['TV_QA_MODE'] = $mode
    $start.Environment['TV_QA_HOVER'] = if ($Hover) { '1' } else { '0' }
    $start.Environment['TV_QA_LONG_PAUSE'] = if ($LongPause) { '1' } else { '0' }
    $start.Environment['DOTNET_PROCESSOR_COUNT'] = [string]$Processors
    $process = [Diagnostics.Process]::Start($start)
    try {
        $process.ProcessorAffinity = [IntPtr]((1L -shl $Processors) - 1)
        $deadline = 115000 + 1000 * $SteadySeconds
        if ($TraceNative) {
            # Correlate the time of receipt with diagnostic.log. Never save raw URLs or header values.
            $watch = [Diagnostics.Stopwatch]::StartNew()
            $log = Join-Path $root 'native-events.log'
            while ($true) {
                $left = $deadline - $watch.ElapsedMilliseconds
                if ($left -le 0) { throw 'Timed out reading native events.' }
                $line = $process.StandardError.ReadLineAsync().WaitAsync([TimeSpan]::FromMilliseconds($left)).GetAwaiter().GetResult()
                if ($null -eq $line) { break }
                $category = if ($line -match 'reading while paused|get_buffer\(\) failed|no frame!|Failed to create video converter|Failed to set on top|dropping late audio|picture is too late') {
                    $Matches[0]
                } else { 'other stderr' }
                $event = '{0:O} {1}' -f [DateTimeOffset]::Now, $category
                [IO.File]::AppendAllText($log, $event + [Environment]::NewLine)
                Write-Host $event
            }
            $deadline = [Math]::Max(0L, $deadline - $watch.ElapsedMilliseconds)
        }
        if (!$process.WaitForExit([int]$deadline)) { throw 'Main window failed to close within the test deadline.' }
        if ($process.ExitCode -ne 0) { throw "TV.exe exited with code $($process.ExitCode)." }
    } finally { Close-WinUIFixtureProcess -Process $process -Root $root }
    $profiles += $root
}
& "$PSScriptRoot/check-winui-playback.ps1" -Profile $profiles -SteadySeconds $SteadySeconds -Hover:$Hover -LongPause:$LongPause -DecodeToMemory:$DecodeToMemory -InspectPreviewBuffer:$InspectPreviewBuffer
