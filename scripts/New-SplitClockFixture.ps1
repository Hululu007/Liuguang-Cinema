#requires -Version 7.2
[CmdletBinding()]
param(
    [string]$OutputDirectory = (Join-Path (Split-Path -Parent $PSScriptRoot) '.tools/fixtures/split-clock'),
    [string]$FFmpeg
)
$ErrorActionPreference = 'Stop'
# Synthetic animated colour chart, three independent stereo AAC clocks. No network input.
if (!$FFmpeg) {
    . "$PSScriptRoot/Use-Workspace.ps1"
    $FFmpeg = $env:TV_FFMPEG
}
if (!$FFmpeg) { throw 'A local FFmpeg encoder is required.' }
$FFmpeg = (Get-Command $FFmpeg -CommandType Application -ErrorAction Stop | Select-Object -First 1).Source
$dir = [IO.Path]::GetFullPath($OutputDirectory)
[IO.Directory]::CreateDirectory($dir) | Out-Null
$mov = '+dash+global_sidx+frag_keyframe+empty_moov+default_base_moof'
$outputs = @('video.mp4','a64.m4a','a128.m4a','a192.m4a')
$record = Join-Path $dir '.split-clock.sha256'
function Get-ClockFingerprint {
    foreach ($item in @($PSCommandPath,$FFmpeg) + @($outputs | ForEach-Object {Join-Path $dir $_})) {
        $entry = Get-Item -LiteralPath $item -Force -ErrorAction Stop
        if ($entry.PSIsContainer -or $entry.LinkType -or $entry.Length -le 0) { throw 'Unexpected clock input or output.' }
        (Get-FileHash -Algorithm SHA256 -LiteralPath $entry.FullName).Hash
    }
}
if ((Get-Item -LiteralPath $dir).LinkType) {throw 'Expected a local fixture directory.'}
if (Test-Path -LiteralPath $record) {
    if ((Get-Item -LiteralPath $record -Force).LinkType -or
        [IO.File]::ReadAllText($record) -cne ((Get-ClockFingerprint) -join "`n")) {
        throw 'Clock inputs or content changed. Choose an empty output directory to regenerate.'
    }
    Write-Output "Reusing verified clock fixture $dir"
    return
}
foreach ($name in $outputs) {
    if (Test-Path -LiteralPath (Join-Path $dir $name)) { throw "Choose an empty output directory. $name already exists." }
}
& $FFmpeg -nostdin -v warning -n -f lavfi -i 'testsrc2=size=2560x1440:rate=60:duration=128' -filter_threads 1 -c:v libx264 -preset ultrafast -profile:v high -b:v 26M -maxrate 35M -bufsize 48M -pix_fmt yuv420p -g 120 -keyint_min 120 -sc_threshold 0 -bf 2 -threads 4 -movflags $mov (Join-Path $dir 'video.mp4')
if ($LASTEXITCODE -ne 0) { throw 'FFmpeg video failed.' }
foreach ($rate in 64,128,192) {
    & $FFmpeg -nostdin -v warning -n -f lavfi -i 'sine=frequency=375:sample_rate=48000:duration=128' -ac 2 -c:a aac -b:a "${rate}k" -movflags $mov -frag_duration 2000000 -threads 1 (Join-Path $dir "a$rate.m4a")
    if ($LASTEXITCODE -ne 0) { throw "FFmpeg audio failed at $rate kbps." }
}
$hashes = (Get-ClockFingerprint) -join "`n"
$stream = [IO.File]::Open($record,[IO.FileMode]::CreateNew,[IO.FileAccess]::Write)
try { $stream.Write([Text.Encoding]::ASCII.GetBytes($hashes)) } finally { $stream.Dispose() }
Write-Output "Ready. Run node scripts/av-clock-fixture.mjs `"$dir`""
