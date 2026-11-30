[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$InstallerPath,
    [Parameter(Mandatory)][string]$BasePortableZip,
    [Parameter(Mandatory)][string]$TargetPortableZip,
    [Parameter(Mandatory)][string]$OutputDirectory,
    [string]$BaseInstallerPath
)

$ErrorActionPreference = 'Stop'
$output = (New-Item -ItemType Directory -Force -Path $OutputDirectory).FullName
$env:TV_DATA_ROOT = Join-Path $output 'profile'

function Invoke-SilentInstaller($path, $directory, $log) {
    $arguments = @('/VERYSILENT', '/SUPPRESSMSGBOXES', '/NORESTART', '/NOICONS',
        "/DIR=`"$directory`"", "/LOG=`"$log`"")
    $setup = Start-Process -FilePath (Resolve-Path -LiteralPath $path).Path -ArgumentList $arguments -WindowStyle Hidden -PassThru
    if (-not $setup.WaitForExit(180000)) {
        $setup.Kill($true)
        throw "Installer timed out. $log"
    }
    if ($setup.ExitCode -ne 0) {
        Get-Content -LiteralPath $log -Tail 25 -ErrorAction SilentlyContinue
        throw "Installer exited with code $($setup.ExitCode). $log"
    }
}

$expected = Join-Path $output 'target'
Expand-Archive -LiteralPath $TargetPortableZip -DestinationPath $expected
$expectedPaths = @(Get-ChildItem -LiteralPath $expected -Recurse -File)
$expectedHashes = @{}
foreach ($file in $expectedPaths) {
    $expectedHashes[$file.FullName.Substring($expected.Length + 1)] = (Get-FileHash -LiteralPath $file.FullName).Hash
}

$modes = @('portable')
if ($BaseInstallerPath) { $modes += 'installed' }
foreach ($mode in $modes) {
    $destination = Join-Path $output "$mode 升级"
    if ($mode -eq 'installed') {
        Invoke-SilentInstaller $BaseInstallerPath $destination (Join-Path $output 'base-installed.log')
    } else {
        Expand-Archive -LiteralPath $BasePortableZip -DestinationPath $destination
    }
    $baselineFiles = @(Get-ChildItem -LiteralPath $destination -Recurse -File)
    Invoke-SilentInstaller $InstallerPath $destination (Join-Path $output "incremental-$mode.log")
    $hasUninstaller = Test-Path -LiteralPath (Join-Path $destination 'unins000.exe')
    if ($hasUninstaller -ne ($mode -eq 'installed')) { throw "$mode upgrade changed installation type." }
    foreach ($relative in $expectedHashes.Keys) {
        $path = Join-Path $destination $relative
        if ((Get-FileHash -LiteralPath $path).Hash -ne $expectedHashes[$relative]) {
            throw "$mode upgrade installed a different copy of $relative."
        }
    }
    foreach ($file in $baselineFiles) {
        $relative = $file.FullName.Substring($destination.Length + 1)
        if (!$expectedHashes.ContainsKey($relative) -and $relative -notmatch '^unins\d+\.' -and
            (Test-Path -LiteralPath $file.FullName)) { throw "$mode upgrade left obsolete file $relative." }
    }
    Write-Host "$mode incremental upgrade verified against $($expectedHashes.Count) portable files."
}
