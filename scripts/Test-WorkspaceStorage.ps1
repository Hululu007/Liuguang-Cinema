#requires -Version 7.2
[CmdletBinding()]
param()
$ErrorActionPreference = 'Stop'
Import-Module "$PSScriptRoot/WorkspaceStorage.psm1" -Force
$project = Split-Path -Parent $PSScriptRoot
$oldRoot = $env:TV_DATA_ROOT
$scratch = New-CinemaTestRun -Purpose storage-test
$marker = Join-Path $scratch.Path '.cinema-run'
$stamp = [DateTime]::UtcNow.AddDays(-7)
function Assert-StaleState([bool]$Expected) {
    [IO.Directory]::SetLastWriteTimeUtc($scratch.Path,$stamp)
    $found = @(Get-CinemaStaleRun -Days 2 | Where-Object FullName -EQ $scratch.Path)
    if (($found.Count -eq 1) -ne $Expected) { throw "Unexpected abandoned-test result, expected $Expected." }
}
try {
    $env:TV_DATA_ROOT = $scratch.Path
    Assert-StaleState $false
    $scratch.Lease.Dispose()
    $savedMarker = [IO.File]::ReadAllBytes($marker)
    try {
        [IO.File]::WriteAllText($marker,'not-a-run')
        [IO.File]::SetLastWriteTimeUtc($marker,$stamp)
        Assert-StaleState $false
    } finally { [IO.File]::WriteAllBytes($marker,$savedMarker) }
    [IO.File]::SetLastWriteTimeUtc($marker,$stamp)
    Assert-StaleState $true
    [IO.File]::WriteAllText((Join-Path $scratch.Path 'active.txt'),'recent')
    Assert-StaleState $false

    $scratch.Lease = [IO.File]::Open($marker,'Open','ReadWrite','None')
    $mediaCache = Join-Path $project 'Android/qa/FixtureCache.ps1'
    if (Test-Path -LiteralPath $mediaCache -PathType Leaf) {
        . $mediaCache
        $state = @{ builds=0 }
        $options = @{
            Directory=$scratch.Path
            Key='sample'
            RequiredFiles=@('sample.mp4','sample.m3u8')
            SegmentPattern='^v240_\d+\.ts$'
            Fingerprint='v1'
            Generate={
                $state.builds++
                foreach ($f in @('sample.mp4','sample.m3u8','v240_000.ts')) {
                    [IO.File]::WriteAllText((Join-Path $scratch.Path $f),'aaaa')
                }
            }
        }
        Invoke-CachedFixture @options
        Invoke-CachedFixture @options
        if ($state.builds -ne 1) { throw 'Recompiled unchanged media.' }
        [IO.File]::WriteAllText((Join-Path $scratch.Path 'v240_000.ts'),'bbbb')
        Invoke-CachedFixture @options
        if ($state.builds -ne 2) { throw 'Segment corruption missed.' }
        $options.Fingerprint = 'v2'
        Invoke-CachedFixture @options
        if ($state.builds -ne 3) { throw 'Encoder or argument change missed.' }
        Invoke-CachedFixture @options -Force
        if ($state.builds -ne 4) { throw 'Force ignored.' }
    }
} finally {
    $env:TV_DATA_ROOT = $oldRoot
    if (!$scratch.Lease.CanWrite) { $scratch.Lease = [IO.File]::Open($marker,'Open','ReadWrite','None') }
    Close-CinemaTestRun -Run $scratch
}
if (Test-Path -LiteralPath $scratch.Path) { throw 'Unexpected test workspace after cleanup.' }
$artRun = New-CinemaTestRun -Purpose release
$name = Split-Path -Leaf $artRun.Path
$dir = New-Item -ItemType Directory -Path (Join-Path $artRun.Path 'profile/cache/images') -Force
$img = Join-Path $dir.FullName ('local-' + ('a' * 64) + '.img')
try {
    $refused = $false
    try { Remove-CinemaTestRun -Name $name } catch { $refused = $_.Exception.Message -match 'active test' }
    if (!$refused) { throw 'Active run removed or not recognized.' }
    $artRun.Lease.Dispose()
    [IO.File]::WriteAllBytes($img, [byte[]]::new(68))
    $refused = $false
    try { Remove-CinemaTestRun -Name $name } catch { $refused = $_.Exception.Message -match 'unexpected entry' }
    if (!$refused -or !(Test-Path -LiteralPath $img)) { throw 'Unknown disk image was not protected.' }
    [IO.File]::WriteAllBytes($img,[Convert]::FromBase64String('iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+/2ZsAAAAASUVORK5CYII='))
    # Matching the scenario, name and size does not prove this is a synthetic cover.
    $scene = Join-Path $artRun.Path 'CoverReuse-hardware-1'
    $cache = [IO.Directory]::CreateDirectory((Join-Path $scene 'cache/images'))
    [IO.File]::WriteAllBytes((Join-Path $scene 'winui-qa.fixture'),[byte[]]::new(0))
    $unknown = Join-Path $cache.FullName (('B' * 64) + '.img')
    foreach ($size in 2897,4832) {
        [IO.File]::WriteAllBytes($unknown,[byte[]]::new($size))
        $refused = $false
        try { Remove-CinemaTestRun -Name $name } catch { $refused = $_.Exception.Message -match 'unexpected entry' }
        if (!$refused -or !(Test-Path -LiteralPath $unknown)) { throw "Unknown $size-byte image was not protected." }
    }
    [IO.File]::Delete($unknown)
    Remove-CinemaTestRun -Name $name
    if (Test-Path -LiteralPath $artRun.Path) { throw 'The known release artwork was not reclaimed.' }
} finally { $artRun.Lease.Dispose() }
'PASS Workspace leases, marker validation, aging, available fixture caches, protected images and test cleanup'
