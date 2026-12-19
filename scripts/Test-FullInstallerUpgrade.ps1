[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$InstallerPath,
    [Parameter(Mandatory)][string]$BaseInstallerPath,
    [Parameter(Mandatory)][string]$TargetPortableZip,
    [Parameter(Mandatory)][string]$OutputDirectory,
    [string]$PythonPath,
    [switch]$PortableOnly,
    [switch]$KeepArtifacts
)

$ErrorActionPreference = 'Stop'
$root = (New-Item -ItemType Directory -Force -Path (Join-Path $OutputDirectory ([guid]::NewGuid().ToString('N')))).FullName
$setup = (Resolve-Path -LiteralPath $InstallerPath).Path
$baseSetup = (Resolve-Path -LiteralPath $BaseInstallerPath).Path
$expected = Join-Path $root 'expected'
Expand-Archive -LiteralPath (Resolve-Path -LiteralPath $TargetPortableZip).Path -DestinationPath $expected
$expectedHashes = @{}
Get-ChildItem -LiteralPath $expected -Recurse -File | ForEach-Object {
    $expectedHashes[$_.FullName.Substring($expected.Length + 1)] = (Get-FileHash -LiteralPath $_.FullName).Hash
}
if (-not $expectedHashes.ContainsKey('libvlc\win-x64\hrtfs\dodeca_and_7channel_3DSL_HRTF.sofa')) {
    throw 'The target portable package is missing the LibVLC HRTF data file.'
}

. (Join-Path $PSScriptRoot 'InstallerTestRegistry.ps1')
$snapshot = New-InstallerSnapshot $root $PortableOnly.IsPresent
$previousRoot = $env:TV_DATA_ROOT
$env:TV_DATA_ROOT = Join-Path $root 'profile'

$processes = [Collections.Generic.List[Diagnostics.Process]]::new()
function Invoke-Setup([string]$Path, [string]$Destination, [string]$Name, [switch]$AllowClose) {
    $log = Join-Path $root "$Name.log"
    $arguments = @('/VERYSILENT', '/SUPPRESSMSGBOXES', '/NORESTART', '/NOICONS', '/MERGETASKS="!desktopicon"', '/LOGCLOSEAPPLICATIONS',
        "/DIR=`"$Destination`"", "/LOG=`"$log`"")
    # Only the two controlled process fixtures should ask Restart Manager to close a process.
    $arguments += if ($AllowClose) { '/CLOSEAPPLICATIONS' } else { '/NOCLOSEAPPLICATIONS' }
    if ($PortableOnly) { $arguments += @('/PORTABLE', '/NORELAUNCH') }
    $process = Start-Process -FilePath $Path -ArgumentList $arguments -WindowStyle Hidden -PassThru
    if (-not $process.WaitForExit(180000)) {
        $process.Kill($true)
        throw "$Name timed out. $log"
    }
    if ($process.ExitCode -ne 0) {
        # Callers discard successful output. Keep the failure useful even after a disposable run is closed.
        $details = 'No setup log.'
        if (Test-Path -LiteralPath $log -PathType Leaf) {
            $tail = @(Get-Content -LiteralPath $log -Tail 64 -ErrorAction SilentlyContinue)
            $lastFile = $tail | Select-String -Pattern 'Dest filename: (.+)$' | Select-Object -Last 1
            $details = if ($lastFile) { 'Last file: ' + [IO.Path]::GetFileName($lastFile.Matches[0].Groups[1].Value) + '.' } else { '' }
            if ($AllowClose -and -not (Select-String -LiteralPath $log -SimpleMatch 'Calling RestartManager' -Quiet -ErrorAction SilentlyContinue)) {
                $details += ' No RestartManager lookup logged. Check the TEMP and TMP inherited by Setup.'
            }
        }
        throw "$Name exited with code $($process.ExitCode). $details $log"
    }
    return $log
}

function Assert-Target([string]$Destination, [bool]$Installed) {
    foreach ($relative in $expectedHashes.Keys) {
        $path = Join-Path $Destination $relative
        if (-not (Test-Path -LiteralPath $path -PathType Leaf)) { throw "Missing installed file: $relative" }
        if ((Get-FileHash -LiteralPath $path).Hash -ne $expectedHashes[$relative]) { throw "Installed file differs: $relative" }
    }
    if ((Test-Path -LiteralPath (Join-Path $Destination 'unins000.exe')) -ne ($Installed -and -not $PortableOnly)) {
        throw "Unexpected installation type at $Destination"
    }
}

function Start-TestApp([string]$Destination, [string]$Profile) {
    $start = [Diagnostics.ProcessStartInfo]::new((Join-Path $Destination 'TV.exe'))
    $start.WorkingDirectory = $Destination
    $start.WindowStyle = [Diagnostics.ProcessWindowStyle]::Hidden
    $start.UseShellExecute = $false
    $start.Environment['TV_DATA_ROOT'] = $Profile
    $process = [Diagnostics.Process]::Start($start)
    $processes.Add($process)
    $log = Join-Path $Profile 'diagnostic.log'
    $deadline = [DateTime]::UtcNow.AddSeconds(30)
    while ([DateTime]::UtcNow -lt $deadline) {
        if ($process.HasExited) { throw "The test app exited early: $($process.ExitCode)" }
        if (Test-Path -LiteralPath $log) {
            $content = Get-Content -LiteralPath $log -Raw -ErrorAction SilentlyContinue
            if ($content -and $content.Contains('Window activated')) { return $process }
        }
        Start-Sleep -Milliseconds 100
    }
    throw 'The test app did not activate its window.'
}

function Start-FileLock([string]$Path, [string]$Name) {
    $ready = Join-Path $root "$Name.ready"
    $start = [Diagnostics.ProcessStartInfo]::new((Get-Command pwsh).Source)
    $start.UseShellExecute = $false
    $start.CreateNoWindow = $true
    $start.ArgumentList.Add('-NoProfile')
    $start.ArgumentList.Add('-Command')
    $start.ArgumentList.Add('$s=[IO.File]::Open($env:TV_TEST_LOCK,[IO.FileMode]::Open,[IO.FileAccess]::ReadWrite,[IO.FileShare]::None); [IO.File]::WriteAllText($env:TV_TEST_READY,$PID); Start-Sleep -Seconds 180')
    $start.Environment['TV_TEST_LOCK'] = $Path
    $start.Environment['TV_TEST_READY'] = $ready
    $process = [Diagnostics.Process]::Start($start)
    $processes.Add($process)
    $deadline = [DateTime]::UtcNow.AddSeconds(10)
    while (-not (Test-Path -LiteralPath $ready)) {
        if ($process.HasExited) { throw "The file-lock helper exited: $($process.ExitCode)" }
        if ([DateTime]::UtcNow -gt $deadline) { throw "The file-lock helper did not lock $Path" }
        Start-Sleep -Milliseconds 50
    }
    return $process
}

$passed = $false
try {
    $clean = Join-Path $root '全新 中文'
    Invoke-Setup $setup $clean 'clean' | Out-Null
    Assert-Target $clean $true
    Invoke-Setup $setup $clean 'repeat' | Out-Null
    Assert-Target $clean $true
    Write-Output 'PASS clean and repeated full installation with every file hash matched'

    $idle = Join-Path $root '无进程 覆盖'
    Invoke-Setup $baseSetup $idle 'base-idle' | Out-Null
    $userFile = Join-Path $idle 'user-created.txt'
    [IO.File]::WriteAllText($userFile,'保留用户文件')
    $userHash = (Get-FileHash -LiteralPath $userFile).Hash
    $obsolete = Join-Path $idle 'legacy-obsolete.dll'
    [IO.File]::WriteAllText($obsolete, 'old')
    $obsoleteHash = (Get-FileHash -LiteralPath $obsolete).Hash.ToLowerInvariant()
    Add-Content -LiteralPath (Join-Path $idle 'install-manifest.txt') -Value "$obsoleteHash|3|legacy-obsolete.dll" -Encoding utf8
    Invoke-Setup $setup $idle 'target-idle' | Out-Null
    Assert-Target $idle $true
    if (Test-Path -LiteralPath $obsolete) { throw 'The full installer left an obsolete manifest file.' }
    if ((Get-FileHash -LiteralPath $userFile).Hash -ne $userHash) { throw 'An unmanaged file changed.' }
    Write-Output 'PASS idle full upgrade removed obsolete files and preserved unmanaged files'

    $running = Join-Path $root '托盘 运行覆盖'
    Invoke-Setup $baseSetup $running 'base-running' | Out-Null
    $profile = Join-Path $root '运行 profile'
    [IO.Directory]::CreateDirectory($profile) | Out-Null
    $python = if ($PythonPath) { (Resolve-Path -LiteralPath $PythonPath).Path } else { (Get-Command py -ErrorAction SilentlyContinue).Source }
    if (-not $python) { $python = (Get-Command python -ErrorAction Stop).Source }
    & $python -c "import sqlite3,sys; db=sqlite3.connect(sys.argv[1]); db.execute('CREATE TABLE settings (key TEXT PRIMARY KEY, value TEXT NOT NULL)'); db.executemany('INSERT INTO settings VALUES (?,?)', [('ui.closeBehavior','1'),('ui.minimizeToTray','true'),('installer-fixture','keep')]); db.commit(); db.close()" (Join-Path $profile 'tv.db')
    if ($LASTEXITCODE -ne 0) { throw 'Could not prepare the isolated test settings.' }
    $app = Start-TestApp $running $profile
    Start-Sleep -Seconds 2
    [void]$app.CloseMainWindow()
    Start-Sleep -Seconds 2
    if ($app.HasExited) { throw 'The tray-preference app exited before the installer could close it.' }
    Invoke-Setup $setup $running 'target-running' -AllowClose | Out-Null
    if (-not $app.WaitForExit(15000)) { throw 'The running old app survived the full upgrade.' }
    $saved = & $python -c "import sqlite3,sys; db=sqlite3.connect(sys.argv[1]); print(db.execute('SELECT value FROM settings WHERE key=`"installer-fixture`"').fetchone()[0]); db.close()" (Join-Path $profile 'tv.db')
    if ($LASTEXITCODE -ne 0 -or ([string]$saved).Trim() -ne 'keep') { throw 'The full upgrade did not preserve isolated user settings.' }
    Assert-Target $running $true
    Write-Output 'PASS full upgrade closes a tray-preference old app and preserves settings'

    $locked = Join-Path $root '独立 DLL 占用'
    Invoke-Setup $baseSetup $locked 'base-locked' | Out-Null
    $lock = Start-FileLock (Join-Path $locked 'clrjit.dll') 'automatic-close'
    Invoke-Setup $setup $locked 'target-locked' -AllowClose | Out-Null
    if (-not $lock.HasExited) { throw 'Restart Manager did not close the process locking clrjit.dll.' }
    Assert-Target $locked $true
    Write-Output 'PASS clrjit.dll lock is detected, its owner is closed, and replacement succeeds'

    $before = (Get-FileHash -LiteralPath (Join-Path $locked 'clrjit.dll')).Hash
    $lock = Start-FileLock (Join-Path $locked 'clrjit.dll') 'no-close'
    $failed = $false
    try { Invoke-Setup $setup $locked 'target-no-close' | Out-Null }
    catch { $failed = $true }
    if (-not $failed) { throw 'The /NOCLOSEAPPLICATIONS negative test unexpectedly installed.' }
    if (-not $lock.HasExited) { $lock.Kill($true); $lock.WaitForExit(5000) }
    if ((Get-FileHash -LiteralPath (Join-Path $locked 'clrjit.dll')).Hash -ne $before) { throw 'The negative test modified the locked payload.' }
    $negativeLog = [string](Get-Content -LiteralPath (Join-Path $root 'target-no-close.log') -Raw -ErrorAction SilentlyContinue)
    if (-not $negativeLog.Contains('clrjit.dll') -or $negativeLog.Contains('DeleteFile')) {
        throw 'The installer did not stop at the explicit preflight error before copying.'
    }
    Assert-Target $locked $true
    Write-Output 'PASS persistent lock fails before copying and leaves the existing installation intact'
    $passed = $true
}
finally {
    foreach ($process in $processes) {
        try {
            if (-not $process.HasExited) { $process.Kill($true); [void]$process.WaitForExit(5000) }
        } catch { Write-Warning "Could not stop a test process: $($_.Exception.Message)" }
        finally { $process.Dispose() }
    }
    $env:TV_DATA_ROOT = $previousRoot
    Complete-InstallerSnapshot $snapshot
    if ($passed -and -not $KeepArtifacts) {
        Remove-InstallerTestDirectory $root $OutputDirectory
    }
}
