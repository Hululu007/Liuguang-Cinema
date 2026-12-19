[CmdletBinding()]
param(
    [string]$AndroidDirectory = 'Android',
    [string]$Gradle
)
# Point this at an independent checkout of Liuguang-Cinema-Android. No AVD or public media required.
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
Set-Location -LiteralPath $root
. "$PSScriptRoot/Use-Workspace.ps1" -AndroidBuild
Import-Module "$PSScriptRoot/WorkspaceStorage.psm1"
if (!$Gradle) { $Gradle = Join-Path $AndroidDirectory 'gradlew.bat' }
$scratch = New-CinemaTestRun -Purpose linked-jvm
$dir = $scratch.Path
$run = [IO.Path]::GetRelativePath($root,$dir)
$before = $env:TV_DATA_ROOT
$testDir = $env:CINEMA_LINK_TEST_DIR
$device = $env:CINEMA_LINK_DEVICE
$process = $null
try {
    $env:TV_DATA_ROOT = Join-Path $dir 'data'
    $env:CINEMA_LINK_TEST_DIR = $dir
    $env:CINEMA_LINK_DEVICE = $null
    $process = Start-Process -FilePath (Get-Command pwsh).Source -WindowStyle Hidden -PassThru -ArgumentList @(
        '-NoProfile','-File','scripts/run-release-regressions.ps1','-RepositoryAdaptationOnly','-OutputDirectory',$run
    ) -RedirectStandardOutput "$dir/desktop.log" -RedirectStandardError "$dir/desktop.err"
    & $Gradle -p $AndroidDirectory --console plain :app:testDebugUnitTest --tests cn.liuguang.cinema.LinkInteropTest --rerun
    if ($LASTEXITCODE -ne 0) { throw 'Android binding failed. See the Gradle test result.' }
    if (!$process.WaitForExit(90000) -or $process.ExitCode -ne 0 -or
        !(Select-String -LiteralPath "$dir/desktop.log" -SimpleMatch 'Android reconnects with the saved binding' -Quiet)) {
        throw 'Windows did not accept the second challenge.'
    }
    Get-Content -LiteralPath "$dir/desktop.log" -Tail 4
    'PASS Encrypted pair and retry with the same pending client secret'
} finally {
    if ($process) {
        if (!$process.HasExited) { $process.Kill($true); $process.WaitForExit() }
        $process.Dispose()
    }
    $invite = Join-Path $dir 'invite.tmp'
    if ([IO.File]::Exists($invite)) { [IO.File]::Delete($invite) }
    $env:CINEMA_LINK_DEVICE = $device
    $env:CINEMA_LINK_TEST_DIR = $testDir
    $env:TV_DATA_ROOT = $before
    Close-CinemaTestRun -Run $scratch
}
