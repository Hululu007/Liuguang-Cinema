[CmdletBinding()]
param(
    [Parameter(Mandatory)][ValidatePattern('^emulator-[0-9]+$')][string]$Serial,
    [Parameter(Mandatory)][string]$AppDirectory,
    [Parameter(Mandatory)][string]$FixtureDirectory,
    [Parameter(Mandatory)][string]$Media,
    [string]$AndroidDirectory = 'Android',
    [string]$OutputDirectory = 'artifacts/paired-android'
)
# Requires the host's own private IPv4 to be reachable from a disposable emulator.
# Its same-host test interface rejects any other machine. Use generated video only.
$ErrorActionPreference = 'Stop'
Set-Location -LiteralPath (Split-Path -Parent $PSScriptRoot)
$apk = Join-Path $AndroidDirectory 'app/build/outputs/apk'
$package = & "$PSScriptRoot/Get-AndroidTestPackage.ps1" -ApkDirectory $apk
$dir = (New-Item -ItemType Directory -Path (Join-Path $OutputDirectory ([Guid]::NewGuid().ToString('N')))).FullName
$before = $env:TV_DATA_ROOT
$grant = Join-Path $dir 'AndroidCast-software-1/pair.cast'
function Invoke-CastTestDevice {
    & adb -s $Serial @args
    if ($LASTEXITCODE -ne 0) { throw 'Android test command failed.' }
}
if ((Invoke-CastTestDevice shell getprop ro.kernel.qemu | Out-String).Trim() -ne '1') { throw 'Use a disposable emulator.' }
foreach ($file in 'debug/app-debug.apk','androidTest/debug/app-debug-androidTest.apk') {
    Invoke-CastTestDevice install -r -t (Join-Path $apk $file)
}
# The app checks for a blank test profile and never reads a real account.
Invoke-CastTestDevice shell "run-as $package mkdir -p files"
Write-Output "Isolated QA $dir"
$pc = $null
try {
    $env:TV_DATA_ROOT = Join-Path $dir 'data'
    $pc = Start-Process -FilePath (Get-Command pwsh).Source -PassThru -WindowStyle Hidden -ArgumentList @(
        '-NoProfile','-File','scripts/run-winui-lifecycle.ps1','-Scenario','AndroidCast','-Mode','software',
        '-AppDirectory',('"'+(Resolve-Path -LiteralPath $AppDirectory).Path+'"'),
        '-FixtureDirectory',('"'+(Resolve-Path -LiteralPath $FixtureDirectory).Path+'"'),
        '-Media',('"'+(Resolve-Path -LiteralPath $Media).Path+'"'),'-OutputDirectory',('"'+$dir+'"')
    ) -RedirectStandardOutput "$dir/desktop.log" -RedirectStandardError "$dir/desktop.err"
    $start = [Diagnostics.Stopwatch]::StartNew()
    while (![IO.File]::Exists($grant)) {
        if ($pc.HasExited -or $start.Elapsed.TotalSeconds -gt 42) { throw 'Desktop did not offer a session.' }
        Start-Sleep -Milliseconds 180
    }
    # Never expose the grant as an argument, in shared storage, or in the system clipboard.
    [IO.File]::ReadAllText($grant) | & adb -s $Serial shell "run-as $package sh -c 'cat > files/pair.cast'"
    if ($LASTEXITCODE) { throw 'Private session transfer failed.' }
    $phone = & adb -s $Serial shell am instrument -w -r -e desktopCast 1 -e class cn.liuguang.cinema.ComputerCastDeviceTest "$package.test/androidx.test.runner.AndroidJUnitRunner"
    $phone | Where-Object { $_ -match '^QA |^Time:|^OK |^Tests run:' } | ForEach-Object { $_ -replace '(?i)(https?://|#)[^ ]+', '[redacted]' }
    if ($LASTEXITCODE -or !($phone -match '^OK \(1 test\)')) {
        $phone | Where-Object { $_ -match '^(?:java\.|androidx\.|\s+at cn\.liuguang\.cinema\.ComputerCastDeviceTest)' } |
            ForEach-Object { $_ -replace '(?i)(https?://|#)[^ ]+', '[redacted]' } | Select-Object -First 8
        throw 'Android receiver regression failed.'
    }
    if (!$pc.WaitForExit(40000) -or $pc.ExitCode) { throw 'Windows handoff failed.' }
    Get-Content -LiteralPath "$dir/desktop.log" -Tail 3
} finally {
    $env:TV_DATA_ROOT = $before
    if ($pc) {
        try {
            if (!$pc.HasExited -and !$pc.WaitForExit(120000)) {
                $pc.Kill($true)
                $pc.WaitForExit()
            }
        } finally { $pc.Dispose() }
    }
    if ([IO.File]::Exists($grant)) { Remove-Item -LiteralPath $grant -Force }
    & adb -s $Serial shell "run-as $package rm -f files/pair.cast"
}
