[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$AppDirectory,
    [Parameter(Mandatory)][string]$FixtureDirectory,
    [Parameter(Mandatory)][string]$OutputDirectory,
    [ValidateSet('DesktopRoundTrip', 'RepositorySync', 'CoverLoading', 'CoverReuse', 'SeedVerification', 'SportsSchedule', 'RenderedCatalog', 'DesktopLayout', 'OutputLoss', 'LineRecovery', 'PlayerLayout', 'SeparatePlayback', 'PairedCast', 'AndroidCast', 'CastReception', 'PresenterTiming')][string]$Scenario = 'DesktopRoundTrip',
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
$androidCast = $Scenario -eq 'AndroidCast'
$pairedCast = $androidCast -or $Scenario -eq 'PairedCast'
$reception = $Scenario -eq 'CastReception'
$separate = $Scenario -eq 'SeparatePlayback'
$playerLayout = $timing -or $Scenario -eq 'PlayerLayout' -or $separate
if ($loss -or $recovery -or $playerLayout -or $pairedCast -or $reception) {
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
    $start.Environment['TV_QA_SITE'] = if ($loss -or $recovery -or $playerLayout -or $pairedCast -or $reception) { 'CloudFixture' } else { $Scenario }
    $start.Environment['TV_QA_EXPECT_UNAVAILABLE'] = if ($loss) { '1' } else { '0' }
    $start.Environment['TV_QA_MODE'] = $Mode
    $start.Environment['TV_QA_PCM'] = if ($loss) { '0' } else { '1' }
    $start.Environment['TV_QA_LINE_RECOVERY'] = if ($recovery) { '1' } else { '0' }
    $start.Environment['TV_QA_PRESENTER_TIMING'] = if ($timing) { '1' } else { '0' }
    $start.Environment['TV_QA_RECEPTION'] = if ($reception) { '1' } else { '0' }
    $start.Environment['TV_QA_ANDROID_CAST'] = if ($androidCast) { '1' } else { '0' }
    $start.Environment['TV_QA_PAIRED_CAST'] = if ($pairedCast) { '1' } else { '0' }
    $start.Environment['TV_QA_SEPARATE'] = if ($separate) { '1' } else { '0' }
    $start.Environment['TV_QA_PLAYER_LAYOUT'] = if ($playerLayout -and !$separate) { '1' } else { '0' }
    if ($loss -or $recovery -or $playerLayout -or $pairedCast -or $reception) { $start.Environment['TV_QA_MEDIA'] = $mediaFile.FullName }
    $process = [Diagnostics.Process]::Start($start)
    try {
        $timeout = if ($Scenario -eq 'DesktopLayout' -and $env:TV_QA_BOARD_EDIT -eq '1') { 220000 } else { 115000 }
        if (!$process.WaitForExit($timeout)) { throw "Window did not close, PID $($process.Id)." }
        if ($process.ExitCode -ne 0) { throw "TV.exe exited with code $($process.ExitCode)." }
    } finally { Close-WinUIFixtureProcess -Process $process -Root $root }
    $log = Get-Content -LiteralPath "$root/diagnostic.log" -Raw
    $events = @(Get-Content -LiteralPath "$root/window.jsonl" | ForEach-Object { $_ | ConvertFrom-Json })
    if (!$events[-1].completed -or $log -notmatch 'Shutdown completed' -or
        $log -match 'Shutdown watchdog|UnhandledException|原生调用未结束|跳过阻塞|未处理异常') {
        # Keep only the stage and source line when the caller disposes of
        # its test directory. Stack traces can contain local paths.
        $phase = @($events | Where-Object { $_.playbackVisit -or $_.phase } | Select-Object -Last 1)
        $stage = if ($phase.Count) { [string]$phase[0].playbackVisit + [string]$phase[0].phase } else { 'initialization' }
        if ($stage -notmatch '^[a-zA-Z0-9_-]{1,48}$') { $stage = 'other' }
        $kind = [regex]::Match([string]$events[-1].error,'^[A-Za-z0-9_.]{1,80}$').Value
        $sourceLine = [regex]::Match([string]$events[-1].location,'\d+\s*$').Value.Trim()
        $shutdown = $log -match 'Shutdown completed'
        throw "Incomplete lifecycle ($Scenario/$Mode run=$i stage=$stage type=$kind line=$sourceLine shutdown=$shutdown)"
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
    } elseif ($reception) {
        $accepted = @($events | Where-Object { $_.receiver })
        if (!$events[0].memory -or !$events[-1].reception -or !$events[-1].clean -or
            ($accepted.receiver -join ',') -ne 'music,video,music,video' -or
            ($accepted | Where-Object { $_.chunks -lt 1 -or !$_.previousReleased -or ($_.receiver -eq 'video' -and (!$_.retired -or $_.presents -lt 8)) })) {
            throw "Incomplete cast page check. Inspect $root"
        }
        "PASS $Scenario $Mode $i (receiver page, QR, decline, accept, pause, seek, resume, stop, 4 items, clean shutdown)"
    } elseif ($androidCast) {
        if (!$events[0].memory -or !$events[-1].pairedCast -or (Test-Path -LiteralPath "$root/pair.cast") -or
            (($events | Where-Object { $_.androidCast }).androidCast -join ',') -ne 'joined,remote-seek,changed,returned') {
            throw 'Expected Android handoff, seek, episode change and a paused desktop return'
        }
        "PASS $Scenario $Mode $i (native Android, pause, resume, seek, change, takeback)"
    } elseif ($pairedCast) {
        $pair = @($events | Where-Object { $_.pairing })
        $routes = @($events | Where-Object { $_.switchOutput })
        $screens = @(Get-ChildItem -LiteralPath $root -Filter 'paired-*.png' -File | Where-Object Length -GT 1024)
        if (!$events[0].memory -or !$events[-1].pairedCast -or ($pair.pairing -join ',') -ne 'renewed,started,returned,incoming-unshared,incoming' -or
            $pair[3].IsCasting -ne $false -or $pair[3].CanCastToDevice -ne $false -or !$pair[3].IsMuted -or
            !$pair[-1].released -or !$pair[-1].IsMuted -or $screens.Count -ne 8 -or
            ($routes.switchOutput -join ',') -ne 'native,custom,music,custom,native,custom' -or
            ($routes | Where-Object { $_.switchOutput -ne 'music' -and $_.frames -lt 8 }) -or
            !($events | Where-Object { $_.receivedVideo -gt 0 -and $_.CurrentVideoWidth -gt 0 }) -or
            !($events | Where-Object { $_.sentMusic -ge 15900 -and $_.IsMuted }) -or
            !($events | Where-Object { $_.reconnect -and !$_.IsPlaying })) {
            throw "Incomplete browser cast check. Inspect $root"
        }
        "PASS $Scenario $Mode $i (loopback, QR renewal, video handoff $($pair[1].elapsed) ms, reconnected, paused return, incoming isolated, WAV and MP4 both directions, muted browser, six output switches, exit 0)"
    } elseif ($separate) {
        $visits=@($events | Where-Object playbackVisit)
        if (!$events[0].memory -or !$events[-1].separatePlayback -or ($visits.playbackVisit -join ',') -ne 'open,navigate,reopen,embedded' -or
            ($visits | Where-Object { $_.DisplayedPictures -lt 1 -or $_.pcm -lt 1 })) { throw "Incomplete separate player lifecycle" }
        "PASS $Scenario $i (separate, navigation, full screen, compact, close, reopen, embedded playback and clean exit)"
    } elseif ($playerLayout) {
        $phases = @($events | Where-Object phase)
        $frames = @($events | Where-Object PixelWidth)
        $expected = if ($timing) { 0 } else { 4 }
        if (!$timing) {
            $decoder = @($events | Where-Object decoderCheck)
            $menus = @($events | Where-Object RendererName)
            $hardware = $Mode -eq 'hardware'
            if (($decoder.decoderCheck -join ',') -ne 'before,paused,playing' -or $menus.Count -ne 2 -or
                $menus[0].IsChecked -ne $hardware -or $menus[1].IsChecked -eq $hardware -or
                $decoder[1].IsPlaying -or !$decoder[2].IsPlaying -or
                $decoder[1].HardwareDecoding -eq $hardware -or $decoder[2].HardwareDecoding -ne $hardware -or
                $decoder[1].MediaGeneration -ne ($decoder[0].MediaGeneration + 1) -or
                $decoder[2].MediaGeneration -ne ($decoder[1].MediaGeneration + 1) -or
                [Math]::Abs($decoder[1].TimeMs - $decoder[0].TimeMs) -gt 1300 -or
                $decoder[2].TimeMs -le ($decoder[1].TimeMs + 1000) -or
                @($decoder | Where-Object { [Math]::Abs($_.Rate - 1.5) -gt .01 -or $_.AudioTrack -ne $decoder[0].AudioTrack -or
                    $_.SubtitleTrack -ne $decoder[0].SubtitleTrack }).Count) { throw 'Decoder menu did not preserve the playback session.' }
            $levels = @($events | Where-Object { $null -ne $_.volumeLevel })
            if ($levels.Count -ne 18 -or @($levels | Where-Object { $_.Text -ne "$($_.volumeLevel)%" -or
                $_.count -lt 7 -or [Math]::Abs($_.shift) -gt 1 }).Count -ne 0) { throw 'Missing hover or volume readbacks.' }
        }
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
    } elseif ($Scenario -eq 'RenderedCatalog') {
        $feeds = @($events | Where-Object entries)
        if ($feeds.Count -ne 2 -or ($feeds | Where-Object { $_.counts.Count -lt 2 -or $_.entries -lt 2 })) {
            throw 'Missing visible titles, categories or detail links.'
        }
        "PASS $Scenario $i (two public feeds, $($feeds.entries -join '/') recommendations, $($feeds.covers -join '/') covers, exit 0)"
    } elseif ($Scenario -eq 'SportsSchedule') {
        if (!$events[-1].entries -or !$events[-1].categories) { throw 'No visible fixtures in rendered sports page' }
        "PASS $Scenario $i ($($events[-1].entries) matches, $($events[-1].categories) categories, exit 0)"
    } elseif ($Scenario -eq 'SeedVerification') {
        if (!$events[-1].blocked -or !$events[-1].crossOriginRejected -or $events[-1].distinct -ne 2) { throw 'Seed browser guard failed.' }
        "PASS $Scenario $i (challenge, cross-origin, duplicate links, dynamic catalog, exit 0)"
    } elseif ($Scenario -eq 'CoverReuse') {
        $grid = $events | Where-Object images | Select-Object -First 1
        if (!$events[-1].coverReuse -or !$events[0].diskRepair -or !$events[0].concurrency -or
            !$events[0].retry -or $grid.images -ne 16 -or $grid.requests -ne 8) { throw 'Incomplete cover checks' }
        "PASS $Scenario $i ($($grid.images) images, $($grid.requests) requests, first $($grid.firstMs) ms, last $($grid.lastMs) ms, warm $($grid.warmMs) ms)"
    } elseif ($Scenario -eq 'CoverLoading') {
        if (!$events[-1].covers) { throw 'No live cover decoded.' }
        "PASS $Scenario $i ($($events[-1].covers) decoded covers, exit 0)"
    } elseif ($Scenario -eq 'RepositorySync') {
        if (!$events[-1].revised -or !$events[-1].removed -or $events[-1].visibleNotices -ne 3 -or !$events[-1].restored) { throw 'Repository refresh did not reach search and VOD' }
        "PASS $Scenario $i (same-key refresh, search, replacement, exit 0)"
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
        if (($visits.tag -join ',') -ne 'live,boards,library,cloud,cast,widgets,search,settings,vod,library,cloud,widgets,boards,vod') {
            throw 'Navigation sequence failed'
        }
        foreach ($visit in $visits) {
            if ($visit.page -ne $(if ($visit.tag -eq 'cloud') { 'CloudDrivePage' } elseif ($visit.tag -eq 'boards') { 'WidgetBoardPage' } else { "$($visit.tag)Page" })) {
                throw "Unexpected page $($visit.page)"
            }
        }
        "PASS $Scenario $i ($($visits.Count) page visits, exit 0)"
    }
}
