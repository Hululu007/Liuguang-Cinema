[CmdletBinding()]
param(
    [Parameter(Mandatory)] [string]$AppDirectory,
    [string]$OutputDirectory = 'artifacts/qa-page-smoke'
)

$ErrorActionPreference = 'Stop'
$exe = (Get-Item -LiteralPath (Join-Path $AppDirectory 'TV.exe')).FullName
$output = (New-Item -ItemType Directory -Force -Path $OutputDirectory).FullName
$profile = (New-Item -ItemType Directory -Path (Join-Path $output ([guid]::NewGuid().ToString('N')))).FullName
$log = Join-Path $profile 'diagnostic.log'
$lastError = Join-Path $profile 'last-error.log'

Add-Type -AssemblyName UIAutomationClient
Add-Type -AssemblyName UIAutomationTypes

if (-not ('TV.PageSmoke.Win32WindowHelper' -as [type])) {
    Add-Type -TypeDefinition @"
using System;
using System.Runtime.InteropServices;
using System.Text;
namespace TV.PageSmoke {
    public static class Win32WindowHelper {
        private delegate bool EnumWindowsProc(IntPtr hwnd, IntPtr lParam);
        [DllImport("user32.dll")] private static extern bool EnumWindows(EnumWindowsProc callback, IntPtr lParam);
        [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint pid);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetClassName(IntPtr hwnd, StringBuilder sb, int maxCount);
        [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr hwnd);
        [DllImport("user32.dll")] private static extern bool PostMessage(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);

        public static IntPtr FindWinUiMainWindow(uint targetPid) {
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
            return found;
        }

        public static bool CloseWinUiMainWindow(uint targetPid) {
            var hwnd = FindWinUiMainWindow(targetPid);
            return hwnd != IntPtr.Zero && PostMessage(hwnd, 0x0010, IntPtr.Zero, IntPtr.Zero);
        }
    }
}
"@
}

function Wait-ForLog([Diagnostics.Process]$Process, [string]$Expected, [int]$TimeoutSeconds = 30) {
    $deadline = [DateTime]::UtcNow.AddSeconds($TimeoutSeconds)
    do {
        if ($Process.HasExited) { throw "TV exited before recording `"$Expected`" (exit code $($Process.ExitCode))." }
        if ((Test-Path -LiteralPath $log) -and ((Get-Content -LiteralPath $log -Raw) -like "*$Expected*")) { return }
        Start-Sleep -Milliseconds 150
    } while ([DateTime]::UtcNow -lt $deadline)
    throw "TV did not record `"$Expected`" within ${TimeoutSeconds}s. See $log"
}

function Wait-ForMainWindow([Diagnostics.Process]$Process, [int]$TimeoutSeconds = 30) {
    $deadline = [DateTime]::UtcNow.AddSeconds($TimeoutSeconds)
    do {
        if ($Process.HasExited) { throw "TV exited before main window became visible (exit code $($Process.ExitCode))." }
        $hwnd = [TV.PageSmoke.Win32WindowHelper]::FindWinUiMainWindow([uint32]$Process.Id)
        if ($hwnd -ne [IntPtr]::Zero) {
            return [System.Windows.Automation.AutomationElement]::FromHandle($hwnd)
        }
        Start-Sleep -Milliseconds 150
    } while ([DateTime]::UtcNow -lt $deadline)
    throw "Main WinUI window did not appear within ${TimeoutSeconds}s."
}

function Find-UiaByName([System.Windows.Automation.AutomationElement]$Root, [string]$Name, [int]$TimeoutSeconds = 12) {
    $cond = [System.Windows.Automation.PropertyCondition]::new([System.Windows.Automation.AutomationElement]::NameProperty, $Name)
    $deadline = [DateTime]::UtcNow.AddSeconds($TimeoutSeconds)
    do {
        $found = $Root.FindFirst([System.Windows.Automation.TreeScope]::Descendants, $cond)
        if ($null -ne $found) { return $found }
        Start-Sleep -Milliseconds 150
    } while ([DateTime]::UtcNow -lt $deadline)
    throw "UIA element `"$Name`" was not found within ${TimeoutSeconds}s."
}

function Activate-UiaElement([System.Windows.Automation.AutomationElement]$Element, [string]$Label) {
    $invokePattern = $null
    if ($Element.TryGetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern, [ref]$invokePattern)) {
        ([System.Windows.Automation.InvokePattern]$invokePattern).Invoke()
        return
    }
    $selPattern = $null
    if ($Element.TryGetCurrentPattern([System.Windows.Automation.SelectionItemPattern]::Pattern, [ref]$selPattern)) {
        ([System.Windows.Automation.SelectionItemPattern]$selPattern).Select()
        return
    }
    throw "UIA element `"$Label`" supports neither InvokePattern nor SelectionItemPattern."
}

$launch = [Diagnostics.ProcessStartInfo]::new($exe)
$launch.WorkingDirectory = Split-Path -Parent $exe
$launch.Environment['TV_DATA_ROOT'] = $profile
$process = [Diagnostics.Process]::Start($launch)

try {
    Wait-ForLog $process 'NavigateCore tag=vod prev='
    $root = Wait-ForMainWindow $process
    $null = Find-UiaByName $root '导入仓库'
    $null = Find-UiaByName $root '播放本地视频'
    Write-Output 'PASS Empty-shell VOD page exposes repository import and local playback actions'

    foreach ($nav in @(
        @{ Name = '直播'; Tag = 'live' },
        @{ Name = '媒体库'; Tag = 'library' },
        @{ Name = '云盘'; Tag = 'cloud' },
        @{ Name = '投屏'; Tag = 'cast' },
        @{ Name = '组件'; Tag = 'widgets' },
        @{ Name = '设置'; Tag = 'settings' }
    )) {
        $el = Find-UiaByName $root $nav.Name
        Activate-UiaElement $el $nav.Name
        Wait-ForLog $process "NavigateCore tag=$($nav.Tag)"
        Start-Sleep -Milliseconds 250
        Write-Output "PASS Navigated to $($nav.Name) ($($nav.Tag))"
    }

    # Verify SettingsPage actually rendered in UIA and exercise key sections including Storage & Cleanup
    $null = Find-UiaByName $root '设置分区'
    $sourceSec = Find-UiaByName $root '片源'
    Activate-UiaElement $sourceSec '设置-片源'
    $null = Find-UiaByName $root '导入本地资源包'
    $null = Find-UiaByName $root '检查适配包更新'
    Write-Output 'PASS Settings section 片源 exposes pack import and independent update checks'
    $playbackSec = Find-UiaByName $root '播放'
    $storageSec = Find-UiaByName $root '存储'
    $aboutSec = Find-UiaByName $root '关于'

    Activate-UiaElement $playbackSec '设置-播放'
    Start-Sleep -Milliseconds 300
    Write-Output 'PASS Settings section 播放 rendered cleanly'

    Activate-UiaElement $storageSec '设置-存储'
    $null = Find-UiaByName $root '一键安全清理'
    $null = Find-UiaByName $root '清除视频缓存'
    $scanBtn = Find-UiaByName $root '扫描可清理项'
    Activate-UiaElement $scanBtn '扫描可清理项'
    $null = Find-UiaByName $root '仅选安全清理项' 15
    Write-Output 'PASS Settings section 存储 and CleanupCategories template rendered cleanly'

    Activate-UiaElement $aboutSec '设置-关于'
    $null = Find-UiaByName $root '检查更新'
    Write-Output 'PASS Settings section 关于 rendered cleanly'

    if (-not ([TV.PageSmoke.Win32WindowHelper]::CloseWinUiMainWindow([uint32]$process.Id))) {
        throw 'Main window did not accept WM_CLOSE.'
    }
    if (-not $process.WaitForExit(1500)) {
        # Default clean-profile WindowCloseBehavior.Ask opens a Flyout with 最小化到托盘 / 退出 / 取消
        $trayBtn = Find-UiaByName $root '最小化到托盘' 6
        $flyoutContainer = [System.Windows.Automation.TreeWalker]::ControlViewWalker.GetParent($trayBtn)
        $exitCond = [System.Windows.Automation.PropertyCondition]::new([System.Windows.Automation.AutomationElement]::NameProperty, '退出')
        $exitBtn = $flyoutContainer.FindFirst([System.Windows.Automation.TreeScope]::Descendants, $exitCond)
        if ($null -eq $exitBtn) { throw 'Close confirmation Flyout did not expose 退出 button.' }
        Activate-UiaElement $exitBtn '确认退出'
    }
    if (-not $process.WaitForExit(15000) -or $process.ExitCode -ne 0) {
        throw "TV did not exit cleanly after smoke test (exit code $($process.ExitCode))."
    }

    $logContent = Get-Content -LiteralPath $log -Raw
    if ($logContent -like '*页面导航失败*' -or $logContent -like '*XamlParseException*') {
        throw "Navigation or XAML parse error detected in diagnostic log: $log"
    }
    if (Test-Path -LiteralPath $lastError) {
        $errText = Get-Content -LiteralPath $lastError -Raw
        throw "Unhandled error log detected ($lastError): $errText"
    }

    Write-Output 'PASS Live WinUI 3 page navigation & SettingsPage smoke test succeeded cleanly.'
}
catch {
    if (Test-Path -LiteralPath $log) {
        Write-Output '--- diagnostic.log (tail) ---'
        Get-Content -LiteralPath $log -Tail 40
    }
    if (Test-Path -LiteralPath $lastError) {
        Write-Output '--- last-error.log ---'
        Get-Content -LiteralPath $lastError -Tail 40
    }
    throw
}
finally {
    if ($null -ne $process) {
        try { if (-not $process.HasExited) { $process.Kill(); $null = $process.WaitForExit(5000) } }
        finally { $process.Dispose() }
    }
    Remove-Item -LiteralPath $profile -Recurse -Force -ErrorAction SilentlyContinue
}
