#requires -Version 7.4
[CmdletBinding()]
param([string]$AndroidDirectory = 'Android')
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
Set-Location -LiteralPath $root
. "$PSScriptRoot/Use-Workspace.ps1" -AndroidBuild
$apk = Join-Path $AndroidDirectory 'app/build/outputs/apk'
if ((& "$PSScriptRoot/Get-AndroidTestPackage.ps1" -ApkDirectory $apk) -ne 'cn.liuguang.cinema.qa.debug') {
    throw 'Build both debug APKs with -PisolatedQa=true.'
}
& "$PSScriptRoot/Invoke-AndroidTest.ps1" -Profile phone -SharedRadio -RequireNetwork -Test { param($phone,$phoneRun)
    & "$PSScriptRoot/Invoke-AndroidTest.ps1" -Profile small -SharedRadio -RequireNetwork -Test { param($relay,$relayRun)
        if ($phone -ne 'emulator-5580' -or $relay -ne 'emulator-5582') { throw 'Expected the fixed phone and small guests.' }
        foreach ($guest in $phone,$relay) {
            if ((adb -s $guest shell getprop ro.kernel.qemu) -ne '1') { throw 'QEMU only.' }
            adb -s $guest shell cmd bluetooth_manager enable | Out-Null
            for ($try = 0; $try -lt 12; $try++) {
                $address = (adb -s $guest shell settings get secure bluetooth_address | Out-String).Trim()
                if ($address -match '^[0-9A-F]{2}:00:00:BB:BB:BB$') { break }
                Start-Sleep -Milliseconds 900
            }
        }
        & "$PSScriptRoot/test-site-link-android.ps1" -Serial $phone -RadioRelaySerial $relay -PairTestRadios -AndroidDirectory $AndroidDirectory
    }
}
