[CmdletBinding()]
param(
    [Parameter(Mandatory)] [string]$AppDirectory,
    [string]$OutputDirectory = 'artifacts/qa-local-relaunch'
)

$ErrorActionPreference = 'Stop'
$exe = (Get-Item -LiteralPath (Join-Path $AppDirectory 'TV.exe')).FullName
$output = (New-Item -ItemType Directory -Force -Path $OutputDirectory).FullName
$profile = (New-Item -ItemType Directory -Path (Join-Path $output ([guid]::NewGuid().ToString('N')))).FullName
$log = Join-Path $profile 'diagnostic.log'
$sample = Join-Path $profile '本地 播放回归.avi'

# Generate a small uncompressed RGB video so the test exercises the native video surface.
$frames = 60
$size = 32
$pixels = [byte[]]::new($size * $size * 3)
$writer = [IO.BinaryWriter]::new([IO.File]::Create($sample))
function Write-FourCC([string]$Value) { $writer.Write([Text.Encoding]::ASCII.GetBytes($Value)) }
function Write-VideoChunk([string]$Name, [scriptblock]$Content) {
    Write-FourCC $Name
    $lengthPosition = $writer.BaseStream.Position
    $writer.Write([int]0)
    & $Content
    $end = $writer.BaseStream.Position
    $length = [int]($end - $lengthPosition - 4)
    $writer.BaseStream.Position = $lengthPosition
    $writer.Write($length)
    $writer.BaseStream.Position = $end
    if ($length % 2) { $writer.Write([byte]0) }
}
function Write-Integers([int[]]$Values) { foreach ($value in $Values) { $writer.Write($value) } }
try {
    Write-VideoChunk 'RIFF' {
        Write-FourCC 'AVI '
        Write-VideoChunk 'LIST' {
            Write-FourCC 'hdrl'
            Write-VideoChunk 'avih' { Write-Integers @(200000, ($pixels.Length * 5), 0, 0, $frames, 0, 1, $pixels.Length, $size, $size, 0, 0, 0, 0) }
            Write-VideoChunk 'LIST' {
                Write-FourCC 'strl'
                Write-VideoChunk 'strh' {
                    Write-FourCC 'vids'
                    Write-FourCC 'DIB '
                    Write-Integers @(0, 0, 0, 1, 5, 0, $frames, $pixels.Length, -1, 0)
                    foreach ($coordinate in 0, 0, $size, $size) { $writer.Write([int16]$coordinate) }
                }
                Write-VideoChunk 'strf' {
                    Write-Integers @(40, $size, $size)
                    $writer.Write([int16]1)
                    $writer.Write([int16]24)
                    Write-Integers @(0, $pixels.Length, 0, 0, 0, 0)
                }
            }
        }
        Write-VideoChunk 'LIST' {
            Write-FourCC 'movi'
            for ($frame = 0; $frame -lt $frames; $frame++) {
                [Array]::Fill[byte]($pixels, [byte]($frame * 4))
                Write-VideoChunk '00db' { $writer.Write($pixels) }
            }
        }
    }
}
finally { $writer.Dispose() }

function Start-TestApp([string]$MediaPath) {
    $launch = [Diagnostics.ProcessStartInfo]::new($exe)
    $launch.WorkingDirectory = Split-Path -Parent $exe
    $launch.Environment['TV_DATA_ROOT'] = $profile
    if ($MediaPath) { $launch.ArgumentList.Add($MediaPath) }
    [Diagnostics.Process]::Start($launch)
}
function Wait-ForLog([Diagnostics.Process]$Process, [string]$Expected) {
    $deadline = [DateTime]::UtcNow.AddSeconds(30)
    do {
        if ($Process.HasExited) { throw "TV exited before recording `"$Expected`" (exit code $($Process.ExitCode))." }
        if ((Test-Path -LiteralPath $log) -and ((Get-Content -LiteralPath $log -Raw) -like "*$Expected*")) { return }
        Start-Sleep -Milliseconds 150
    } while ([DateTime]::UtcNow -lt $deadline)
    throw "TV did not record `"$Expected`". See $log"
}

function Close-AppMainWindow([Diagnostics.Process]$Process) {
    if (-not ('TV.TestRelaunch.Win32WindowHelper' -as [type])) {
        Add-Type -TypeDefinition @"
using System;
using System.Runtime.InteropServices;
using System.Text;
namespace TV.TestRelaunch {
    public static class Win32WindowHelper {
        private delegate bool EnumWindowsProc(IntPtr hwnd, IntPtr lParam);
        [DllImport("user32.dll")] private static extern bool EnumWindows(EnumWindowsProc callback, IntPtr lParam);
        [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint pid);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetClassName(IntPtr hwnd, StringBuilder sb, int maxCount);
        [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr hwnd);
        [DllImport("user32.dll")] private static extern bool PostMessage(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);

        public static bool CloseWinUiMainWindow(uint targetPid) {
            IntPtr found = IntPtr.Zero;
            EnumWindows((hwnd, _) => {
                GetWindowThreadProcessId(hwnd, out var pid);
                if (pid == targetPid && IsWindowVisible(hwnd)) {
                    var cls = new StringBuilder(128);
                    GetClassName(hwnd, cls, cls.Capacity);
                    if (cls.ToString() == "WinUIDesktopWin32WindowClass") {
                        found = hwnd;
                        return false;
                    }
                }
                return true;
            }, IntPtr.Zero);
            return found != IntPtr.Zero && PostMessage(found, 0x0010, IntPtr.Zero, IntPtr.Zero);
        }
    }
}
"@
    }
    if ([TV.TestRelaunch.Win32WindowHelper]::CloseWinUiMainWindow([uint32]$Process.Id)) { return $true }
    return $Process.CloseMainWindow()
}

$player = $main = $redirected = $null
try {
    $player = Start-TestApp $sample
    Wait-ForLog $player 'VideoView output attached'
    Wait-ForLog $player 'KeepAwake acquired'
    if (-not (Close-AppMainWindow $player)) { throw 'The local player did not accept the window close request.' }
    if (-not $player.WaitForExit(15000) -or $player.ExitCode -ne 0) { throw "The closed local player did not exit cleanly. See $log" }
    if ((Get-Content -LiteralPath $log -Raw) -notlike '*Activation key released*') {
        throw 'The local player exited without unregistering its activation key.'
    }

    $main = Start-TestApp
    Wait-ForLog $main 'NavigateCore tag=vod prev='
    $redirected = Start-TestApp $sample
    Wait-ForLog $main 'NavigateCore tag=player prev=vod'
    if (-not $redirected.WaitForExit(10000) -or $redirected.ExitCode -ne 0) {
        throw 'The redirected file launch did not return cleanly.'
    }
    Write-Output 'PASS Closed local video playback releases the profile, restarts the main window and accepts another file launch.'
}
catch {
    if (Test-Path -LiteralPath $log) { Get-Content -LiteralPath $log -Tail 30 }
    throw
}
finally {
    foreach ($process in $redirected, $main, $player) {
        if ($null -eq $process) { continue }
        try { if (-not $process.HasExited) { $process.Kill(); $null = $process.WaitForExit(5000) } }
        finally { $process.Dispose() }
    }
}
