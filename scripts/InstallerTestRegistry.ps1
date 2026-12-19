# Both upgrade suites can run against portable files while a user's installed copy is active.
# Only a registered installation test can restore registry values. Portable runs strictly compare.
function Export-InstallerKey([string]$Key, [string]$File) {
    if (-not (Test-Path -LiteralPath ('Registry::' + $Key))) { return $null }
    & reg.exe export $Key $File /y | Out-Null
    if ($LASTEXITCODE -ne 0 -or -not (Test-Path -LiteralPath $File -PathType Leaf)) {
        throw "Could not snapshot $Key. Stop before modifying the installation."
    }
    return (Get-FileHash -LiteralPath $File).Hash
}

function Get-InstallerAssociation([string]$Path) {
    if (Test-Path -LiteralPath $Path) {
        $key = Get-Item -LiteralPath $Path
        try {
            if ($key.GetValueNames() -contains 'TV.Video') {
                return [ordered]@{ Kind = $key.GetValueKind('TV.Video'); Value = $key.GetValue('TV.Video', $null, 'DoNotExpandEnvironmentNames') }
            }
        } finally { $key.Dispose() }
    }
    return $null
}

function New-InstallerSnapshot([string]$Directory, [bool]$ReadOnly) {
    $uninstall = 'HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Uninstall\{C5F4C5D7-89F2-4D33-A0FC-34DC04A7A60D}_is1'
    $video = 'HKEY_CURRENT_USER\Software\Classes\TV.Video'
    $keys = foreach ($name in @($uninstall, $video)) {
        $file = Join-Path $Directory ("backup-" + (Split-Path $name -Leaf) + '.reg')
        @{ Key = $name; File = $file; Hash = Export-InstallerKey $name $file }
    }
    $associations = @{}
    foreach ($line in Get-Content -LiteralPath (Join-Path $PSScriptRoot '../installer/TV.iss')) {
        if ($line -match '^Root: HKCU; Subkey: "Software\\Classes\\(\.[a-z0-9]+)\\OpenWithProgids"; .*ValueName: "TV\.Video"') {
            $path = "HKCU:\Software\Classes\$($Matches[1])\OpenWithProgids"
            $associations[$path] = Get-InstallerAssociation $path
        }
    }
    if ($associations.Count -eq 0) { throw 'No TV associations found in installer.' }
    if (-not $ReadOnly) {
        $associations | Export-Clixml -LiteralPath (Join-Path $Directory 'associations.clixml')
    }
    return @{ Directory = $Directory; ReadOnly = $ReadOnly; Keys = $keys; Associations = $associations }
}

function Complete-InstallerSnapshot($Snapshot) {
    $errors = [Collections.Generic.List[string]]::new()
    foreach ($entry in $Snapshot.Keys) {
        try {
            $key = $entry.Key
            $current = Export-InstallerKey $key ($entry.File + '.after')
            if ($entry.Hash -eq $current) { continue }
            if ($Snapshot.ReadOnly) { throw "Portable test changed $key." }
            if ($entry.Hash) {
                if ((Get-FileHash -LiteralPath $entry.File).Hash -ne $entry.Hash) { throw "Missing or changed backup for $key." }
                # Do not remove a pre-existing user key or its subkeys before restoring values.
                & reg.exe import $entry.File | Out-Null
                if ($LASTEXITCODE -ne 0) { throw "Import failure for $key." }
            } else {
                $path = "Registry::$key"
                $owner = if ($key.EndsWith('\TV.Video')) {
                    (Get-Item -LiteralPath "$path\shell\open\command").GetValue('').TrimStart('"')
                } else { (Get-Item -LiteralPath $path).GetValue('InstallLocation') }
                if (-not $owner -or -not $owner.StartsWith(($Snapshot.Directory + '\'), [StringComparison]::OrdinalIgnoreCase)) {
                    throw "Refusing to remove unrelated $key."
                }
                Remove-Item -LiteralPath $path -Recurse -Force
            }
            if ((Export-InstallerKey $key ($entry.File + '.check')) -ne $entry.Hash) { throw "Verification failed for $key." }
        } catch { $errors.Add($_.Exception.Message) }
    }
    foreach ($path in $Snapshot.Associations.Keys) {
        try {
            $before = $Snapshot.Associations[$path]
            $value = Get-InstallerAssociation $path
            if ((ConvertTo-Json $before -Compress) -eq (ConvertTo-Json $value -Compress)) { continue }
            if ($Snapshot.ReadOnly) { throw "Portable test changed TV.Video in $path." }
            if ($null -ne $before) {
                New-ItemProperty -LiteralPath $path -Name 'TV.Video' -PropertyType $before.Kind -Value $before.Value -Force | Out-Null
            } else {
                Remove-ItemProperty -LiteralPath $path -Name 'TV.Video' -Force
            }
            if ((ConvertTo-Json $before -Compress) -ne (ConvertTo-Json (Get-InstallerAssociation $path) -Compress)) {
                throw "TV.Video verification failed for $path."
            }
        } catch { $errors.Add($_.Exception.Message) }
    }
    if ($errors.Count) { throw "Registry checks failed. Backups retained in $($Snapshot.Directory). $($errors -join ' ')" }
    Write-Output "PASS installation keys and $($Snapshot.Associations.Count) TV.Video associations verified"
}

function Remove-InstallerTestDirectory([string]$Directory, [string]$OutputDirectory) {
    $resolved = (Resolve-Path -LiteralPath $Directory).Path
    if ((Split-Path $resolved -Parent) -ne (Resolve-Path -LiteralPath $OutputDirectory).Path -or
        (Split-Path $resolved -Leaf) -notmatch '^[0-9a-f]{32}$' -or (Get-Item -LiteralPath $resolved).LinkType) {
        throw 'Unexpected installer test directory.'
    }
    Remove-Item -LiteralPath $resolved -Recurse -Force
}
