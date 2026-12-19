#requires -Version 7.2
# Only entries created here are eligible for removal. Certificates, package caches,
# release outputs and virtual machines must never be put under artifacts/runs.
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$script:project = (Get-Item -LiteralPath (Split-Path -Parent $PSScriptRoot)).FullName
$script:area = [IO.Path]::GetFullPath('artifacts/runs', $script:project)
$script:pattern = '^[a-z][a-z0-9-]{0,30}-[0-9a-f]{32}$'

function Assert-RunRoot {
    foreach ($path in @($script:project, (Join-Path $script:project 'artifacts'), $script:area)) {
        if (Test-Path -LiteralPath $path) {
            $item = Get-Item -LiteralPath $path -Force
            if (!$item.PSIsContainer -or $item.Attributes -band [IO.FileAttributes]::ReparsePoint) {
                throw "Unexpected path in test workspace: $path"
            }
        }
    }
}

function New-CinemaTestRun {
    [CmdletBinding()]
    param([Parameter(Mandatory)][ValidatePattern('^[a-z][a-z0-9-]{0,30}$')][string]$Purpose)
    Assert-RunRoot
    $name = $Purpose.ToLowerInvariant() + '-' + [guid]::NewGuid().ToString('N')
    $path = (New-Item -ItemType Directory -Path (Join-Path $script:area $name)).FullName
    $marker = Join-Path $path '.cinema-run'
    $lease = [IO.File]::Open($marker, 'CreateNew', 'ReadWrite', 'None')
    try {
        $bytes = [Text.Encoding]::UTF8.GetBytes("cinema-test-v1/$name")
        $lease.Write($bytes)
        $lease.Flush()
        [pscustomobject]@{ Path = $path; Lease = $lease }
    } catch {
        $lease.Dispose()
        throw
    }
}

function Test-RunDirectory([IO.DirectoryInfo]$Directory) {
    if ($Directory.Name -cnotmatch $script:pattern -or $Directory.Parent.FullName -ne $script:area -or
        $Directory.Attributes -band [IO.FileAttributes]::ReparsePoint) { return $false }
    $marker = Join-Path $Directory.FullName '.cinema-run'
    if (!(Test-Path -LiteralPath $marker -PathType Leaf)) { return $false }
    $item = Get-Item -LiteralPath $marker -Force
    if ($item.Length -gt 128 -or $item.Attributes -band [IO.FileAttributes]::ReparsePoint) { return $false }
    try {
        $fd = [IO.File]::Open($marker, 'Open', 'Read', 'None')
        try {
            $buffer = [byte[]]::new($fd.Length)
            $n = $fd.Read($buffer,0,$buffer.Length)
            return $n -eq $buffer.Length -and [Text.Encoding]::UTF8.GetString($buffer) -ceq "cinema-test-v1/$($Directory.Name)"
        } finally { $fd.Dispose() }
    } catch [IO.IOException] { return $false }
}

# CoverReuse writes two known solid PNG fixtures through the real .img cache.
# Keep unrelated disk images protected, including files with matching sizes.
function Test-CinemaCoverFixture([IO.DirectoryInfo]$Root, [IO.FileInfo]$File) {
    if ($File.Name -cnotmatch '^[0-9A-F]{64}\.img$') { return $false }
    $relative = [IO.Path]::GetRelativePath($Root.FullName,$File.DirectoryName).Replace('\','/')
    if ($relative -cnotmatch '^CoverReuse-(hardware|software)-([1-9]|1[0-5])/cache/images$') { return $false }
    $marker = [IO.FileInfo]::new((Join-Path $File.Directory.Parent.Parent.FullName 'winui-qa.fixture'))
    if (!$marker.Exists -or $marker.Attributes -band [IO.FileAttributes]::ReparsePoint -or $marker.Length -ne 0) { return $false }
    $expected = switch ($File.Length) {
        2897 { '565E1B2A6C6BC75F20F9C40904CA7CA8D64CE8DF57CC30225959F268D3DBDF74' }
        4832 { 'BA6813870D0076BEED7F81C5CBB7F56BB9994E029097883B15CC04378A5821DE' }
        default { return $false }
    }
    return (Get-FileHash -LiteralPath $File.FullName -Algorithm SHA256).Hash -ceq $expected
}

function Remove-RunDirectory([string]$Path) {
    Assert-RunRoot
    $full = [IO.Path]::GetFullPath($Path)
    if ([IO.Path]::GetDirectoryName($full) -ne $script:area -or [IO.Path]::GetFileName($full) -cnotmatch $script:pattern) {
        throw 'Only a direct, marked run under artifacts/runs can be removed.'
    }
    $dir = Get-Item -LiteralPath $full -Force
    if (!$dir.PSIsContainer -or !(Test-RunDirectory $dir)) { throw 'Missing marker, unexpected path or active test.' }
    # Walk without following directory links. A failed check keeps the entire run.
    $stack = [Collections.Generic.Stack[IO.DirectoryInfo]]::new()
    $stack.Push($dir)
    while ($stack.Count -gt 0) {
        foreach ($entry in $stack.Pop().EnumerateFileSystemInfos()) {
            $scratch = $dir.Name.StartsWith('emulator-') -and $entry -is [IO.FileInfo] -and
                [IO.Path]::GetRelativePath($dir.FullName,$entry.FullName).Replace('\','/') -match '^temp/AndroidEmulator/TMP[0-9a-f]+\.tmp\.qcow2$'
            if ($entry.Attributes -band [IO.FileAttributes]::ReparsePoint) {
                throw "Refusing to follow a link in $($dir.Name)."
            }
            # LocalMediaArtwork uses .img even for the release suite's one-pixel
            # PNG. Match the exact test payload and cache location, never disk images.
            $artwork = $dir.Name.StartsWith('release-') -and $entry -is [IO.FileInfo] -and
                $entry.Length -eq 68 -and $entry.Name -cmatch '^local-[0-9a-f]{64}\.img$' -and
                [IO.Path]::GetRelativePath($dir.FullName,$entry.DirectoryName).Replace('\','/') -ceq 'profile/cache/images' -and
                (Get-FileHash -LiteralPath $entry.FullName -Algorithm SHA256).Hash -ceq 'B8E7D557B9C54C689CC4487E1F75C1EA1042B38154D0C440F6DD6665021386B1'
            if (!$scratch -and !$artwork -and $entry.Name -match '(^\.git$|\.(jks|keystore|p12|pfx|avd|qcow2|img)$)') {
                if ($entry -is [IO.FileInfo] -and (Test-CinemaCoverFixture $dir $entry)) { continue }
                throw "Refusing to delete unexpected entry in $($dir.Name)."
            }
            if ($entry -is [IO.DirectoryInfo]) { $stack.Push($entry) }
        }
    }
    if (Test-Path -LiteralPath (Join-Path $script:project '.git')) {
        $tracked = & git -C $script:project ls-files -- "artifacts/runs/$($dir.Name)"
        if ($LASTEXITCODE -ne 0 -or $tracked) { throw 'Cannot verify that the test directory is untracked.' }
    }
    if (!(Test-RunDirectory $dir)) { throw 'The test directory has changed.' }
    # Keep the marker until all output handles have closed. A locked file must not
    # turn the rest of a run into an unmarked orphan on Windows.
    foreach ($child in $dir.EnumerateFileSystemInfos()) {
        if ($child.Name -eq '.cinema-run') { continue }
        $target = [IO.Path]::GetFullPath($child.FullName)
        if ([IO.Path]::GetDirectoryName($target) -ne $dir.FullName -or
            $child.Attributes -band [IO.FileAttributes]::ReparsePoint) { throw 'Unexpected test output path.' }
        for ($attempt=0; ; $attempt++) {
            try {
                Remove-Item -LiteralPath $target -Recurse -Force -ErrorAction Stop
                break
            } catch [IO.IOException] {
                if ($attempt -ge 24) { throw }
                Start-Sleep -Milliseconds 200
            }
        }
    }
    if (!(Test-RunDirectory $dir)) { throw 'Test run changed before final cleanup.' }
    Remove-Item -LiteralPath (Join-Path $dir.FullName '.cinema-run') -Force
    [IO.Directory]::Delete($dir.FullName,$false)
}

function Close-CinemaTestRun {
    [CmdletBinding()]
    param([Parameter(Mandatory)]$Run)
    if ($Run.Lease -isnot [IO.FileStream] -or !$Run.Lease.CanWrite -or
        $Run.Lease.Name -ne (Join-Path $Run.Path '.cinema-run')) { throw 'Invalid test run handle.' }
    $Run.Lease.Dispose()
    Remove-RunDirectory $Run.Path
}

# Recover a specific failed run after the owner has exited. No wildcard,
# path, age inference or recursion over siblings is accepted here.
function Remove-CinemaTestRun {
    [CmdletBinding(SupportsShouldProcess)]
    param([Parameter(Mandatory)][string]$Name)
    if ($Name -cnotmatch $script:pattern) { throw 'An exact test run name is required.' }
    $path = Join-Path $script:area $Name
    if ($PSCmdlet.ShouldProcess($path, 'Remove one marked, inactive cinema test run')) {
        Remove-RunDirectory $path
    }
}

function Get-CinemaStaleRun {
    [CmdletBinding()]
    param([ValidateRange(1,3650)][int]$Days = 2)
    Assert-RunRoot
    if (!(Test-Path -LiteralPath $script:area)) { return }
    $before = [DateTime]::UtcNow.AddDays(-$Days)
    foreach ($dir in (Get-ChildItem -LiteralPath $script:area -Force -Directory)) {
        if ($dir.LastWriteTimeUtc -ge $before -or !(Test-RunDirectory $dir)) { continue }
        $recent = Get-ChildItem -LiteralPath $dir.FullName -Force -Recurse |
            Where-Object { $_.LastWriteTimeUtc -ge $before -or $_.Attributes -band [IO.FileAttributes]::ReparsePoint } |
            Select-Object -First 1
        if (!$recent) { $dir }
    }
}

function Clear-CinemaStaleRun {
    [CmdletBinding(SupportsShouldProcess)]
    param([ValidateRange(1,3650)][int]$Days = 2)
    foreach ($dir in (Get-CinemaStaleRun -Days $Days)) {
        if ($PSCmdlet.ShouldProcess($dir.FullName, 'Remove abandoned cinema test directory')) {
            Remove-RunDirectory $dir.FullName
        }
    }
}
Export-ModuleMember -Function New-CinemaTestRun,Close-CinemaTestRun,Get-CinemaStaleRun,Clear-CinemaStaleRun,Remove-CinemaTestRun
