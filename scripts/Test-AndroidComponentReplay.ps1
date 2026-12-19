#requires -Version 7.4
<#
Replay a freshly imported catalog and one reviewed component in a clean guest app.
The physical device receives no emulator app state. This tests native loading and
local menus only. Live data, credentials and playback need a separate online run.
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)][ValidatePattern('^[a-zA-Z0-9_]{4,64}$')][string]$DeviceSerial,
    [Parameter(Mandatory)][ValidateRange(1,7)][int]$Repository,
    [Parameter(Mandatory)][ValidateRange(0,2047)][int]$ComponentPosition,
    [Parameter(Mandatory)][ValidateCount(1,32)][ValidateRange(0,2047)][int[]]$Positions,
    [ValidateSet('small','phone')][string]$Profile='small',
    [ValidateSet('system','ali','dnspod','114','360','baidu')][string]$Dns='system',
    [switch]$InstallGuest,
    [switch]$Menu
)
$ErrorActionPreference='Stop'
if ($Menu -and $Positions.Count -ne 1) { throw 'Select exactly one entry for a foreground menu test.' }
. "$PSScriptRoot/Use-Workspace.ps1" -AndroidBuild
$apk=Join-Path (Split-Path -Parent $PSScriptRoot) 'Android/app/build/outputs/apk'
$pkg=& "$PSScriptRoot/Get-AndroidTestPackage.ps1" -ApkDirectory $apk
if ($pkg -cne 'cn.liuguang.cinema.qa.debug') { throw 'Build both debug APKs with -PisolatedQa=true.' }
$runner="$pkg.test/androidx.test.runner.AndroidJUnitRunner"
$origins=@(Select-String -Path "$PSScriptRoot/build-repo-packs.py" -Pattern '^\s+"origin":\s*"(https?://[^"]+)"' |
    ForEach-Object { $_.Matches.Groups[1].Value })
if ($origins.Count -ne 7) { throw 'Seven test inputs are required.' }
$adbPath=Join-Path $env:ANDROID_HOME 'platform-tools/adb.exe'
if ((& $adbPath -s $DeviceSerial get-state) -ne 'device' -or
    (& $adbPath -s $DeviceSerial shell getprop ro.product.cpu.abi) -notmatch '^arm' -or
    (& $adbPath -s $DeviceSerial shell getprop ro.kernel.qemu) -eq '1') { throw 'Select a connected USB ARM test phone.' }
function Initialize-ReplayGuest([string]$Device,[bool]$Install) {
    if ($Install) {
        foreach ($part in @('debug/app-debug.apk','androidTest/debug/app-debug-androidTest.apk')) {
            & $adbPath -s $Device install -r -t (Join-Path $apk $part) | Out-Null
            if ($LASTEXITCODE) { throw 'Guest installation failed.' }
        }
    }
    if (!(& $adbPath -s $Device shell dumpsys package $pkg | Select-String 'DEBUGGABLE')) { throw 'Guest debug package required.' }
    & $adbPath -s $Device shell "run-as $pkg sh -c 'mkdir -p cache && test ! -e cache/qa-component.bin && test ! -e cache/qa-configs.txt'"
    if ($LASTEXITCODE) { throw 'Guest directory not empty or unavailable. Keep prior files for inspection.' }
}
function Invoke-ReplayScenario([string]$Device,[string]$Folder,[string]$Mode,[string]$Extra) {
    $output=Join-Path $Folder "$Mode.txt"
    $OutputEncoding=[Text.UTF8Encoding]::new($false)
    $origins | & $adbPath -s $Device shell -T "run-as $pkg sh -c 'umask 077; set -C; cat > cache/qa-configs.txt'"
    if ($LASTEXITCODE) { throw 'Failed to transfer guest inputs.' }
    $argsList=@('-s',$Device,'shell','am','instrument','-w','-r','-e','scenarios','1','-e','repo',$Repository,
        $Extra,'-e','class','cn.liuguang.cinema.DirectoryInventoryDeviceTest#scenarios',$runner)
    $child=Start-Process -FilePath $adbPath -WindowStyle Hidden -PassThru -ArgumentList $argsList -RedirectStandardOutput $output -RedirectStandardError "$output.err"
    try {
        for ($attempt=0; $attempt -lt 40 -and !$child.HasExited; $attempt++) {
            if (Select-String -Path $output -Pattern 'foreground-ready|INSTRUMENTATION_CODE' -Quiet) { break }
            if (Select-String -Path $output -Pattern 'foreground-request' -Quiet) {
                & $adbPath -s $Device shell am start -W -n "$pkg/cn.liuguang.cinema.MainActivity" | Out-Null
                break
            }
            Start-Sleep -Milliseconds 450
        }
        if (!$child.WaitForExit(120000 + 90000*$Positions.Count)) { throw 'Guest component test timed out.' }
        $lines=Get-Content -LiteralPath $output
        if ($child.ExitCode -or !($lines -match '^OK \(1 test\)') -or !($lines -match '^INSTRUMENTATION_CODE: -1')) {
            $lines | Select-String 'Directory(InventoryDeviceTest|Replay)\.kt:\d+' | Select-Object -First 3
            throw "$Mode did not complete."
        }
        if ($Mode -eq 'capture') {
            if (!($lines -match "^QA guest-component-ready input=$Repository$")) { throw 'No component fixture.' }
        } else {
            foreach ($position in $Positions) {
                if (!($lines -match "^QA input=$Repository position=$position ")) { throw "Entry $position not observed." }
            }
            $lines | Where-Object { $_ -like 'QA input=*' }
        }
    } finally {
        if (!$child.HasExited) {
            $child.Kill()
            & $adbPath -s $Device shell am force-stop $pkg | Out-Null
        }
        $child.Dispose()
    }
}
function Get-ReplayDigest([string]$Device) {
    $result=& $adbPath -s $Device shell "run-as $pkg sha256sum cache/qa-component.bin"
    if ($LASTEXITCODE -or $result -cnotmatch '^([0-9a-f]{64})\s+cache/qa-component\.bin$') { throw 'No fixture digest.' }
    $Matches[1]
}
& "$PSScriptRoot/Invoke-AndroidTest.ps1" -Profile $Profile -RequireNetwork -Test { param($GuestSerial,$Folder)
    Initialize-ReplayGuest $GuestSerial $true
    Initialize-ReplayGuest $DeviceSerial $InstallGuest.IsPresent
    try {
        Invoke-ReplayScenario $GuestSerial $Folder 'capture' "-e dns $Dns -e captureComponent $ComponentPosition"
        $digest=Get-ReplayDigest $GuestSerial
        # On Windows binary input to adb shell -T can end early. Encode only in transit.
        & $adbPath -s $GuestSerial exec-out run-as $pkg base64 cache/qa-component.bin |
            & $adbPath -s $DeviceSerial shell -T "run-as $pkg sh -c 'umask 077; set -C; base64 -d > cache/qa-component.bin'"
        if ($LASTEXITCODE -or (Get-ReplayDigest $DeviceSerial) -cne $digest) { throw 'USB fixture digest mismatch.' }
        $options="-e physicalQa 1 -e componentSha $digest -e diagnose 1 -e parallel 2 -e maxSites $($Positions.Count) -e positions $($Positions -join ',')"
        if ($Menu) { $options+=' -e window 1 -e dismissMenu 1' }
        Invoke-ReplayScenario $DeviceSerial $Folder 'replay' $options
    } finally {
        foreach ($device in @($DeviceSerial,$GuestSerial)) {
            & $adbPath -s $device shell "run-as $pkg rm -f cache/qa-component.bin cache/qa-configs.txt"
            if ($LASTEXITCODE) { Write-Warning 'Unable to verify fixture cleanup in a guest package.' }
        }
    }
}
