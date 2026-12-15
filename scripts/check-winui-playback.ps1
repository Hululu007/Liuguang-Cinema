[CmdletBinding()]
param([Parameter(Mandatory)][string[]]$Profile, [switch]$LongForm, [ValidateRange(0,1800)][int]$SteadySeconds = 0, [switch]$Hover, [switch]$LongPause, [switch]$DecodeToMemory, [switch]$InspectPreviewBuffer, [switch]$StopDuringStall, [switch]$SeekDuringStall)
$ErrorActionPreference = 'Stop'
$failed = 0
foreach ($root in $Profile) {
    if (!(Test-Path -LiteralPath (Join-Path $root 'winui-qa.fixture') -PathType Leaf)) {
        throw 'Expected an isolated WinUI playback fixture.'
    }
    $events = @(Get-Content -LiteralPath (Join-Path $root 'window.jsonl') | ForEach-Object { $_ | ConvertFrom-Json })
    $log = Get-Content -LiteralPath (Join-Path $root 'diagnostic.log') -Raw
    $phases = @($events | Where-Object phase)
    $info = $events[0]
    $problems = @()
    if ([bool]$info.memory -ne [bool]$DecodeToMemory) { $problems += 'unexpected audio output method' }
    $expected = if ($Hover) { 'opening,steady,hovered' } else { 'opening,steady,forward,backward,paused,resumed' }
    if ($StopDuringStall) { $expected = 'opening,steady' }
    if ($LongPause) { $expected = 'opening,steady,paused,resumed' }
    if ($info.PlayerOnly -ne $false -or !$events[-1].completed -or $log -notmatch 'Shutdown completed' -or
        ($phases.phase -join ',') -ne $expected) {
        $problems += 'incomplete main window run'
    }
    $hw = $log -match 'using hw decoder module|Using D3D11VA .*for hardware decoding'
    if ($hw -eq $info.software -or $log -notmatch 'using video decoder module') { $problems += 'decoder' }
    $seeks = [regex]::Matches($log, 'QA native seek gen=(\d+)') | ForEach-Object { $_.Groups[1].Value }
    if (($SeekDuringStall -or $StopDuringStall) -and @($events | Where-Object stalledSegment).Count -ne 1) {
        $problems += 'stall missing'
    }
    if ($SeekDuringStall -and @($events | Where-Object TargetArrivedDuringStall).Count -ne 1) { $problems += 'target during stall' }
    if ($StopDuringStall) {
        if ($seeks -or $null -eq $events[-1].stopMs -or $events[-1].stopMs -gt 2500) { $problems += 'stalled stop' }
    } elseif ($Hover) {
        $samples = @($events | Where-Object { $null -ne $_.fraction })
        if ($samples.Count -ne 9 -or $seeks -or ($samples.fingerprint | Sort-Object -Unique).Count -lt 2) {
            $problems += 'missing or unchanged previews'
        }
        foreach ($sample in $samples) {
            if ([bool]$sample.inspectBuffer -ne [bool]$InspectPreviewBuffer) { $problems += 'unexpected measurement method' }
            if ($sample.top -lt 0 -or $sample.left -lt 0 -or $sample.bottom -gt $sample.trackTop) { $problems += 'preview bounds' }
            if (!$sample.TestImageVisible -or !$sample.fingerprint -or !$sample.PixelWidth -or !$sample.PixelHeight -or
                [Math]::Abs($sample.stamp - $sample.target) -gt 2200) { $problems += 'incorrect image' }
            if ($sample.elapsed -gt 1000) { $problems += 'preview latency' }
        }
    } elseif ($LongPause) {
        if ($seeks -or ($phases.SeekGeneration -join ',') -ne '0,0,0,0' -or $events[-1].holdMs -lt 20000 -or
            $null -eq $events[-1].signalMs) { $problems += 'long pause' }
    } elseif (($seeks -join ',') -ne '8,16,17' -or ($phases.SeekGeneration -join ',') -notmatch '^0,0,8,16,1[67],17$') {
        $problems += 'seek sequence'
    }
    if ($log -match 'Timestamp conversion failed|Could not convert timestamp|no reference clock') { $problems += 'timestamp' }
    if ($log -match 'buffer too late|flushing buffers|playing silence') { $problems += 'audio log' }
    $previous = $null
    foreach ($snap in $phases) {
        $deferred = $snap.phase -eq 'paused' -and $snap.SeekGeneration -eq 16
        if ($deferred -and [Math]::Abs($snap.PositionMs - $snap.LengthMs * 0.36) -gt 100) { $problems += 'paused target' }
        if (!$snap.winui -or $snap.PositionPending -ne $deferred -or $snap.IsPlaying -ne ($snap.phase -ne 'paused') -or
            $snap.HardwareDecoding -eq $info.software -or $snap.HardwareDecoderUnavailable) { $problems += $snap.phase }
        if ($snap.AudioLateDrops -or $snap.AudioOutputFlushes -or $snap.AudioSilenceInserts -or $snap.LostAudioBuffers) {
            $problems += 'audio counters'
        }
        if ($snap.phase -eq 'paused') { continue }
        # Long features may open on silence. Count actual samples at every stage, and require
        # a non-silent signal during continuous playback and each active seek/resume stage.
        if ($DecodeToMemory -and $LongForm -and $snap.pcmFrames -le [long]$previous.pcmFrames) { $problems += 'decoded PCM stalled' }
        if ($DecodeToMemory -and (!$LongForm -or $snap.phase -ne 'opening') -and
            $snap.signalFrames -le [long]$previous.signalFrames) { $problems += 'no new audio signal' }
        if ($snap.AudioTrack -lt 0 -or $snap.PlayedAudioBuffers -le $previous.PlayedAudioBuffers -or
            $snap.DisplayedPictures -le $previous.DisplayedPictures) { $problems += 'output stalled' }
        $previous = $snap
    }
    $steady = $phases | Where-Object phase -eq steady
    if ($LongForm -and (!$DecodeToMemory -or @($events | Where-Object genre).Count -ne 1 -or
        $phases[0].LengthMs -le 1800000 -or $steady.LengthMs -le 1800000)) { $problems += 'long-form duration or sampling' }
    if (!$DecodeToMemory -and $info.key -eq 'CloudFixture' -and !($steady.signalFrames -gt 0)) {
        $problems += 'no process loopback signal during steady playback'
    }
    if ($steady.LostPictures -gt 0) { $problems += 'initial video drops' }
    if ($Hover -and $phases[-1].LostPictures -gt $steady.LostPictures) { $problems += 'video drops during previews' }
    $transitions = @($events | Where-Object transition)
    if (!$Hover -and !$StopDuringStall -and !$LongPause) {
        if (($transitions.transition -join ',') -ne 'forward,backward,resumed') { $problems += 'missing presentation timings' }
        if ($transitions | Where-Object { $_.maxGap -gt 500 -or $_.presents -lt 2 -or $_.firstMs -lt 0 }) { $problems += 'transition presentation stalled' }
        if ($transitions | Where-Object { $_.drops -gt 0 }) { $problems += 'transition renderer drops' }
        # A discontinuity can discard the last queued packet. Flag larger bursts separately.
        foreach ($i in 2..($phases.Count - 1)) {
            if ($phases[$i].LostPictures - $phases[$i - 1].LostPictures -gt 2) { $problems += 'transition video burst' }
        }
    }
    $watch = @($events | Where-Object continuous)
    if ($SteadySeconds) {
        if ($watch.Count -ne 1 -or $watch[0].continuous -ne $SteadySeconds -or
            $steady.TimeMs -lt 1000 * $SteadySeconds -or $steady.SeekGeneration -or
            $watch[0].checks -lt 6 * $SteadySeconds) { $problems += 'incomplete steady playback' }
        if ($LongForm -and ($watch[0].wallMs -lt 1000 * $SteadySeconds -or $watch[0].maxClockJumpMs -gt 2000 -or
            [Math]::Abs($watch[0].mediaMs - $watch[0].wallMs) -gt 2000)) { $problems += 'long-form playback clock' }
        if ($LongForm -and ($watch[0].mediaMs -lt 1000 * $SteadySeconds -or
            [Math]::Abs($watch[0].decodedPcmMs - $watch[0].mediaMs) -gt 1000)) { $problems += 'long-form PCM progress' }
        if ($LongForm -and ($null -eq $watch[0].maxPcmAgeMs -or $watch[0].maxPcmAgeMs -gt 500)) { $problems += 'audio callback stalled' }
        if ($watch[0].DroppedFrames -gt 0) { $problems += 'renderer dropped frames' }
        if ($watch[0].maxUiMs -gt 500) { $problems += 'UI stalled' }
        if ($watch[0].maxPictureGapMs -gt 500 -or $watch[0].presents -lt 1) { $problems += 'swap chain stalled' }
    }
    if ($problems.Count) { $failed++ }
    [pscustomobject]@{
        Site = $info.key
        Audio = if ($DecodeToMemory) { 'PCM memory, no device' } else { 'Device' }
        Preview = if ($InspectPreviewBuffer) { 'Bound bitmap only' } elseif ($Hover) { 'XAML readback' } else { 'Off' }
        CPUs = $info.processors
        Hardware = $hw
        Frames = $steady.DisplayedPictures
        Presented = $watch[0].presents
        MaxPresentGapMs = $watch[0].maxPictureGapMs
        RendererDrops = $watch[0].DroppedFrames
        TransitionLoss = $phases[-1].LostPictures - $steady.LostPictures
        FirstPresentMs = $transitions.firstMs -join '/'
        TransitionGapsMs = $transitions.maxGap -join '/'
        TimingsMs = if ($StopDuringStall) { $events[-1].stopMs } elseif ($LongPause) { $events[-1].signalMs } elseif ($Hover) { $samples.elapsed -join '/' } else { ($events | Where-Object { $null -ne $_.settleMs }).settleMs -join '/' }
        ProgressMs = ($events | Where-Object { $null -ne $_.progressMs }).progressMs -join '/'
        Issues = ($problems | Sort-Object -Unique) -join ', '
    }
}
if ($failed) { throw "$failed WinUI playback runs require review." }
