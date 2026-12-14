<#
.SYNOPSIS
    Measures Inno Setup installer launch-to-wizard-window latency and enforces non-regression thresholds.
.DESCRIPTION
    Launches the target installer executable, polls Win32 top-level window visibility at 10ms intervals until
    the Setup Wizard window becomes visible, immediately sends WM_CLOSE (canceling without installing),
    and verifies the launch latency stays within the strict "instant open" budget. Reports OS/AV process
    creation and Inno Setup wizard initialization as separate intervals. Optionally asserts the fast-launch
    directives in both installer scripts. Process creation and return from Start-Process
    are distinct timestamps. Neither interval identifies a specific AV or OS cause.
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)]
    [string]$InstallerPath,
    [ValidateRange(1, 50)][int]$Runs = 3,
    [int]$MaxColdMs = 2500,
    [int]$MaxWarmMs = 1000,
    [switch]$AssertIssSettings
)

$ErrorActionPreference = "Stop"
$resolved = (Resolve-Path -LiteralPath $InstallerPath).Path

function Get-ProcessParentId {
    param([Parameter(Mandatory = $true)][int]$ProcessId)
    try {
        $owner = Get-Process -Id $ProcessId -ErrorAction Stop
        try {
            $parent = $owner.Parent
            if ($null -ne $parent) {
                try { return [int]$parent.Id } finally { $parent.Dispose() }
            }
        } finally { $owner.Dispose() }
        $processInfo = @(Get-CimInstance -ClassName Win32_Process -Filter "ProcessId=$ProcessId" `
                -Property ParentProcessId -OperationTimeoutSec 2 -ErrorAction Stop)
        if ($processInfo.Count -eq 0 -or $null -eq $processInfo[0].ParentProcessId) { return $null }
        return [int]$processInfo[0].ParentProcessId
    } catch {
        return $null
    }
}

if ($AssertIssSettings) {
    $root = Split-Path -Parent $PSScriptRoot
    $expectedSettings = @(
        @{ Key = "InternalCompressLevel"; Value = "none" }
        @{ Key = "SolidCompression"; Value = "no" }
        @{ Key = "Compression"; Value = "lzma2/fast" }
        @{ Key = "SetupLogging"; Value = "no" }
    )
    $issFiles = @(
        @{ Label = "installer/TV.iss"; Path = (Join-Path $root "installer/TV.iss") }
        @{ Label = "installer/TV-Update.iss"; Path = (Join-Path $root "installer/TV-Update.iss") }
    )
    foreach ($issFile in $issFiles) {
        if (-not (Test-Path -LiteralPath $issFile.Path -PathType Leaf)) {
            throw "Regression check failed: $($issFile.Label) was not found."
        }
        $iss = Get-Content -LiteralPath $issFile.Path -Raw
        foreach ($setting in $expectedSettings) {
            $pattern = '(?m)^[ \t]*' + [regex]::Escape($setting.Key) + '=' + [regex]::Escape($setting.Value) + '[ \t]*\r?$'
            if ($iss -notmatch $pattern) {
                throw "Regression check failed: $($issFile.Label) must keep $($setting.Key)=$($setting.Value) for instant launch."
            }
        }
        if ($iss -notmatch '(?m)^[ \t]*Source:.*catvod-engine\.jar.*\bnocompression\b') {
            throw "Regression check failed: $($issFile.Label) must keep nocompression for runtime\catvod-engine.jar."
        }
        if ($iss -notmatch '(?m)^[ \t]*Source:.*java[\\/]lib[\\/]modules.*\bnocompression\b') {
            throw "Regression check failed: $($issFile.Label) must keep nocompression for runtime\java\lib\modules."
        }
    }
    if ((Get-Content -LiteralPath (Join-Path $root "installer/TV.iss") -Raw) -match 'vc_redist\.x64\.exe') {
        throw "Regression check failed: installer/TV.iss must not re-embed vc_redist.x64.exe (use app-local CRT DLLs)."
    }
    Write-Host "ISS fast-launch guard: PASS (installer/TV.iss, installer/TV-Update.iss)" -ForegroundColor Green
}

if (-not ('TV.InstallerBench.Win32Probe' -as [type])) {
    Add-Type -TypeDefinition @"
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace TV.InstallerBench
{
    public static class Win32Probe
    {
        private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

        [DllImport("user32.dll")]
        private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);

        [DllImport("user32.dll")]
        private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

        [DllImport("user32.dll")]
        private static extern bool IsWindowVisible(IntPtr hWnd);

        [DllImport("user32.dll")]
        private static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern int GetClassName(IntPtr hWnd, System.Text.StringBuilder text, int max);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern IntPtr PostMessageW(IntPtr hWnd, uint Msg, IntPtr wParam, IntPtr lParam);

        [StructLayout(LayoutKind.Sequential)]
        private struct RECT { public int Left, Top, Right, Bottom; }

        private const uint WM_CLOSE = 0x0010;

        public static IntPtr FindNewVisibleSetupWindow(HashSet<IntPtr> baselineWindows, out int ownerPid)
        {
            IntPtr found = IntPtr.Zero;
            int foundPid = 0;
            EnumWindows((hWnd, _) =>
            {
                if (baselineWindows.Contains(hWnd) || !IsWindowVisible(hWnd)) return true;
                if (!GetWindowRect(hWnd, out var r)) return true;
                if ((r.Right - r.Left) < 200 || (r.Bottom - r.Top) < 120) return true;
                var windowClass = new System.Text.StringBuilder(128);
                GetClassName(hWnd, windowClass, windowClass.Capacity);
                if (windowClass.ToString() != "TWizardForm") return true;
                GetWindowThreadProcessId(hWnd, out var pid);
                try
                {
                    using var proc = Process.GetProcessById((int)pid);
                    var name = proc.ProcessName;
                    if (name.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase) ||
                        name.StartsWith("TV-Setup", StringComparison.OrdinalIgnoreCase))
                    {
                        found = hWnd;
                        foundPid = (int)pid;
                        return false;
                    }
                }
                catch { }
                return true;
            }, IntPtr.Zero);
            ownerPid = foundPid;
            return found;
        }

        public static HashSet<IntPtr> SnapshotVisibleWindows()
        {
            var set = new HashSet<IntPtr>();
            EnumWindows((hWnd, _) =>
            {
                if (IsWindowVisible(hWnd)) set.Add(hWnd);
                return true;
            }, IntPtr.Zero);
            return set;
        }

        public static void CloseWindow(IntPtr hWnd, int expectedPid)
        {
            if (GetWindowThreadProcessId(hWnd, out var pid) != 0 && pid == expectedPid)
                PostMessageW(hWnd, WM_CLOSE, IntPtr.Zero, IntPtr.Zero);
        }
    }
}
"@
}

$sizeMb = [math]::Round((Get-Item -LiteralPath $resolved).Length / 1MB, 2)
Write-Host "Benchmarking installer: $resolved ($sizeMb MB), runs=$Runs" -ForegroundColor Cyan

$samples = @()
for ($i = 1; $i -le $Runs; $i++) {
    $baseline = [TV.InstallerBench.Win32Probe]::SnapshotVisibleWindows()
    $startedUtc = [DateTime]::UtcNow
    $sw = [System.Diagnostics.Stopwatch]::StartNew()
    $proc = Start-Process -FilePath $resolved -ArgumentList "/NORESTART" -PassThru
    $spawnMs = [int]$sw.ElapsedMilliseconds
    # The loader can have a process record well before Start-Process returns.
    # The timings do not identify the cause of a slow launch.
    $createdMs = $null
    try {
        $createdMs = [int][Math]::Round(($proc.StartTime.ToUniversalTime() - $startedUtc).TotalMilliseconds)
    } catch { }
    $hwnd = [IntPtr]::Zero
    $ownerPid = 0
    $deadlineMs = 15000

    while ($sw.ElapsedMilliseconds -lt $deadlineMs) {
        $hwnd = [TV.InstallerBench.Win32Probe]::FindNewVisibleSetupWindow($baseline, [ref]$ownerPid)
        if ($hwnd -ne [IntPtr]::Zero) { break }
        if ($proc.HasExited) { break }
        Start-Sleep -Milliseconds 10
    }
    $sw.Stop()
    $elapsed = [int]$sw.ElapsedMilliseconds

    # The wizard may be owned by a temp child spawned by the setup loader.
    # Resolve the owner's parent before closing/killing anything. A child that
    # already exited is not evidence that the measured wizard never appeared.
    $ownerIsVerifiedChild = $false
    if (($hwnd -ne [IntPtr]::Zero) -and ($ownerPid -ne 0) -and ($ownerPid -ne $proc.Id)) {
        $ownerParentPid = Get-ProcessParentId -ProcessId $ownerPid
        if ($null -eq $ownerParentPid) {
            Write-Warning ("Run {0}: cannot verify the wizard owner {1}, leaving its window alone." -f $i, $ownerPid)
            $hwnd = [IntPtr]::Zero
            $ownerPid = 0
        } elseif ($ownerParentPid -ne $proc.Id) {
            Write-Warning ("Run {0}: ignoring wizard window owned by unrelated process {1} (parent {2})." -f $i, $ownerPid, $ownerParentPid)
            $hwnd = [IntPtr]::Zero
            $ownerPid = 0
        } else {
            $ownerIsVerifiedChild = $true
        }
    }

    # Cleanly terminate wizard & loader without installing.
    if ($hwnd -ne [IntPtr]::Zero) {
        [TV.InstallerBench.Win32Probe]::CloseWindow($hwnd, $ownerPid)
        Start-Sleep -Milliseconds 120
    }
    try { if (-not $proc.HasExited) { $proc.Kill($true) } } catch { }
    try { $proc.WaitForExit(2000) | Out-Null } catch { }
    if ($ownerIsVerifiedChild) {
        # The loader normally terminates its temp child, but cover the case
        # where the loader exited first and left the wizard process orphaned.
        try {
            $ownerProcess = Get-Process -Id $ownerPid -ErrorAction SilentlyContinue
            if ($null -ne $ownerProcess) {
                if (-not $ownerProcess.HasExited -and $ownerProcess.StartTime.ToUniversalTime() -ge $startedUtc -and
                    (Get-ProcessParentId -ProcessId $ownerPid) -eq $proc.Id) { $ownerProcess.Kill() }
                $ownerProcess.Dispose()
            }
        } catch { }
    }

    if ($hwnd -eq [IntPtr]::Zero) {
        $exitHint = ""
        try {
            if ($proc.HasExited) {
                $exitHint = " Installer exited with code $($proc.ExitCode) before showing a wizard."
            }
        } catch { }
        $proc.Dispose()
        throw "Installer wizard window did not appear within ${deadlineMs}ms on run $i.$exitHint"
    }
    $proc.Dispose()

    $processLaunchMs = $null
    if ($null -ne $createdMs) {
        $processLaunchMs = [Math]::Max(0, [Math]::Min($spawnMs, [int]$createdMs))
    }
    $afterReturnMs = [Math]::Max(0, $elapsed - $spawnMs)
    $creationToReturnMs = if ($null -ne $processLaunchMs) {
        [Math]::Max(0, $spawnMs - $processLaunchMs)
    } else { $null }

    $samples += [pscustomobject]@{
        TotalMs         = $elapsed
        ProcessLaunchMs = $processLaunchMs
        CreationToReturnMs = $creationToReturnMs
        AfterReturnMs   = $afterReturnMs
        SpawnReturnMs   = $spawnMs
    }
    if ($null -ne $processLaunchMs) {
        Write-Host ("  Run {0}: total {1} ms = creation {2} ms + creation to return {3} ms + return to visible wizard {4} ms (Start-Process returned at {5} ms)" -f $i, $elapsed, $processLaunchMs, $creationToReturnMs, $afterReturnMs, $spawnMs)
    } else {
        Write-Host ("  Run {0}: total {1} ms (process creation timestamp unavailable; Start-Process returned at {2} ms)" -f $i, $elapsed, $spawnMs)
    }
    Start-Sleep -Milliseconds 350
}

$cold = [int]$samples[0].TotalMs
$warmSamples = @($samples | Select-Object -Skip 1)
$warm = if ($warmSamples.Count -gt 0) { [int](($warmSamples | Measure-Object TotalMs -Maximum).Maximum) } else { $cold }
Write-Host ("Summary: cold={0} ms (limit {1} ms), slowest warm={2} ms (limit {3} ms)" -f $cold, $MaxColdMs, $warm, $MaxWarmMs) -ForegroundColor Cyan
$timedSamples = @($samples | Where-Object { $null -ne $_.ProcessLaunchMs })
if ($timedSamples.Count -gt 0) {
    $avgLaunch = [int][Math]::Round(($timedSamples | Measure-Object ProcessLaunchMs -Average).Average)
    $avgReturn = [int][Math]::Round(($timedSamples | Measure-Object CreationToReturnMs -Average).Average)
    $avgWizard = [int][Math]::Round(($timedSamples | Measure-Object AfterReturnMs -Average).Average)
    Write-Host ("Breakdown: avg creation={0} ms, creation to return={1} ms, return to visible wizard={2} ms ({3}/{4} measured)" -f $avgLaunch, $avgReturn, $avgWizard, $timedSamples.Count, $samples.Count)
}

if ($cold -gt $MaxColdMs) {
    throw "Installer cold launch regression: ${cold} ms > ${MaxColdMs} ms"
}
if ($warm -gt $MaxWarmMs) {
    throw "Installer warm launch regression: ${warm} ms > ${MaxWarmMs} ms"
}
Write-Host "Installer launch speed gate: PASS" -ForegroundColor Green
