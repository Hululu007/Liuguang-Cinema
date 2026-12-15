[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$AppDirectory,
    [Parameter(Mandatory)][string]$FixtureDirectory,
    [Parameter(Mandatory)][string]$OutputDirectory,
    [Parameter(Mandatory)][ValidateSet('AiGua','Qmdj','Aiyf','CloudFixture','DMmodu','giri','JPian')][string]$Site,
    [ValidateSet('drama','animation','movie')][string]$Genre,
    [ValidateRange(1,100)][int]$SamplePage = 1,
    [ValidateRange(0,2147483647)][int]$SampleSeed = (Get-Random -Minimum 1 -Maximum 2147483647),
    [ValidateRange(0,99)][int]$SampleRank = 0,
    [ValidateRange(0,99)][int]$SampleLine = 0,
    [ValidatePattern('^[0-9]{1,15}$')][string]$ExpectedSampleId,
    [string]$Media,
    [Parameter(Mandatory)][ValidateRange(1, 63)][int]$Processors,
    [ValidateRange(0,1800)][int]$SteadySeconds = 0,
    [switch]$Hover,
    [switch]$LongPause,
    [switch]$DecodeToMemory,
    [switch]$InspectPreviewBuffer,
    [switch]$TraceNative,
    [switch]$SeekDuringStall,
    [switch]$StopDuringStall,
    [switch]$DisableSmartPrefetch,
    [ValidateSet('software','hardware')][string[]]$Modes = @('software','hardware')
)
# Only use a disposable, signed-out test configuration. Never point this at the installed profile.
$ErrorActionPreference = 'Stop'
. "$PSScriptRoot/Copy-WinUIFixture.ps1"
if ($Hover -and $LongPause) { throw 'Use separate runs for hover and long pause.' }
if ($Site -in 'DMmodu','giri','JPian' -and !$DecodeToMemory) { throw 'Online sampling requires in-memory audio.' }
if ($Genre -or $Site -eq 'JPian') {
    if (!(($Genre -in 'movie','drama' -and $Site -eq 'JPian') -or ($Genre -eq 'animation' -and $Site -in 'DMmodu','giri'))) {
        throw 'Choose JPian for drama/movie and DMmodu or giri for animation.'
    }
    Write-Host "Long form $Genre page=$SamplePage seed=$SampleSeed rank=$SampleRank line=$SampleLine"
} elseif ($SampleRank -or $ExpectedSampleId -or $SampleLine -or $SteadySeconds -gt 120) {
    throw 'Provide -Genre to select a long-form sample or observe for more than two minutes.'
}
if ($InspectPreviewBuffer -and !$Hover) { throw 'Preview buffer comparison requires -Hover.' }
if ($TraceNative -and $Site -ne 'CloudFixture' -and !($Genre -and $ExpectedSampleId -and $DecodeToMemory)) {
    throw 'Native event categories require a local fixture or a pinned long-form sample with in-memory audio.'
}
if ($SteadySeconds -and ($SteadySeconds -lt 12 -or ($Site -ne 'CloudFixture' -and !$DecodeToMemory))) {
    throw 'Extended observation requires a fixture or in-memory audio and 12 to 1800 seconds.'
}
if ($DisableSmartPrefetch -and (!$DecodeToMemory -or $Site -ne 'CloudFixture')) { throw 'Disabling lookahead for testing requires a local fixture and -DecodeToMemory.' }
if ($SeekDuringStall -and $StopDuringStall) { throw 'Test one operation per run.' }
if (($SeekDuringStall -or $StopDuringStall) -and ($Site -ne 'CloudFixture' -or !$DecodeToMemory -or $SteadySeconds -ne 16 -or $Hover -or $LongPause)) {
    throw 'Use -SeekDuringStall or -StopDuringStall with -Site CloudFixture -DecodeToMemory -SteadySeconds 16 and no other scenario.'
}
if ($Site -eq 'CloudFixture') {
    $sample = Get-Item -LiteralPath $Media
    if ($SeekDuringStall -or $StopDuringStall) {
        if ($sample.PSIsContainer -or $sample.Extension -ne '.m3u8') { throw 'A 200-second local VOD test playlist is required.' }
        $manifest = Get-Content -LiteralPath $sample.FullName -Raw
        if ([regex]::Matches($manifest, '(?m)^#EXTINF:4(?:\.0+)?,\r?$').Count -ne 50) { throw 'Expected 50 four-second segments.' }
        foreach ($n in 0..49) {
            $leaf = 'chunk-{0:000}.ts' -f $n
            if (!$manifest.Contains($leaf) -or !(Test-Path -LiteralPath (Join-Path $sample.DirectoryName $leaf) -PathType Leaf)) { throw "Missing $leaf" }
        }
        $Media = $sample.FullName
    } elseif (!$sample.PSIsContainer -and $sample.Extension -eq '.mp4') { $Media = $sample.FullName }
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
    $start.Environment['TV_QA_GENRE'] = [string]$Genre
    $start.Environment['TV_QA_SAMPLE_PAGE'] = [string]$SamplePage
    $start.Environment['TV_QA_SAMPLE_SEED'] = [string]$SampleSeed
    $start.Environment['TV_QA_SAMPLE_RANK'] = [string]$SampleRank
    $start.Environment['TV_QA_SAMPLE_LINE'] = [string]$SampleLine
    $start.Environment['TV_QA_SAMPLE_ID'] = [string]$ExpectedSampleId
    $start.Environment['TV_QA_NO_LOOKAHEAD'] = if ($DisableSmartPrefetch) { '1' } else { '0' }
    $start.Environment['TV_QA_STOP_STALLED'] = if ($StopDuringStall) { '1' } else { '0' }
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
                $category = if ($line -match 'reading while paused|thread_get_buffer\(\) failed|get_buffer\(\) failed|no frame!|Failed to create video converter|Failed to set on top|dropping late audio|picture is too late') {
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
& "$PSScriptRoot/check-winui-playback.ps1" -Profile $profiles -SeekDuringStall:$SeekDuringStall -StopDuringStall:$StopDuringStall -LongForm:([bool]$Genre) -SteadySeconds $SteadySeconds -Hover:$Hover -LongPause:$LongPause -DecodeToMemory:$DecodeToMemory -InspectPreviewBuffer:$InspectPreviewBuffer
