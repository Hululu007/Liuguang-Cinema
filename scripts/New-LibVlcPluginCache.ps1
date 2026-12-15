#requires -Version 7.2
# Run in a short-lived pwsh process on the final, trimmed Windows publish tree.
# Loading libvlc in the packager itself keeps DLLs locked during cleanup.
[CmdletBinding()]
param([Parameter(Mandatory)][string] $AppDirectory)
$ErrorActionPreference = 'Stop'

$app = (Get-Item -LiteralPath $AppDirectory).FullName
$artifacts = (Get-Item -LiteralPath (Join-Path (Split-Path -Parent $PSScriptRoot) 'artifacts')).FullName.TrimEnd('\') + '\'
if (!$app.StartsWith($artifacts, [StringComparison]::OrdinalIgnoreCase) -or
    !(Test-Path -LiteralPath (Join-Path $app 'TV.dll') -PathType Leaf)) {
    throw 'Expected a TV build under artifacts.'
}
$vlc = Join-Path $app 'libvlc/win-x64'
$plugins = Join-Path $vlc 'plugins'
$cache = Join-Path $plugins 'plugins.dat'
if (!(Test-Path -LiteralPath (Join-Path $vlc 'libvlc.dll') -PathType Leaf) -or
    !(Test-Path -LiteralPath $plugins -PathType Container) -or (Test-Path -LiteralPath $cache)) {
    throw 'Expected a fresh bundled x64 plugin tree without a pre-existing cache.'
}

# libvlc enumerates the adjacent plugins directory itself. Do not index any
# optional developer directories, load a media item or open an audio endpoint.
$env:VLC_PLUGIN_PATH = $null
[void][Reflection.Assembly]::LoadFrom((Join-Path $app 'LibVLCSharp.dll'))
[LibVLCSharp.Shared.Core]::Initialize($vlc)
$engine = [LibVLCSharp.Shared.LibVLC]::new([string[]]@(
    '--reset-plugins-cache', '--ignore-config', '--no-audio', '--aout=dummy', '--no-video',
    '--no-lua', '--no-metadata-network-access', '--no-stats'
))
try { $version = $engine.Version } finally { $engine.Dispose() }
if (!(Test-Path -LiteralPath $cache -PathType Leaf)) { throw 'LibVLC did not generate the plugin cache.' }
Write-Host "LibVLC $version plugin cache created ($((Get-Item -LiteralPath $cache).Length) bytes)."
