[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$InstallerPath,
    [Parameter(Mandatory)][string]$BasePortableZip,
    [Parameter(Mandatory)][string]$TargetPortableZip,
    [Parameter(Mandatory)][string]$OutputDirectory,
    [string]$BaseInstallerPath,
    [switch]$KeepArtifacts
)

$ErrorActionPreference = 'Stop'
$outputBase = (New-Item -ItemType Directory -Force -Path $OutputDirectory).FullName
# Never recursively delete a caller-owned output directory; keep every disposable artifact in our own GUID child.
$output = (New-Item -ItemType Directory -Path (Join-Path $outputBase ([guid]::NewGuid().ToString('N')))).FullName
$env:TV_DATA_ROOT = Join-Path $output 'profile'

$regSnapshots = @(
    @{ Key = 'HKCU\Software\Microsoft\Windows\CurrentVersion\Uninstall\{C5F4C5D7-89F2-4D33-A0FC-34DC04A7A60D}_is1'; File = Join-Path $output 'backup-uninstall.reg'; Existed = $false },
    @{ Key = 'HKCU\Software\Classes\TV.Video'; File = Join-Path $output 'backup-tvvideo.reg'; Existed = $false }
)
foreach ($snap in $regSnapshots) {
    $psKey = $snap.Key -replace '^HKCU\\', 'HKCU:\'
    if (Test-Path -LiteralPath $psKey) {
        & reg.exe export $snap.Key $snap.File /y | Out-Null
        if ($LASTEXITCODE -eq 0 -and (Test-Path -LiteralPath $snap.File)) { $snap.Existed = $true }
    }
}
$videoExtensions = @('.mp4', '.m4v', '.mkv', '.webm', '.avi', '.mov', '.ts', '.m2ts', '.mts', '.flv', '.f4v', '.wmv', '.asf', '.mpg', '.mpeg', '.vob', '.3gp', '.3g2', '.rm', '.rmvb', '.ogv', '.iso', '.mp3', '.flac', '.m4a', '.wav', '.ogg', '.opus', '.aac', '.wma')
$associationSnapshots = @(foreach ($extension in $videoExtensions) {
    $path = "HKCU:\Software\Classes\$extension\OpenWithProgids"
    $property = if (Test-Path -LiteralPath $path) {
        (Get-ItemProperty -LiteralPath $path -Name 'TV.Video' -ErrorAction SilentlyContinue).PSObject.Properties['TV.Video']
    }
    @{ Path = $path; Existed = $null -ne $property; Value = if ($property) { $property.Value } else { $null } }
})

function Invoke-SilentInstaller($path, $directory, $log) {
    $arguments = @('/VERYSILENT', '/SUPPRESSMSGBOXES', '/NORESTART', '/NOICONS', '/MERGETASKS="!desktopicon"',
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

$passed = $false
try {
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
    $passed = $true
}
finally {
    foreach ($snap in $regSnapshots) {
        try {
            $psKey = $snap.Key -replace '^HKCU\\', 'HKCU:\'
            if ($snap.Existed -and (Test-Path -LiteralPath $snap.File)) {
                if (Test-Path -LiteralPath $psKey) { Remove-Item -LiteralPath $psKey -Recurse -Force }
                & reg.exe import $snap.File | Out-Null
                if ($LASTEXITCODE -ne 0) { Write-Warning "Could not restore $($snap.Key)." }
            } elseif (-not $snap.Existed -and (Test-Path -LiteralPath $psKey)) {
                Remove-Item -LiteralPath $psKey -Recurse -Force
            }
        } catch { Write-Warning "Registry restore failed for $($snap.Key): $($_.Exception.Message)" }
    }
    foreach ($snap in $associationSnapshots) {
        try {
            if ($snap.Existed) {
                New-Item -Path $snap.Path -Force | Out-Null
                New-ItemProperty -LiteralPath $snap.Path -Name 'TV.Video' -PropertyType String -Value $snap.Value -Force | Out-Null
            } elseif (Test-Path -LiteralPath $snap.Path) {
                Remove-ItemProperty -LiteralPath $snap.Path -Name 'TV.Video' -Force -ErrorAction SilentlyContinue
            }
        } catch { Write-Warning "Registry restore failed for $($snap.Path): $($_.Exception.Message)" }
    }
    if ($passed -and (-not $KeepArtifacts) -and (Test-Path -LiteralPath $output)) {
        Remove-Item -LiteralPath $output -Recurse -Force -ErrorAction SilentlyContinue
    }
}
