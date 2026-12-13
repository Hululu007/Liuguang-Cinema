[CmdletBinding()]
param([Parameter(Mandatory)][string[]]$Profile, [switch]$Hover)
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
    $expected = if ($Hover) { 'opening,steady,hovered' } else { 'opening,steady,forward,backward,paused,resumed' }
    if ($info.PlayerOnly -ne $false -or !$events[-1].completed -or $log -notmatch 'Shutdown completed' -or
        ($phases.phase -join ',') -ne $expected) {
        $problems += 'incomplete main window run'
    }
    $hw = $log -match 'using hw decoder module|Using D3D11VA .*for hardware decoding'
    if ($hw -eq $info.software -or $log -notmatch 'using video decoder module') { $problems += 'decoder' }
    $seeks = [regex]::Matches($log, 'QA native seek gen=(\d+)') | ForEach-Object { $_.Groups[1].Value }
    if ($Hover) {
        $samples = @($events | Where-Object { $null -ne $_.fraction })
        if ($samples.Count -ne 9 -or $seeks -or ($samples.fingerprint | Sort-Object -Unique).Count -lt 2) {
            $problems += 'missing or unchanged previews'
        }
        foreach ($sample in $samples) {
            if (!$sample.TestImageVisible -or !$sample.fingerprint -or !$sample.PixelWidth -or !$sample.PixelHeight -or
                [Math]::Abs($sample.stamp - $sample.target) -gt 2200) { $problems += 'incorrect image' }
            if ($sample.elapsed -gt 1000) { $problems += 'preview latency' }
        }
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
        if ($snap.AudioTrack -lt 0 -or $snap.PlayedAudioBuffers -le $previous.PlayedAudioBuffers -or
            $snap.DisplayedPictures -le $previous.DisplayedPictures) { $problems += 'output stalled' }
        $previous = $snap
    }
    $steady = $phases | Where-Object phase -eq steady
    if ($steady.LostPictures -gt 0) { $problems += 'initial video drops' }
    if ($problems.Count) { $failed++ }
    [pscustomobject]@{
        Site = $info.key
        CPUs = $info.processors
        Hardware = $hw
        Frames = $steady.DisplayedPictures
        TransitionLoss = $phases[-1].LostPictures - $steady.LostPictures
        TimingsMs = if ($Hover) { $samples.elapsed -join '/' } else { ($events | Where-Object target).settleMs -join '/' }
        Issues = ($problems | Sort-Object -Unique) -join ', '
    }
}
if ($failed) { throw "$failed WinUI playback runs require review." }
