[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$AppDirectory,
    [Parameter(Mandatory)][string]$FixtureDirectory,
    [Parameter(Mandatory)][string]$OutputDirectory,
    [ValidateSet('DesktopRoundTrip', 'DesktopLayout', 'OutputLoss', 'LineRecovery', 'PlayerLayout', 'PresenterTiming')][string]$Scenario = 'DesktopRoundTrip',
    [ValidateSet('software','hardware')][string]$Mode = 'software',
    [ValidateRange(1,15)][int]$Repeat = 1,
    [string]$Media
)

# Only use signed-out fixtures. This driver never changes the system audio endpoint.
$ErrorActionPreference = 'Stop'
. "$PSScriptRoot/Copy-WinUIFixture.ps1"
$app = (Resolve-Path -LiteralPath $AppDirectory).Path
$fixture = (Resolve-Path -LiteralPath $FixtureDirectory).Path
if (!(Test-Path -LiteralPath "$fixture/winui-qa.fixture" -PathType Leaf)) { throw 'Missing disposable fixture marker.' }
if (![Text.Encoding]::UTF8.GetString([IO.File]::ReadAllBytes("$app/TV.dll")).Contains('CheckDesktopLifecycleAsync')) {
    throw 'Build with -p:WinUIPlaybackQA=true before using the lifecycle runner.'
}
$loss = $Scenario -eq 'OutputLoss'
$recovery = $Scenario -eq 'LineRecovery'
$timing = $Scenario -eq 'PresenterTiming'
$playerLayout = $timing -or $Scenario -eq 'PlayerLayout'
if ($loss -or $recovery -or $playerLayout) {
    $mediaFile = Get-Item -LiteralPath $Media
    if ($mediaFile.PSIsContainer -or $mediaFile.Extension -ne '.mp4') { throw 'This scenario requires a test MP4.' }
}
for ($i = 1; $i -le $Repeat; $i++) {
    $root = (New-Item -ItemType Directory -Path (Join-Path $OutputDirectory "$Scenario-$Mode-$i")).FullName
    Copy-WinUIFixture -AppDirectory $app -Source $fixture -Destination $root
    $start = [Diagnostics.ProcessStartInfo]::new("$app/TV.exe")
    $start.WorkingDirectory = $app
    $start.UseShellExecute = $false
    $start.Environment['TV_DATA_ROOT'] = $root
    $start.Environment['TV_QA_SITE'] = if ($loss -or $recovery -or $playerLayout) { 'CloudFixture' } else { $Scenario }
    $start.Environment['TV_QA_EXPECT_UNAVAILABLE'] = if ($loss) { '1' } else { '0' }
    $start.Environment['TV_QA_MODE'] = $Mode
    $start.Environment['TV_QA_PCM'] = if ($recovery -or $playerLayout) { '1' } else { '0' }
    $start.Environment['TV_QA_LINE_RECOVERY'] = if ($recovery) { '1' } else { '0' }
    $start.Environment['TV_QA_PRESENTER_TIMING'] = if ($timing) { '1' } else { '0' }
    $start.Environment['TV_QA_PLAYER_LAYOUT'] = if ($playerLayout) { '1' } else { '0' }
    if ($loss -or $recovery -or $playerLayout) { $start.Environment['TV_QA_MEDIA'] = $mediaFile.FullName }
    $process = [Diagnostics.Process]::Start($start)
    try {
        if (!$process.WaitForExit(115000)) { throw "Window did not close, PID $($process.Id)." }
        if ($process.ExitCode -ne 0) { throw "TV.exe exited with code $($process.ExitCode)." }
    } finally { Close-WinUIFixtureProcess -Process $process -Root $root }
    $log = Get-Content -LiteralPath "$root/diagnostic.log" -Raw
    $events = @(Get-Content -LiteralPath "$root/window.jsonl" | ForEach-Object { $_ | ConvertFrom-Json })
    if (!$events[-1].completed -or $log -notmatch 'Shutdown completed' -or
        $log -match 'Shutdown watchdog|UnhandledException|原生调用未结束|跳过阻塞|未处理异常') {
        throw "Incomplete or faulty lifecycle. Inspect $root"
    }
    if ($loss) {
        $samples = @($events | Where-Object { $null -ne $_.fraction })
        $phases = @($events | Where-Object phase)
        if (!$events[-1].outputLoss -or $log -notmatch '音频端点不可用' -or $log -match '播放恢复:|QA native seek' -or
            ($phases.phase -join ',') -ne 'silent-start,silent-preview,silent-resume' -or
            $samples.Count -ne 9 -or ($samples.fingerprint | Sort-Object -Unique).Count -lt 2) {
            throw 'The unavailable endpoint case requires three video samples and nine previews.'
        }
        foreach ($sample in $samples) {
            if (!$sample.TestImageVisible -or !$sample.fingerprint -or !$sample.PixelWidth -or !$sample.PixelHeight -or
                [Math]::Abs($sample.stamp - $sample.target) -gt 2200 -or $sample.elapsed -gt 1000) {
                throw "Incorrect or slow preview at $($sample.fraction)"
            }
        }
        $previous = 0
        foreach ($snap in $phases) {
            if (!$snap.winui -or !$snap.IsPlaying -or $snap.DisplayedPictures -le $previous -or $snap.PlayedAudioBuffers -gt 0) {
                throw 'Expected progressing video without rendered audio'
            }
            $previous = $snap.DisplayedPictures
        }
        "PASS $Scenario $Mode $i (silent video only, max preview $(($samples.elapsed | Measure-Object -Maximum).Maximum) ms, exit 0)"
    } elseif ($playerLayout) {
        $phases = @($events | Where-Object phase)
        $frames = @($events | Where-Object PixelWidth)
        $expected = if ($timing) { 0 } else { 4 }
        $marks = @($events | Where-Object step)
        if (!$events[0].memory -or !$events[-1].playerLayout -or $frames.Count -ne $expected -or
            $marks.Count -lt 14 -or $events[-1].capture -eq $timing -or
            ($phases.phase -join ',') -ne 'window,full,compact,restored') { throw 'Missing player layout samples.' }
        $last = $pcm = 0
        foreach ($sample in $phases) {
            if (!$sample.winui -or !$sample.IsPlaying -or $sample.DisplayedPictures -le $last -or
                $sample.signalFrames -le $pcm -or $sample.AudioLateDrops -gt 0 -or $sample.LostAudioBuffers -gt 0) {
                throw "A/V did not progress cleanly in $($sample.phase)"
            }
            $last = $sample.DisplayedPictures
            $pcm = $sample.signalFrames
        }
        $settled = $marks[-1]
        if ($settled.step -ne 'settled' -or $settled.DisplayedPictures -le $last -or $settled.LostAudioBuffers -gt 0) {
            throw "Playback stalled after leaving compact overlay"
        }
        "PASS $Scenario $Mode $i (window, full screen, compact, restore and resume, $($settled.DisplayedPictures) displayed, $($settled.LostPictures) video drops, exit 0)"
    } elseif ($recovery) {
        $phases = @($events | Where-Object phase)
        $result = $events[-1]
        if (!$events[0].memory -or !$result.lineRecovery -or $result.GoneRequests -lt 1 -or $result.WrongRequests -ne 0 -or
            $result.line -ne '备用' -or $result.episode -ne '第2集' -or $log -notmatch 'HTTP 410，切换同一集' -or
            ($phases.phase -join ',') -ne 'recovered,continuing' -or $phases[0].TimeMs -lt 42000 -or $phases[0].TimeMs -gt 49000 -or
            $phases[0].elapsed -gt 8000 -or $log -match 'QA native seek gen=0 from=0' -or
            $phases[1].AudioLateDrops -gt 0 -or $phases[1].LostAudioBuffers -gt 0 -or
            $phases[0].DisplayedPictures -lt 1 -or $phases[1].DisplayedPictures -le $phases[0].DisplayedPictures -or
            $phases[0].signalFrames -lt 1 -or $phases[1].signalFrames -le $phases[0].signalFrames) {
            throw "Opening failure did not preserve line, episode, position or A/V progression. Inspect $root"
        }
        "PASS $Scenario $Mode $i (410, same episode, PCM and video, $($phases[0].elapsed) ms including 1.6s playback, exit 0)"
    } elseif ($Scenario -eq 'DesktopLayout') {
        $frames = @($events | Where-Object PixelWidth)
        $files = @(Get-ChildItem -LiteralPath $root -Filter '*.png' -File)
        if ($frames.Count -lt 32 -or !($events | Where-Object widgetCategory) -or !($events | Where-Object catalogDetail) -or !($frames.name -contains 'summer-chart') -or !($events | Where-Object widgetUi) -or @($events | Where-Object notice).Count -ne 3 -or !($frames.name -contains 'summer-detail') -or !($frames.name -contains 'night-detail') -or !($frames.name -contains 'fixture-following') -or !($frames.name -contains 'fixture-accounts') -or $files.Count -ne $frames.Count -or
            ($frames | Where-Object { $_.PixelWidth -lt 450 -or $_.PixelHeight -lt 300 })) {
            throw 'Incomplete XAML render set'
        }
        "PASS $Scenario $i ($($frames.Count) XAML renders, aligned actions and shared filters, exit 0)"
    } else {
        $visits = @($events | Where-Object tag)
        if (($visits.tag -join ',') -ne 'live,library,cloud,cast,widgets,search,settings,vod,library,cloud,widgets,vod') {
            throw 'Navigation sequence failed'
        }
        foreach ($visit in $visits) {
            if ($visit.page -ne $(if ($visit.tag -eq 'cloud') { 'CloudDrivePage' } else { "$($visit.tag)Page" })) {
                throw "Unexpected page $($visit.page)"
            }
        }
        "PASS $Scenario $i ($($visits.Count) page visits, exit 0)"
    }
}
