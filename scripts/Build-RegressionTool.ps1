#requires -Version 7.2
[CmdletBinding()]
param(
    [Parameter(Mandatory)][ValidateSet('release','site-probe','playback-stress','pack-smoke')][string]$Tool,
    [Parameter(Mandatory)][string]$Dotnet,
    [Parameter(Mandatory)][string]$Compiler,
    [Parameter(Mandatory)][string]$ResponseFile,
    [Parameter(Mandatory)][string]$OutputFile
)
$ErrorActionPreference = 'Stop'
$project = Split-Path -Parent $PSScriptRoot
$cache = Join-Path $project '.tools/qa-build'
foreach ($directory in @((Join-Path $project '.tools'), $cache)) {
    $item = [IO.Directory]::CreateDirectory($directory)
    if ($item.Attributes -band [IO.FileAttributes]::ReparsePoint) { throw "Unexpected cache path: $directory" }
}
$cacheFile = Join-Path $cache "$Tool.dll"
$meta = Join-Path $cache "$Tool.sha256"
$mutex = Join-Path $cache "$Tool.lock"
$Compiler = (Get-Item -LiteralPath $Compiler).FullName
$OutputFile = [IO.Path]::GetFullPath($OutputFile)
$ResponseFile = (Get-Item -LiteralPath $ResponseFile).FullName
if (Test-Path -LiteralPath $OutputFile) { throw 'Supply a new, isolated compilation target.' }
foreach ($path in @($cacheFile,$meta,$mutex)) {
    if ((Test-Path -LiteralPath $path) -and
        ((Get-Item -LiteralPath $path -Force).Attributes -band [IO.FileAttributes]::ReparsePoint)) {
        throw 'Unexpected link in compiler cache.'
    }
}

function Get-ToolFingerprint {
    $inputs = [Collections.Generic.List[string]]::new()
    $inputs.Add('v1/' + [IO.Path]::GetFileName($OutputFile))
    $compilerPath = Split-Path -Parent $Compiler
    foreach ($part in @($Compiler,"$compilerPath/Microsoft.CodeAnalysis.dll","$compilerPath/Microsoft.CodeAnalysis.CSharp.dll")) {
        $inputs.Add($part)
        $inputs.Add((Get-FileHash -LiteralPath $part).Hash)
    }
    $seen = 0
    foreach ($line in [IO.File]::ReadAllLines($ResponseFile)) {
        if ($line -match '^/out:"([^"]+)"$') {
            if ([IO.Path]::GetFullPath($Matches[1]) -ne $OutputFile) { throw 'Unexpected compiler output.' }
            $seen++
            continue
        }
        $inputs.Add($line)
        if ($line -match '^(?:/reference:)?"([^"]+\.(cs|dll))"$') {
            $inputs.Add((Get-FileHash -LiteralPath $Matches[1]).Hash)
        } elseif ($line -notin @('/nologo','/target:exe','/nullable:enable','/langversion:latest')) {
            throw 'New compiler argument requires an explicit fingerprint rule.'
        }
    }
    if ($seen -ne 1) { throw 'Missing or repeated compiler output.' }
    [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData(
        [Text.Encoding]::UTF8.GetBytes([string]::Join([char]0,$inputs))))
}

$end = [DateTime]::UtcNow.AddSeconds(90)
while ($true) {
    try { $lease = [IO.File]::Open($mutex,'OpenOrCreate','ReadWrite','None'); break }
    catch [IO.IOException] {
        if ([DateTime]::UtcNow -ge $end) { throw }
        Start-Sleep -Milliseconds 200
    }
}
try {
    $key = Get-ToolFingerprint
    if ([IO.File]::Exists($meta) -and [IO.File]::Exists($cacheFile)) {
        $record = [IO.File]::ReadAllLines($meta)
        if ($record.Length -eq 2 -and $record[0] -ceq $key -and
            (Get-FileHash -LiteralPath $cacheFile).Hash -ceq $record[1]) {
            [IO.File]::Copy($cacheFile,$OutputFile,$false)
            Write-Verbose "Reused $Tool binary. All inputs and outputs verified."
            return
        }
    }
    & $Dotnet $Compiler /noconfig "@$ResponseFile"
    if ($LASTEXITCODE -ne 0) { throw "Failed to compile $Tool ($LASTEXITCODE)." }
    if ((Get-ToolFingerprint) -cne $key) { throw 'Inputs changed during compilation. Run the check again.' }
    # A fixed-size slot per tool. A partial write cannot be a hit without the matching digest.
    $digest = (Get-FileHash -LiteralPath $OutputFile).Hash
    [IO.File]::Copy($OutputFile,$cacheFile,$true)
    [IO.File]::WriteAllLines($meta,[string[]]@($key,$digest))
    Write-Verbose "Built $Tool binary."
} finally { $lease.Dispose() }
