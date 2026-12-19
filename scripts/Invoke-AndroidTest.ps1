#requires -Version 7.4
[CmdletBinding()]
param(
    [ValidateSet('phone','small','tablet','tv')][string]$Profile = 'phone',
    [ValidateSet('auto','swiftshader','host')][string]$Gpu = 'host',
    [ValidateRange(30,300)][int]$BootSeconds = 120,
    [ValidateSet("catalog","media")][string[]]$Fixtures = @(),
    [switch]$RequireNetwork,
    [switch]$SharedRadio,
    [scriptblock]$Test
)
$ErrorActionPreference = 'Stop'
. "$PSScriptRoot/Use-Workspace.ps1" -AndroidBuild
Import-Module "$PSScriptRoot/WorkspaceStorage.psm1" -Force
if (!$env:ANDROID_AVD_HOME -or !$env:ANDROID_HOME) { throw '请指定已有的 ANDROID_HOME 和 ANDROID_AVD_HOME。' }
$name = 'liuguang_' + $Profile.ToLowerInvariant()
$port = @{phone=5580; small=5582; tablet=5584; tv=5586}[$Profile]
$serial = "emulator-$port"
$exe = (Get-Item -LiteralPath "$env:ANDROID_HOME/emulator/emulator.exe").FullName
$adb = (Get-Item -LiteralPath "$env:ANDROID_HOME/platform-tools/adb.exe").FullName
$profileDir = [IO.Path]::GetFullPath((Join-Path $env:ANDROID_AVD_HOME "$name.avd"))
$record = Get-Content -LiteralPath (Join-Path $env:ANDROID_AVD_HOME "$name.ini")
$definition = Get-Content -LiteralPath (Join-Path $profileDir 'config.ini')
function Get-AvdValue([string[]]$Definition,[string]$Key) {
    $lines = @($Definition | Where-Object { $_ -match ('^\s*' + [regex]::Escape($Key) + '\s*=') })
    if ($lines.Count -ne 1) { throw "缺少或重复的模拟器设置 $Key" }
    $lines[0].Split('=',2)[1].Trim()
}
if ((Get-AvdValue $definition 'AvdId') -cne $name -or
    [IO.Path]::GetFullPath((Get-AvdValue $record 'path')) -ne $profileDir) {
    throw "模拟器注册路径不匹配，请先修正 $name.ini。"
}
$relative = Get-AvdValue $definition 'image.sysdir.1'
$image = [IO.Path]::GetFullPath($relative,$env:ANDROID_HOME)
$images = [IO.Path]::GetFullPath((Join-Path $env:ANDROID_HOME 'system-images')) + [IO.Path]::DirectorySeparatorChar
if (!$image.StartsWith($images,[StringComparison]::OrdinalIgnoreCase) -or !(Test-Path -LiteralPath "$image/system.img")) {
    throw '未找到 SDK 内的共享系统镜像。请核对已有 SDK 与配置，脚本不会自动下载或复制镜像。'
}
if (!$Test) {
    [pscustomobject]@{
        Name=$name; Serial=$serial; Image=$relative
        Width=Get-AvdValue $definition 'hw.lcd.width'
        Height=Get-AvdValue $definition 'hw.lcd.height'
        Density=Get-AvdValue $definition 'hw.lcd.density'
    }
    return
}
function Test-CinemaFixtureRoute {
    $route = (& $adb -s $serial shell ip route get 10.0.2.2 2>$null) -join " "
    if ($LASTEXITCODE -ne 0 -or $route -notmatch 'dev (wlan|eth)') {
        Write-Verbose "模拟器路由还未就绪 ($LASTEXITCODE)"
        return $false
    }
    foreach ($fixture in $Fixtures) {
        $target = if ($fixture -eq 'media') { 'normal/smoke/master.m3u8' } else { 'box.json' }
        $number = if ($fixture -eq 'media') { 41791 } else { 41792 }
        $response = & $adb -s $serial shell "(printf 'GET /$target HTTP/1.0\r\nHost: 10.0.2.2\r\n\r\n'; sleep .15) | toybox nc -w 3 10.0.2.2 $number | head -n 1" 2>$null
        if (($response -join " ") -notmatch '^HTTP/1\.[01] 200') {
            Write-Verbose "$fixture 样例未就绪 ($LASTEXITCODE) $($response -join ' ')"
            return $false
        }
    }
    return $true
}

# Start only the optional loopback sources this run needs. Existing
# compatible listeners belong to their caller and must be left running.
$services = [Collections.Generic.List[Diagnostics.Process]]::new()
function Start-CinemaFixtureService([string]$Kind,[string]$Scratch) {
    $mobile = Join-Path (Split-Path -Parent $PSScriptRoot) 'Android'
    $media = $Kind -eq 'media'
    $portNumber = if ($media) { 41791 } else { 41792 }
    $entry = if ($media) { 'qa/fixture-server.mjs' } else { 'qa/catalog-server.mjs' }
    $listeners = @(Get-NetTCPConnection -State Listen -LocalPort $portNumber -ErrorAction SilentlyContinue)
    if ($listeners.Count) {
        if ($listeners.Count -ne 1 -or $listeners[0].LocalAddress -ne '127.0.0.1') {
            throw "Unexpected listener on $portNumber."
        }
        $existing = Get-CimInstance Win32_Process -Filter "ProcessId = $($listeners[0].OwningProcess)"
        if ($existing.Name -ne 'node.exe' -or !$existing.CommandLine.Replace('\','/').Contains($entry)) {
            throw "Fixture port $portNumber is busy."
        }
        if ($existing.CreationDate -lt (Get-Item -LiteralPath (Join-Path $mobile $entry)).LastWriteTime) {
            throw "端口 $portNumber 上的 $entry 早于当前脚本，请先结束旧测试服务（PID $($existing.ProcessId)）再运行。"
        }
        return
    }
    $arguments = @($entry)
    if ($media) {
        & "$mobile/qa/make-media.ps1" -FFmpeg $env:TV_FFMPEG | Out-Null
        $arguments += 'qa-private/fixtures/media'
    }
    $node = (Get-Command node -CommandType Application | Select-Object -First 1).Source
    $worker = Start-Process -FilePath $node -ArgumentList $arguments -WindowStyle Hidden -PassThru -WorkingDirectory $mobile `
        -RedirectStandardOutput "$Scratch/$Kind.out" -RedirectStandardError "$Scratch/$Kind.err"
    $services.Add($worker)
    for ($retry=0; $retry -lt 16; $retry++) {
        if ($worker.HasExited) { break }
        $listener = Get-NetTCPConnection -State Listen -LocalPort $portNumber -LocalAddress '127.0.0.1' -ErrorAction SilentlyContinue
        if ($listener -and $listener.OwningProcess -eq $worker.Id) { return }
        Start-Sleep -Milliseconds 180
    }
    throw "Cannot start $Kind fixture."
}

$devices = & $adb devices
if ($LASTEXITCODE -ne 0 -or ($devices -match "^$serial\s")) { throw "测试端口 $port 已占用或 ADB 不可用。不会停止已有设备。" }
$run = New-CinemaTestRun -Purpose "emulator-$Profile"
$oldRoot = $env:TV_DATA_ROOT
$process = $null
$ownsPort = $false
$radioOwner = $false
try {
    $env:TV_DATA_ROOT = Join-Path $run.Path 'data'
    foreach ($kind in ($Fixtures | Select-Object -Unique)) { Start-CinemaFixtureService $kind $run.Path }
    $temp = (New-Item -ItemType Directory -Path (Join-Path $run.Path 'temp')).FullName
    if ($SharedRadio) {
        # Two nested guests deliberately share the outer run's transient netsim endpoint.
        if ($CinemaRadioRunTemp) { $temp = $CinemaRadioRunTemp }
        else {
            $CinemaRadioRunTemp = $temp
            $radioOwner = $true
            $activeRadios = @(Get-Process -Name netsimd -ErrorAction SilentlyContinue | ForEach-Object Id)
        }
    }
    $envs = @{TEMP=$temp; TMP=$temp}
    if ($env:ANDROID_USER_HOME) {
        $homeDir = $env:ANDROID_USER_HOME
        $envs += @{ ANDROID_EMULATOR_HOME=$homeDir; ANDROID_SDK_HOME=$homeDir; HOME=$homeDir
            USERPROFILE=$homeDir; LOCALAPPDATA=(Join-Path $homeDir 'appdata') }
    }
    # Only this child sees the test home. Host ADB, the build tools and user devices are untouched.
    # Emulator child processes can outlive the console launcher and inherit file handles.
    # Drain pipes without keeping temporary logs or waiting on the lifetime of a helper.
    $info = [Diagnostics.ProcessStartInfo]::new($exe)
    $info.UseShellExecute = $false
    $info.WindowStyle = [Diagnostics.ProcessWindowStyle]::Hidden
    $info.CreateNoWindow = $true
    $info.RedirectStandardError = $info.RedirectStandardOutput = $true
    foreach ($key in $envs.Keys) { $info.Environment[$key] = $envs[$key] }
    foreach ($argument in @('-avd',$name,'-port',"$port",'-read-only','-no-snapshot','-no-window','-no-audio',
        '-no-boot-anim','-gpu',$Gpu,'-feature','-Vulkan')) { $info.ArgumentList.Add($argument) }
    # Concurrent read-only profiles must not share the first profile's netsimd
    # log handle. Each one can then recycle its own scratch directory on exit.
    $info.ArgumentList.Add('-netsim-args')
    if ($SharedRadio) {
        # The default packet streamer finds both radios. Its short-lived daemon
        # must not retain a file handle in the owner's scratch directory.
        $info.ArgumentList.Add('--logtostderr')
    } else {
        $info.ArgumentList.Add("--instance=$($port - 5550)")
    }
    $process = [Diagnostics.Process]::Start($info)
    $outTask = $process.StandardOutput.BaseStream.CopyToAsync([IO.Stream]::Null)
    $errTask = $process.StandardError.BaseStream.CopyToAsync([IO.Stream]::Null)
    $end = [DateTime]::UtcNow.AddSeconds($BootSeconds)
    do {
        if ($process.HasExited) { throw "模拟器在启动阶段退出，代码 $($process.ExitCode)。" }
        if ([DateTime]::UtcNow -ge $end) { throw '等待模拟器启动超时。' }
        Start-Sleep -Seconds 1
        $state = & $adb -s $serial get-state 2>$null
        if ($state -ne 'device') { continue }
        if (!$ownsPort) {
            $actual = & $adb -s $serial emu avd name 2>$null | Select-Object -First 1
            if (!$actual) { continue }
            if ($actual.Trim() -cne $name) { throw '测试端口对应其他模拟器，已中止。' }
            $ownsPort = $true
        }
        if ((& $adb -s $serial shell getprop sys.boot_completed 2>$null) -eq '1') { break }
    } while ($true)
    if ((& $adb -s $serial shell getprop ro.kernel.qemu) -ne '1') { throw '目标不是模拟器。' }
    if ($RequireNetwork -or $Fixtures.Count) {
        # Only touch the virtual radio of the newly-created read-only session whose
        # emulator port, AVD name and ro.kernel.qemu flag have all been verified.
        $ready = $false
        for ($attempt=0; $attempt -lt 28; $attempt++) {
            if (Test-CinemaFixtureRoute) { $ready = $true; break }
            if ($attempt -eq 12 -and !$process.HasExited -and $ownsPort -and
                ((& $adb -s $serial emu avd name | Select-Object -First 1).Trim() -ceq $name) -and
                ((& $adb -s $serial shell getprop ro.kernel.qemu) -eq '1')) {
                # A read-only AVD can inherit a permanently disabled AndroidWifi.
                # Reconnect only this built-in open AP in its disposable overlay.
                $openAp = & $adb -s $serial shell cmd wifi list-networks |
                    Select-String '^\s*(\d+)\s+AndroidWifi\s+open\s*$' | Select-Object -First 1
                if ($openAp -and (& $adb -s $serial shell cmd wifi list-scan-results | Select-String '\sAndroidWifi\s+\[ESS\]') -and
                    (& $adb -s $serial shell dumpsys wifi | Select-String 'mNetworkSelectionDisableReason NETWORK_SELECTION_DISABLED_NO_INTERNET_PERMANENT')) {
                    Write-Host '在临时模拟器内重新关联停用的 AndroidWifi 虚拟网关。'
                    $networkId = $openAp.Matches[0].Groups[1].Value
                    & $adb -s $serial shell cmd wifi forget-network $networkId | Out-Null
                    & $adb -s $serial shell cmd wifi connect-network AndroidWifi open | Out-Null
                } else {
                    Write-Host '等待测试样例时虚拟网络尚未就绪，重新连接本次临时模拟器的 Wi-Fi。'
                    & $adb -s $serial shell svc wifi disable | Out-Null
                    Start-Sleep -Milliseconds 600
                    & $adb -s $serial shell svc wifi enable | Out-Null
                }
            }
            Start-Sleep -Seconds 1
        }
        if (!$ready) {
            $target = if ($Fixtures.Count) { "本机测试样例 $($Fixtures -join ', ')" } else { "模拟器虚拟网关" }
            throw "未连通$target，已在运行设备断言前停止。请检查测试环境。"
        }
    }
    & $Test $serial $run.Path
    if ($process.HasExited) { throw "模拟器测试期间异常退出，代码 $($process.ExitCode)。" }
} finally {
    $env:TV_DATA_ROOT = $oldRoot
    try {
        if ($process) {
            if ($ownsPort -and !$process.HasExited) {
                $actual = & $adb -s $serial emu avd name 2>$null | Select-Object -First 1
                if ($actual -and $actual.Trim() -ceq $name) { & $adb -s $serial emu kill | Out-Null }
            }
            if (!$process.HasExited -and !$process.WaitForExit(12000)) { $process.Kill($true); $process.WaitForExit() }
            try { [void][Threading.Tasks.Task]::WaitAll(@($outTask,$errTask),750) }
            catch [AggregateException] { Write-Verbose 'Emulator closed its output pipe.' }
            $process.Dispose()
            if ($radioOwner) {
                # netsimd writes its session summary after the last emulator exits.
                # Only wait for new helpers. Never stop another test's daemon.
                $deadline = [DateTime]::UtcNow.AddSeconds(18)
                foreach ($radio in @(Get-Process -Name netsimd -ErrorAction SilentlyContinue)) {
                    if ($radio.Id -in $activeRadios) { continue }
                    $remaining = [int]($deadline - [DateTime]::UtcNow).TotalMilliseconds
                    if ($remaining -gt 0) { [void]$radio.WaitForExit($remaining) }
                }
            }
        }
    } finally {
        try {
            foreach ($worker in $services) {
                if (!$worker.HasExited) { $worker.Kill(); $worker.WaitForExit() }
                $worker.Dispose()
            }
        } finally { Close-CinemaTestRun -Run $run }
    }
}
