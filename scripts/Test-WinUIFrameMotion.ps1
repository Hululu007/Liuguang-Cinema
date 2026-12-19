#requires -Version 7.2
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$AppDirectory,
    [Parameter(Mandatory)][string]$Report,
    [ValidateRange(15,180)][int]$Duration = 40
)
# Synthetic moving chart only. Use PW_RENDERFULLCONTENT on the marked QA
# window. Do not read the screen or retain any pixels outside the process.
$ErrorActionPreference = 'Stop'
$app = (Resolve-Path -LiteralPath $AppDirectory).Path
$exe = Join-Path $app 'TV.exe'
if (![Text.Encoding]::UTF8.GetString([IO.File]::ReadAllBytes((Join-Path $app 'TV.dll'))).Contains('ExerciseWindowPlaybackAsync')) {
    throw 'The capture target must be the isolated WinUI playback QA build.'
}
Add-Type -AssemblyName System.Drawing
Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;
public static class WindowMotion {
    [DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr hwnd, out Bounds bounds);
    [DllImport("user32.dll")] public static extern bool PrintWindow(IntPtr hwnd, IntPtr hdc, uint flags);
    [DllImport("user32.dll")] public static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint process);
    public struct Bounds { public int Left, Top, Right, Bottom; }
    public static int CountChanged(byte[] a, byte[] b) {
        int result=0;
        for(int i=0;i<a.Length;i+=8) {
            if(Math.Abs((int)a[i]-b[i])+Math.Abs((int)a[i+1]-b[i+1])+Math.Abs((int)a[i+2]-b[i+2]) >= 42)
                result++;
        }
        return result;
    }
}
'@
$watch=[Diagnostics.Stopwatch]::StartNew()
do {
    $match=@(Get-Process -Name TV -ErrorAction SilentlyContinue | Where-Object { $_.Path -eq $exe -and $_.MainWindowHandle -ne 0 })
    if ($match.Count -eq 1) { break }
    if ($match.Count -gt 1 -or $watch.Elapsed.TotalSeconds -gt 32) { throw 'Expect one active QA window.' }
    Start-Sleep -Milliseconds 120
} while ($true)
$p=$match[0]
$window=$p.MainWindowHandle
$bounds=New-Object WindowMotion+Bounds
$rows=[Collections.Generic.List[object]]::new()
$bitmap=$null
$graphics=$null
$prev=$null
$watch.Restart()
try {
    while (!$p.HasExited -and $watch.Elapsed.TotalSeconds -lt $Duration) {
        $owner=0u
        [void][WindowMotion]::GetWindowThreadProcessId($window,[ref]$owner)
        if ($owner -ne $p.Id -or ![WindowMotion]::GetWindowRect($window,[ref]$bounds)) { break }
        $width=$bounds.Right-$bounds.Left
        $height=$bounds.Bottom-$bounds.Top
        if ($width -lt 400 -or $height -lt 260) { Start-Sleep -Milliseconds 120; continue }
        if ($null -eq $bitmap -or $bitmap.Width -ne $width -or $bitmap.Height -ne $height) {
            if ($graphics) { $graphics.Dispose();$bitmap.Dispose() }
            $bitmap=[Drawing.Bitmap]::new($width,$height,[Drawing.Imaging.PixelFormat]::Format32bppArgb)
            $graphics=[Drawing.Graphics]::FromImage($bitmap)
            $area=[Drawing.Rectangle]::new([int]($width*.045),[int]($height*.12),[int]($width*.91),[int]($height*.76))
            $prev=$null
        }
        $at=$watch.ElapsedMilliseconds
        $dc=$graphics.GetHdc()
        try { $ok=[WindowMotion]::PrintWindow($window,$dc,2) }
        finally { $graphics.ReleaseHdc($dc) }
        if (!$ok) { throw 'The test window does not support PrintWindow.' }
        $data=$bitmap.LockBits($area,[Drawing.Imaging.ImageLockMode]::ReadOnly,$bitmap.PixelFormat)
        try {
            $w=$area.Width*4
            if ($null -eq $prev) {
                $prev=[byte[]]::new($w*[int][Math]::Ceiling($area.Height/6.0))
                $cur=[byte[]]::new($prev.Length)
            }
            for($y=0;$y -lt $area.Height;$y+=6) {
                [Runtime.InteropServices.Marshal]::Copy([IntPtr]::Add($data.Scan0,$y*$data.Stride),$cur,[int]($y/6)*$w,$w)
            }
            $count=[WindowMotion]::CountChanged($prev,$cur)
            $swap=$prev;$prev=$cur;$cur=$swap
        } finally { $bitmap.UnlockBits($data) }
        $rows.Add([pscustomobject]@{ms=$at;changed=$count;costMs=$watch.ElapsedMilliseconds-$at})
        Start-Sleep -Milliseconds 175
    }
} finally {
    if ($graphics) { $graphics.Dispose(); $bitmap.Dispose() }
}
$rows|Export-Csv -LiteralPath $Report
$changes=@($rows|Where-Object { $_.ms -gt 8000 -and $_.changed -gt 25 })
if ($changes.Count -lt 10) { throw 'No usable chart signal captured. Do not infer display progress from this run.' }
$gaps=for($i=1;$i -lt $changes.Count;$i++){
    [pscustomobject]@{ start=$changes[$i-1].ms; gap=$changes[$i].ms-$changes[$i-1].ms }
}
$gaps|Sort-Object gap -Descending|Select-Object -First 5|Format-Table
