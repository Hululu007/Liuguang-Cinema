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
    [ValidateSet('steady','short','early','long','audio','jitter')][string]$SplitClock,
    [ValidateSet('steady','early','outage','jitter','audio')][string]$NativeClock,
    [switch]$UseDirectSound,
    [switch]$LateEndpoint,
    [switch]$RecoverSplit,
    [switch]$AudioVariants,
    [switch]$VerifyPauseFrames,
    [switch]$AudibleProbe,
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
if ($RecoverSplit -and ($LateEndpoint -or !$AudioVariants -or $NativeClock -ne 'outage')) {
    throw 'Use RecoverSplit with NativeClock outage and AudioVariants to exercise recovery during the long outage.'
}
if (($LateEndpoint -and ($NativeClock -ne 'steady' -or $UseDirectSound)) -or ($AudioVariants -and !$NativeClock)) {
    throw 'LateEndpoint requires steady WASAPI. AudioVariants requires NativeClock.'
}
if ($UseDirectSound -and !$NativeClock) {
    throw 'UseDirectSound requires a standalone NativeClock run.'
}
if ($AudibleProbe -and (!$NativeClock -or @($Modes).Count -ne 1)) {
    throw 'AudibleProbe requires a single local NativeClock run and explicit opt-in.'
}
if ($NativeClock -and ($Site -ne 'CloudFixture' -or $DecodeToMemory -or $SplitClock -or $Hover -or $LongPause -or
    $SteadySeconds -notin (40..90) -or $SeekDuringStall -or $StopDuringStall -or $InspectPreviewBuffer -or $Genre)) {
    throw 'NativeClock requires its own isolated CloudFixture run and 40 to 90 steady seconds.'
}
if ($SplitClock -and ($Site -ne 'CloudFixture' -or !$DecodeToMemory -or !$Hover -or $SteadySeconds -notin (20..80) -or $LongPause)) {
    throw 'SplitClock requires CloudFixture, DecodeToMemory, Hover and 20 to 80 steady seconds.'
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
function Test-SplitPauseFrames([string]$Root,[object[]]$Events) {
    # testsrc2 moves a diagonal across the left red band in a 4000 ms cycle.
    # Two columns disambiguate direction, except exactly at a turning point.
    Add-Type -AssemblyName System.Drawing
    $snapshots=@($Events | Where-Object { $_.PSObject.Properties.Name -contains 'chartIndex' })
    $pause=@($Events | Where-Object { $_.PSObject.Properties.Name -contains 'resumeAt' })
    if ($snapshots.Count -ne 7 -or $pause.Count -ne 1) { throw 'Incomplete clock chart probe' }
    $before=@()
    $after=@()
    for ($i=0;$i -lt $snapshots.Count;$i++) {
        $row=$snapshots[$i]
        if ($row.chartIndex -ne $i -or !$row.ok) { throw "Missing clock frame $i" }
        $bitmap=[Drawing.Bitmap]::new((Join-Path $Root "clock-$i.png"))
        try {
            if ($bitmap.Width -ne 2560 -or $bitmap.Height -ne 1440) { throw 'Expected the split-clock 1440p chart' }
            $lines=foreach($x in 160,366) {
                $ys=@(for($y=0;$y -lt $bitmap.Height;$y++) {
                    $p=$bitmap.GetPixel($x,$y)
                    if (($p.B + $p.G) -gt 78) { $y }
                })
                if (!$ys.Count) { -1 } else { [int](2000*$ys[[int][Math]::Floor($ys.Count/2)]/$bitmap.Height) }
            }
        } finally { $bitmap.Dispose() }
        if ($lines[0] -lt 0 -or $lines[1] -lt 0 -or [Math]::Abs($lines[0]-$lines[1]) -lt 60) { continue }
        $phase=if ($lines[1] -gt $lines[0]) { $lines[0] } else { 4000-$lines[0] }
        $elapsed=if ($i -lt 2) { $row.at } else { $row.at-($pause[0].resumeAt-$pause[0].pauseSentAt) }
        $offset=(($phase-$elapsed)%4000+4000)%4000
        if ($i -lt 2) { $before+=$offset } else { $after+=$offset }
    }
    if (!$before.Count -or $after.Count -lt 3) { throw 'Cannot verify chart continuity' }
    $errors=@(foreach ($t in $after) { [Math]::Abs((($t-$before[-1]+6000)%4000)-2000) })
    $median=($errors | Sort-Object)[[int][Math]::Floor($errors.Count/2)]
    [pscustomobject]@{ pauseFrameDeltaMs=$median; usableFrames=$after.Count } | ConvertTo-Json -Compress
    if ($median -gt 240) { throw 'Visible timeline jumped after resuming' }
}

if ($VerifyPauseFrames -and ($NativeClock -notin @('steady','jitter') -or !$AudioVariants)) {
    throw 'VerifyPauseFrames requires the steady or jitter split-clock chart with AudioVariants.'
}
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
    $start.Environment['TV_QA_CLOCK_CHART'] = if ($VerifyPauseFrames) { '1' } else { '0' }
    $start.Environment['TV_QA_SPLIT_CLOCK'] = if ($NativeClock) { $NativeClock } else { [string]$SplitClock }
    $start.Environment['TV_QA_SYSTEM_AUDIO'] = if ($NativeClock) { '1' } else { '0' }
    $start.Environment['TV_QA_DIRECTSOUND'] = if ($UseDirectSound) { '1' } else { '0' }
    $start.Environment['TV_QA_LATE_ENDPOINT'] = if ($LateEndpoint) { '1' } else { '0' }
    $start.Environment['TV_QA_AUDIO_VARIANTS'] = if ($AudioVariants) { '1' } else { '0' }
    $start.Environment['TV_QA_RECOVER_SPLIT'] = if ($RecoverSplit) { '1' } else { '0' }
    $start.Environment['TV_QA_AUDIBLE_PROBE'] = if ($AudibleProbe) { '1' } else { '0' }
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
        if ($VerifyPauseFrames) {
            $events = @(Get-Content -LiteralPath (Join-Path $root 'window.jsonl') | ForEach-Object { $_ | ConvertFrom-Json })
            Test-SplitPauseFrames -Root $root -Events $events
        }
    } finally {
        Close-WinUIFixtureProcess -Process $process -Root $root
        if ($VerifyPauseFrames) {
            foreach ($i in 0..6) {
                $snapshot = Join-Path $root "clock-$i.png"
                if (Test-Path -LiteralPath $snapshot -PathType Leaf) { Remove-Item -LiteralPath $snapshot -Force }
            }
        }
    }
    $profiles += $root
}
if ($NativeClock) {
    foreach ($root in $profiles) {
        $events = @(Get-Content (Join-Path $root 'window.jsonl') | ForEach-Object { $_ | ConvertFrom-Json })
        $last = $events[-1]
        $log = Get-Content -LiteralPath (Join-Path $root 'diagnostic.log') -Raw
        $hardware = $log -match 'using hw decoder module|Using D3D11VA .*for hardware decoding'
        # Emit only the fixed numeric timeline fields before any assertion.
        # The per-run profile is disposable, including on a failed check.
        if ($last.completed -and $last.systemOutput) {
            if ($last.lostPictures -gt 4 -or $last.lostAudio -gt 0) {
                $events | Where-Object { $_.PSObject.Properties.Name -contains 'changeAt' } |
                    Select-Object -First 8 changeAt, TimeMs, MediaGeneration, LostPictures, DisplayedPictures, LostAudioBuffers |
                    ForEach-Object { $_ | ConvertTo-Json -Compress }
            }
            if ($last.reopens -gt 0) {
                $events | Where-Object { $_.PSObject.Properties.Name -contains 'reopenAt' } |
                    Select-Object reopenAt, TimeMs, previousGeneration, MediaGeneration | ConvertTo-Json -Compress
                # Do not export URLs, provider names, local paths or native logs.
                [regex]::Matches($log, '播放解码预算: generation=\d+|音频时钟自愈: generation=\d+, action=\w+|自适应画质/码率切换完成|播放恢复: reason=\w+|静音起播后音频设备已就绪|切换软件解码重开|硬件解码器不可用|原生 HDR 表面视频转换器创建失败') |
                    ForEach-Object { $_.Value }
            }
            $last | ConvertTo-Json -Compress
        }
        if ($AudibleProbe) {
            $probe = @($events | Where-Object { $_.processTone })
            $probe | ConvertTo-Json -Compress
            if ($probe.Count -ne 1 -or $probe.onsetMs -lt 1 -or $probe.onsetMs -gt 1200 -or $probe.frames -lt 38000 -or $probe.hz -notin (370..380) -or
                $probe.longestQuietMs -gt 50 -or $probe.peak -lt 2 -or $probe.volume -ne 8) {
                throw "Process-only low-volume tone was missing or interrupted in $root"
            }
        }
        if ($RecoverSplit -and (@($events | Where-Object recoveryAt).Count -ne 1 -or $last.reopens -ne 1 -or
            $last.recoveredMs -notin (1..3000))) { throw 'Expected one split recovery within 3 seconds.' }
        if ($LateEndpoint -and (@($events | Where-Object recoveredEndpoint).Count -ne 1 -or
            $last.generation -ne 2 -or $last.reopens -ne 0)) { throw 'Expected one resume of the delayed audio device.' }
        if ($events[0].PlayerOnly -or $hardware -eq $events[0].software -or $log -notmatch 'Shutdown completed' -or
            !$last.completed -or !$last.systemOutput -or $last.volume -ne 0 -or $last.tailMs -lt 17000 -or
            (!$RecoverSplit -and $NativeClock -in @('steady','jitter') -and
                ($last.reopens -gt 0 -or $last.lostPictures -notin (0..4) -or $last.late -notin (0..4) -or $last.flush -notin (0..2) -or
                 $last.maxPresentQuietMs -gt 330 -or $last.maxSampleGapMs -gt 450 -or `
                 $last.maxClockQuietMs -gt 1600 -or $last.maxVideoQuietMs -gt 1100 -or $last.maxAudioQuietMs -gt 1500 -or
                 $last.maxAudioSnapshotGapMs -gt 1100 -or $last.maxAudioUncoveredMs -gt 450 -or $last.lostAudio -gt 0)) -or
            ($UseDirectSound -and $last.backend -notmatch 'DirectSound') -or
            $last.tailLate -notin (0..4) -or $last.tailFlush -notin (0..2) -or $last.tailSilence -notin (0..2) -or
            $last.tailPlayed -lt 550 -or $last.tailDisplay -lt 400 -or $last.tailPicturesLost -notin (0..4) -or $last.tailLost -notin (0..4) -or
            $last.advanceMs -lt ($SteadySeconds - 15) * 1000 -or $events[0].memory -ne $false -or
            @($events | Where-Object { $_.splitClock -eq $NativeClock -and $_.audioTracks -eq 3 -and $_.variants -eq [bool]$AudioVariants }).Count -ne 1 -or
            @($events | Where-Object { $_.phase -eq 'native-playing' -and $_.winui }).Count -ne 1) {
            $started = @($events | Where-Object { $_.phase -eq 'native-playing' -and $_.winui }).Count
            $stopped = $log -match 'Shutdown completed'
            throw "Native output regression failed (hardware=$hardware expectedSoftware=$($events[0].software) windowStarts=$started stopped=$stopped) in $root"
        }
    }
    return
}
& "$PSScriptRoot/check-winui-playback.ps1" -Profile $profiles -SeekDuringStall:$SeekDuringStall -StopDuringStall:$StopDuringStall -LongForm:([bool]$Genre) -SteadySeconds $SteadySeconds -Hover:$Hover -LongPause:$LongPause -DecodeToMemory:$DecodeToMemory -InspectPreviewBuffer:$InspectPreviewBuffer
