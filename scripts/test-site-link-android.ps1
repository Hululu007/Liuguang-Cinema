[CmdletBinding()]
param(
    [Parameter(Mandatory)][ValidatePattern('^emulator-[0-9]+$')][string]$Serial,
    [string]$AndroidDirectory = 'Android',
    [ValidatePattern('^emulator-[0-9]+$')][string]$RadioRelaySerial,
    [switch]$Cable,
    [switch]$CaptureLink,
    [switch]$VerifyMedia
)
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
Set-Location -LiteralPath $root
$run = 'artifacts/linked-device/' + [Guid]::NewGuid().ToString('N')
$dir = (New-Item -ItemType Directory -Path $run).FullName
$invite = Join-Path $dir 'invite.tmp'
$package = 'cn.liuguang.cinema.debug'
function Invoke-LinkTestDevice {
    & adb -s $Serial @args
    if ($LASTEXITCODE -ne 0) { throw 'Android test command failed.' }
}
if ((Invoke-LinkTestDevice shell getprop ro.kernel.qemu).Trim() -ne '1') { throw 'Use a disposable Android emulator.' }
$apk = Join-Path $AndroidDirectory 'app/build/outputs/apk'
Invoke-LinkTestDevice install -t -r (Join-Path $apk 'debug/app-debug.apk')
Invoke-LinkTestDevice install -t -r (Join-Path $apk 'androidTest/debug/app-debug-androidTest.apk')
if ($Cable -and $RadioRelaySerial) { throw "Select one transport per run." }
$extra = @()
$relay = $null
$proc = $null
$oldRoot = $env:TV_DATA_ROOT
$oldMedia = $env:CINEMA_LINK_TEST_MEDIA
$oldCable = $env:CINEMA_LINK_CABLE
$oldDevice = $env:CINEMA_LINK_DEVICE
$oldDir = $env:CINEMA_LINK_TEST_DIR
try {
    $env:CINEMA_LINK_CABLE = if ($Cable) { $Serial } else { $null }
    if ($Cable) {
        if (Invoke-LinkTestDevice reverse --list | Select-String ' tcp:41767 ') { throw "Test cable port in use" }
        $extra += @('-e','cable','1')
    }
    if ($RadioRelaySerial) {
        if ($RadioRelaySerial -eq $Serial -or ((adb -s $RadioRelaySerial shell getprop ro.kernel.qemu) | Out-String).Trim() -ne '1') {
            throw 'Use two different disposable emulators for the encrypted relay test.'
        }
        $from = (Invoke-LinkTestDevice shell settings get secure bluetooth_address | Out-String).Trim()
        $other = (adb -s $RadioRelaySerial shell settings get secure bluetooth_address | Out-String).Trim()
        if ($from -eq $other -or $from -notmatch '^[0-9A-F]{2}:00:00:BB:BB:BB$' -or $other -notmatch '^[0-9A-F]{2}:00:00:BB:BB:BB$') {
            throw 'Pair the two emulator radios first.'
        }
        foreach ($apkFile in 'debug/app-debug.apk','androidTest/debug/app-debug-androidTest.apk') {
            adb -s $RadioRelaySerial install -t -r (Join-Path $apk $apkFile)
            if ($LASTEXITCODE) { throw 'Relay fixture install failed' }
        }
        Invoke-LinkTestDevice shell pm grant $package android.permission.BLUETOOTH_CONNECT
        adb -s $RadioRelaySerial shell pm grant $package android.permission.BLUETOOTH_CONNECT
        adb -s $RadioRelaySerial shell pm grant $package android.permission.ACCESS_LOCAL_NETWORK 2>$null | Out-Null
        adb -s $RadioRelaySerial shell "run-as $package rm -f files/radio.ready"
        $relay = Start-Process -FilePath (Get-Command adb).Source -WindowStyle Hidden -PassThru -ArgumentList @(
            '-s',$RadioRelaySerial,'shell','am','instrument','-w','-r','-e','relay','1','-e','from',$from,
            '-e','class','cn.liuguang.cinema.RadioRelayTest#forwardTwoConnections',"$package.test/androidx.test.runner.AndroidJUnitRunner"
        ) -RedirectStandardOutput "$dir/relay.log" -RedirectStandardError "$dir/relay.err"
        $until = [DateTime]::UtcNow.AddSeconds(25)
        do {
            if ($relay.HasExited -or [DateTime]::UtcNow -gt $until) { throw "Start the emulator radio relay failed. Check $run." }
            Start-Sleep -Milliseconds 300
            adb -s $RadioRelaySerial shell "run-as $package test -f files/radio.ready"
        } while ($LASTEXITCODE -ne 0)
        $extra = @('-e','radioAddress',$other)
    }
    if ($CaptureLink) { $extra += @('-e','captureLink','1') }
    $env:CINEMA_LINK_TEST_MEDIA = if ($VerifyMedia) { '1' } else { $null }
    $env:CINEMA_LINK_TEST_DIR = $dir
    $env:CINEMA_LINK_DEVICE = '1'
    $env:TV_DATA_ROOT = Join-Path $dir 'data'
    $proc = Start-Process -FilePath (Get-Command pwsh).Source -WindowStyle Hidden -PassThru -ArgumentList @(
        '-NoProfile','-File','scripts/run-release-regressions.ps1','-RepositoryAdaptationOnly','-OutputDirectory',$run
    ) -RedirectStandardOutput "$dir/desktop.log" -RedirectStandardError "$dir/desktop.err"
    $limit = [DateTime]::UtcNow.AddSeconds(90)
    while (![IO.File]::Exists($invite) -or (Get-Item -LiteralPath $invite).Length -lt 120) {
        if ($proc.HasExited -or [DateTime]::UtcNow -gt $limit) { throw 'Windows invitation unavailable.' }
        Start-Sleep -Milliseconds 200
    }
    # The invitation never appears on a command line, in logcat, shared storage or the clipboard.
    Invoke-LinkTestDevice shell "run-as $package mkdir -p files"
    [IO.File]::ReadAllText($invite) | & adb -s $Serial shell "run-as $package sh -c 'cat > files/invite.tmp'"
    if ($LASTEXITCODE -ne 0) { throw 'Failed to transfer the invitation to the private test folder.' }
    Invoke-LinkTestDevice shell am instrument -w -r -e windows 1 @extra -e class 'cn.liuguang.cinema.LinkedDeviceTest#windowsService' "$package.test/androidx.test.runner.AndroidJUnitRunner" |
        Tee-Object -FilePath "$dir/android.log"
    if ($relay) {
        if (!$relay.WaitForExit(70000) -or $relay.ExitCode -ne 0 -or !(Select-String -LiteralPath "$dir/relay.log" -Pattern 'OK \(1 test\)' -Quiet)) {
            throw "Encrypted RFCOMM relay failed. Check $run."
        }
        'PASS Two Bluetooth sessions using a bonded emulator radio and the real Windows TLS endpoint'
    }
    if (!$proc.WaitForExit(230000)) { throw 'Windows regression timeout.' }
    if ($proc.ExitCode -ne 0 -or !(Select-String -LiteralPath "$dir/android.log" -Pattern 'OK \(1 test\)' -Quiet)) {
        throw "Linked device test failed. Check $run."
    }
    if ($Cable) {
        if (Invoke-LinkTestDevice reverse --list | Select-String ' tcp:41767 ') { throw "USB mapping was not released" }
        "PASS Cable over the emulator ADB transport, two sessions and release"
    }
    if ($CaptureLink) {
        & adb -s $Serial exec-out run-as $package cat files/connected.png > "$dir/connected.png"
        if ($LASTEXITCODE -ne 0) { throw 'Missing paired capture.' }
        Invoke-LinkTestDevice shell "run-as $package rm -f files/connected.png"
    }
    Get-Content "$dir/desktop.log" | Select-String 'Android|synchronized|checks passed'
    "PASS $run"
}
finally {
    $env:TV_DATA_ROOT = $oldRoot
    $env:CINEMA_LINK_TEST_DIR = $oldDir
    $env:CINEMA_LINK_CABLE = $oldCable
    $env:CINEMA_LINK_DEVICE = $oldDevice
    $env:CINEMA_LINK_TEST_MEDIA = $oldMedia
    foreach ($child in @($proc,$relay)) {
        if (!$child) { continue }
        try {
            if (!$child.HasExited) { $child.Kill($true); $child.WaitForExit() }
        }
        catch [InvalidOperationException] { if (!$child.HasExited) { throw } }
        finally { $child.Dispose() }
    }
    if ([IO.File]::Exists($invite)) { [IO.File]::Delete($invite) }
    Invoke-LinkTestDevice shell "run-as $package rm -f files/invite.tmp"
    if (Test-Path -LiteralPath "$dir/desktop.err") { Get-Content "$dir/desktop.err" -Tail 12 }
}
