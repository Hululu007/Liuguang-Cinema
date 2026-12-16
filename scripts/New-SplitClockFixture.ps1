[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$OutputDirectory,
    [string]$FFmpeg = 'ffmpeg'
)
$ErrorActionPreference = 'Stop'
# Synthetic animated colour chart, three independent stereo AAC clocks. No network input.
$dir = [IO.Path]::GetFullPath($OutputDirectory)
[IO.Directory]::CreateDirectory($dir) | Out-Null
$mov = '+dash+global_sidx+frag_keyframe+empty_moov+default_base_moof'
foreach ($name in 'video.mp4','a64.m4a','a128.m4a','a192.m4a') {
    if (Test-Path -LiteralPath (Join-Path $dir $name)) { throw "Choose an empty output directory. $name already exists." }
}
& $FFmpeg -nostdin -v warning -n -f lavfi -i 'testsrc2=size=2560x1440:rate=60:duration=128' -filter_threads 1 -c:v libx264 -preset ultrafast -profile:v high -b:v 26M -maxrate 35M -bufsize 48M -pix_fmt yuv420p -g 120 -keyint_min 120 -sc_threshold 0 -bf 2 -threads 4 -movflags $mov (Join-Path $dir 'video.mp4')
if ($LASTEXITCODE -ne 0) { throw 'FFmpeg video failed.' }
foreach ($rate in 64,128,192) {
    & $FFmpeg -nostdin -v warning -n -f lavfi -i 'sine=frequency=375:sample_rate=48000:duration=128' -ac 2 -c:a aac -b:a "${rate}k" -movflags $mov -frag_duration 2000000 -threads 1 (Join-Path $dir "a$rate.m4a")
    if ($LASTEXITCODE -ne 0) { throw "FFmpeg audio failed at $rate kbps." }
}
Write-Output "Ready. Run node scripts/av-clock-fixture.mjs `"$dir`""
