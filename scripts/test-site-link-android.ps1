[CmdletBinding()]
param(
    [Parameter(Mandatory)][ValidatePattern('^emulator-[0-9]+$')][string]$Serial,
    [string]$AndroidDirectory = 'Android',
    [string]$AppDirectory = 'src/TV/bin/x64/Release/net10.0-windows10.0.19041.0/win-x64',
    [ValidatePattern('^emulator-[0-9]+$')][string]$RadioRelaySerial,
    [switch]$PairTestRadios,
    [switch]$Cable,
    [switch]$CaptureLink,
    [switch]$BulkSync,
    [switch]$VerifyMedia
)
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
Set-Location -LiteralPath $root
. "$PSScriptRoot/Use-Workspace.ps1"
Import-Module "$PSScriptRoot/WorkspaceStorage.psm1"
function Invoke-LinkTestDevice {
    & adb -s $Serial @args
    if ($LASTEXITCODE -ne 0) { throw 'Android test command failed.' }
}
if ((Invoke-LinkTestDevice shell getprop ro.kernel.qemu).Trim() -ne '1') { throw 'Use a read-only QA emulator.' }
$apk = Join-Path $AndroidDirectory 'app/build/outputs/apk'
$package = & "$PSScriptRoot/Get-AndroidTestPackage.ps1" -ApkDirectory $apk
if ($PairTestRadios -and ($Serial -ne 'emulator-5580' -or $RadioRelaySerial -ne 'emulator-5582' -or
        $package -ne 'cn.liuguang.cinema.qa.debug')) { throw 'Only the isolated phone and small test guests can request a virtual bond.' }
Invoke-LinkTestDevice install -t -r (Join-Path $apk 'debug/app-debug.apk')
Invoke-LinkTestDevice install -t -r (Join-Path $apk 'androidTest/debug/app-debug-androidTest.apk')
if ($Cable -and $RadioRelaySerial) { throw "Select one transport per run." }
$extra = @()
$relay = $null
$proc = $null
$oldRoot = $env:TV_DATA_ROOT
$oldChoices = $env:CINEMA_LINK_TEST_PREFERENCES
$oldMedia = $env:CINEMA_LINK_TEST_MEDIA
$oldBulk = $env:CINEMA_LINK_TEST_PAGES
$oldCable = $env:CINEMA_LINK_CABLE
$oldDevice = $env:CINEMA_LINK_DEVICE
$oldDir = $env:CINEMA_LINK_TEST_DIR
$scratch = New-CinemaTestRun -Purpose linked-device
try {
    $dir = $scratch.Path
    $run = [IO.Path]::GetRelativePath($root,$dir)
    $invite = Join-Path $dir 'invite.tmp'
    $env:CINEMA_LINK_CABLE = if ($Cable) { $Serial } else { $null }
    if ($Cable) {
        if (Invoke-LinkTestDevice reverse --list | Select-String ' tcp:41767 ') { throw "Test cable port in use" }
        $extra += @('-e','cable','1')
    }
    if ($RadioRelaySerial) {
        if ($RadioRelaySerial -eq $Serial -or ((adb -s $RadioRelaySerial shell getprop ro.kernel.qemu) | Out-String).Trim() -ne '1') {
            throw 'Use two different read-only QA emulators for the encrypted relay test.'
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
        if ($PairTestRadios) {
            # Both QEMU IDs, guest package and the two distinct emulator-only
            # Bluetooth addresses have already been checked. Never persist UI XML.
            foreach ($guest in $Serial,$RadioRelaySerial) {
                adb -s $guest shell am start -W -a android.settings.BLUETOOTH_SETTINGS | Out-Null
            }
            $bond = Start-Process -FilePath (Get-Command adb).Source -WindowStyle Hidden -PassThru -ArgumentList @(
                '-s',$Serial,'shell','am','instrument','-w','-r','-e','testBond','1','-e','other',$other,
                '-e','class','cn.liuguang.cinema.RadioRelayTest#requestTestBond',"$package.test/androidx.test.runner.AndroidJUnitRunner"
            ) -RedirectStandardOutput "$dir/bond.log" -RedirectStandardError "$dir/bond.err"
            try {
                $until = [DateTime]::UtcNow.AddSeconds(55)
                while (!$bond.HasExited -and [DateTime]::UtcNow -lt $until) {
                    foreach ($guest in $Serial,$RadioRelaySerial) {
                        $focus = adb -s $guest shell dumpsys window | Select-String 'mCurrentFocus=' | Select-Object -First 1
                        if ($focus -notmatch 'com\.android\.settings/.*BluetoothPair') { continue }
                        $dump = adb -s $guest exec-out uiautomator dump /dev/tty | Out-String
                        $button = [regex]::Match($dump,'<node [^>]*text="(?:Pair|配对|PAIR)"[^>]*resource-id="android:id/button1"[^>]*package="com.android.settings"[^>]*bounds="\[(\d+),(\d+)]\[(\d+),(\d+)]"')
                        if (!$button.Success -or $bond.HasExited) { continue }
                        $x = [int](([int]$button.Groups[1].Value+[int]$button.Groups[3].Value)/2)
                        $y = [int](([int]$button.Groups[2].Value+[int]$button.Groups[4].Value)/2)
                        $again = adb -s $guest shell dumpsys window | Select-String 'mCurrentFocus=' | Select-Object -First 1
                        if ($again.Line -eq $focus.Line) { adb -s $guest shell input tap $x $y }
                    }
                    Start-Sleep -Milliseconds 400
                }
                if (!$bond.WaitForExit(3000) -or $bond.ExitCode -or
                        !(Select-String -Path "$dir/bond.log" -Pattern '^OK \(1 test\)' -Quiet)) {
                    throw 'The two isolated emulator radios did not pair.'
                }
            } finally {
                if (!$bond.HasExited) { $bond.Kill() }
                $bond.Dispose()
            }
        }
        adb -s $RadioRelaySerial shell "run-as $package rm -f files/radio.ready"
        $relay = Start-Process -FilePath (Get-Command adb).Source -WindowStyle Hidden -PassThru -ArgumentList @(
            '-s',$RadioRelaySerial,'shell','am','instrument','-w','-r','-e','relay','1','-e','from',$from,
            '-e','class','cn.liuguang.cinema.RadioRelayTest#forwardTwoConnections',"$package.test/androidx.test.runner.AndroidJUnitRunner"
        ) -RedirectStandardOutput "$dir/relay.log" -RedirectStandardError "$dir/relay.err"
        $until = [DateTime]::UtcNow.AddSeconds(25)
        do {
            if ($relay.HasExited -or [DateTime]::UtcNow -gt $until) { throw 'Could not start the emulator radio relay.' }
            Start-Sleep -Milliseconds 300
            adb -s $RadioRelaySerial shell "run-as $package test -f files/radio.ready"
        } while ($LASTEXITCODE -ne 0)
        $extra = @('-e','radioAddress',$other)
    }
    if ($BulkSync) {
        if ($package -ne 'cn.liuguang.cinema.qa.debug') { throw 'Use a fresh isolated guest with -PisolatedQa=true.' }
        $extra += @('-e','pages','1')
    }
    $env:CINEMA_LINK_TEST_PAGES = if ($BulkSync) { '1' } else { $null }
    if ($CaptureLink) { $extra += @('-e','captureLink','1') }
    $env:CINEMA_LINK_TEST_MEDIA = if ($VerifyMedia) { '1' } else { $null }
    $env:CINEMA_LINK_TEST_DIR = $dir
    $env:CINEMA_LINK_DEVICE = '1'
    $env:CINEMA_LINK_TEST_PREFERENCES = '1'
    $sample = (Get-Item -LiteralPath "$PSScriptRoot/fixtures/preferences-v2.txt").FullName
    if ((Get-FileHash -LiteralPath $sample).Hash -ne
        (Get-FileHash -LiteralPath "$AndroidDirectory/app/src/test/resources/preferences-v2.txt").Hash) {
        $androidData=Get-Content -LiteralPath "$AndroidDirectory/app/src/test/resources/preferences-v2.txt" -Raw
        if ($androidData.Replace("`r`n","`n") -cne [IO.File]::ReadAllText($sample).Replace("`r`n","`n")) {
            throw 'Android and Windows preference examples disagree.'
        }
    }
    $env:TV_DATA_ROOT = Join-Path $dir 'data'
    $proc = Start-Process -FilePath (Get-Command pwsh).Source -WindowStyle Hidden -PassThru -ArgumentList @(
        '-NoProfile','-File','scripts/run-release-regressions.ps1','-RepositoryAdaptationOnly','-OutputDirectory',$run,'-AppDirectory',('"'+(Get-Item -LiteralPath $AppDirectory).FullName+'"')
    ) -RedirectStandardOutput "$dir/desktop.log" -RedirectStandardError "$dir/desktop.err"
    $limit = [DateTime]::UtcNow.AddSeconds(90)
    while (![IO.File]::Exists($invite) -or (Get-Item -LiteralPath $invite).Length -lt 120) {
        if ($proc.HasExited -or [DateTime]::UtcNow -gt $limit) { throw 'Windows invitation unavailable.' }
        Start-Sleep -Milliseconds 200
    }
    # The invitation never appears on a command line, in logcat, shared storage or the clipboard.
    Invoke-LinkTestDevice shell "run-as $package mkdir -p files"
    $qr=[IO.File]::ReadAllText($invite).Trim()
    if ($qr.Length -lt 100 -or $qr.Length -gt 768 -or !$qr.StartsWith('liuguang://site/v1?host=',[StringComparison]::Ordinal)) {
        throw "Desktop supplied an invalid invitation (length $($qr.Length))."
    }
    if ($RadioRelaySerial -and !$qr.StartsWith('liuguang://site/v1?host=10.0.2.2&',[StringComparison]::Ordinal)) {
        throw "Expected LAN test endpoint (USB mode $($qr.Contains('&cable=1')))."
    }
    # Use a byte-exact transfer. Do not expose the invitation on a command
    # line. Check the receipt without printing either code or digest.
    $bytes=[Text.Encoding]::UTF8.GetBytes($qr)
    $expected=[Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($bytes))
    $OutputEncoding=[Text.UTF8Encoding]::new($false)
    [Convert]::ToBase64String($bytes) | & adb -s $Serial shell -T "run-as $package sh -c 'umask 077; base64 -d > files/invite.tmp'"
    if ($LASTEXITCODE -ne 0) { throw 'Failed to transfer the invitation to the private test folder.' }
    [Convert]::ToBase64String([IO.File]::ReadAllBytes($sample)) | & adb -s $Serial shell -T "run-as $package sh -c 'umask 077; base64 -d > files/preferences-v2.txt'"
    if ($LASTEXITCODE -ne 0) { throw 'Preference fixture unavailable.' }
    $receipt=Invoke-LinkTestDevice shell "run-as $package sha256sum files/invite.tmp"
    if (($receipt -split '\s+')[0] -ne $expected) { throw 'Invitation transfer mismatch.' }
    Invoke-LinkTestDevice shell am instrument -w -r -e windows 1 @extra -e class 'cn.liuguang.cinema.LinkedDeviceTest#windowsService' "$package.test/androidx.test.runner.AndroidJUnitRunner" |
        Tee-Object -FilePath "$dir/android.log"
    if (-not (Select-String -LiteralPath "$dir/android.log" -Pattern '^OK \(1 test\)' -Quiet)) {
        throw 'Android linked-device instrumentation failed before the desktop finished.'
    }
    if ($relay) {
        if (!$relay.WaitForExit(70000) -or $relay.ExitCode -ne 0 -or !(Select-String -LiteralPath "$dir/relay.log" -Pattern 'OK \(1 test\)' -Quiet)) {
            throw 'Encrypted RFCOMM relay failed.'
        }
        'PASS Two Bluetooth sessions using a bonded emulator radio and the real Windows TLS endpoint'
    }
    if (!$proc.WaitForExit(230000)) { throw 'Windows regression timeout.' }
    if ($proc.ExitCode -ne 0) {
        throw 'Linked device test failed. Check the device and Windows test results.'
    }
    if ($Cable) {
        if (Invoke-LinkTestDevice reverse --list | Select-String ' tcp:41767 ') { throw "USB mapping was not released" }
        "PASS Cable over the emulator ADB transport, two sessions and release"
    }
    if ($CaptureLink) {
        & adb -s $Serial exec-out run-as $package cat files/connected.png > "$dir/connected.png"
        if ($LASTEXITCODE -ne 0) { throw 'Missing paired capture.' }
        Invoke-LinkTestDevice shell "run-as $package rm -f files/connected.png"
        $capture = New-Item -ItemType Directory -Path (Join-Path 'artifacts/linked-device' (Split-Path -Leaf $dir))
        Copy-Item -LiteralPath "$dir/connected.png" -Destination $capture.FullName
        "Captured $($capture.FullName)/connected.png"
    }
    Get-Content "$dir/desktop.log" | Select-String 'Android|synchronized|checks passed'
    'PASS Android linked device'
}
finally {
    try {
        $env:TV_DATA_ROOT = $oldRoot
        $env:CINEMA_LINK_TEST_PREFERENCES = $oldChoices
        $env:CINEMA_LINK_TEST_DIR = $oldDir
        $env:CINEMA_LINK_CABLE = $oldCable
        $env:CINEMA_LINK_DEVICE = $oldDevice
        $env:CINEMA_LINK_TEST_MEDIA = $oldMedia
        $env:CINEMA_LINK_TEST_PAGES = $oldBulk
        foreach ($child in @($proc,$relay)) {
            if (!$child) { continue }
            try {
                if (!$child.HasExited) { $child.Kill($true); $child.WaitForExit() }
            }
            catch [InvalidOperationException] { if (!$child.HasExited) { throw } }
            finally { $child.Dispose() }
        }
        if ([IO.File]::Exists($invite)) { [IO.File]::Delete($invite) }
        if (Test-Path -LiteralPath "$dir/desktop.log") {
            Get-Content "$dir/desktop.log" -Tail 3 | Where-Object { $_ -match '^(PASS |\d+ .*checks passed)' }
        }
        Invoke-LinkTestDevice shell "run-as $package rm -f files/invite.tmp files/preferences-v2.txt"
        if (Test-Path -LiteralPath "$dir/desktop.err") { Get-Content "$dir/desktop.err" -Tail 12 }
    } finally {
        Close-CinemaTestRun -Run $scratch
    }
}
