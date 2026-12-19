#requires -Version 7.2
[CmdletBinding()]
param([Parameter(Mandatory)][string] $AppDirectory, [switch] $RequireVlcCache)
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$app = (Get-Item -LiteralPath $AppDirectory).FullName

if (!(Test-Path -LiteralPath (Join-Path $app 'libvlc/win-x64/plugins/audio_filter/libspeex_resampler_plugin.dll') -PathType Leaf)) {
    throw 'Missing Speex audio resampler.'
}

$plugins = Join-Path $app 'libvlc/win-x64/plugins'
$cache = Join-Path $plugins 'plugins.dat'
if ($RequireVlcCache -or (Test-Path -LiteralPath $cache -PathType Leaf)) {
    $index = [Text.Encoding]::UTF8.GetString([IO.File]::ReadAllBytes($cache))
    $files = @(Get-ChildItem -LiteralPath $plugins -Recurse -File -Filter '*_plugin.dll')
    foreach ($dll in $files) {
        $name = [IO.Path]::GetRelativePath($plugins, $dll.FullName)
        if (!$index.Contains($name, [StringComparison]::Ordinal)) {
            throw "LibVLC cache does not include $name"
        }
    }
    if ($index.Contains($plugins, [StringComparison]::OrdinalIgnoreCase)) {
        throw 'LibVLC cache contains a build-machine path.'
    }
    Write-Host "LibVLC cache lists $($files.Count) bundled plugins."
}

# Read metadata without loading a self-contained application into PowerShell.
$stream = [IO.File]::OpenRead((Join-Path $app 'TV.dll'))
try {
    $reader = [System.Reflection.PortableExecutable.PEReader]::new($stream)
    $metadata = [System.Reflection.Metadata.PEReaderExtensions]::GetMetadataReader($reader)
    foreach ($handle in $metadata.TypeDefinitions) {
        $type = $metadata.GetTypeDefinition($handle)
        if ($metadata.GetString($type.Name) -eq 'WindowPlaybackAudio') {
            throw 'WinUIPlaybackQA is enabled. Rebuild a normal Release before packaging.'
        }
    }
    $resources = foreach ($handle in $metadata.ManifestResources) {
        $metadata.GetString($metadata.GetManifestResource($handle).Name)
    }
    foreach ($name in 'TV.Legal.Agreement', 'TV.Legal.Disclaimer', 'TV.Legal.License', 'TV.Legal.ThirdParty', 'TV.Search.Mandarin', 'TV.WidgetBridge.js', 'TV.RepoPacks.Manifest',
        'TV.Cast.Sender.html', 'TV.Cast.Receiver.html') {
        if ($resources -cnotcontains $name) { throw "Missing embedded asset $name" }
    }
    $widgets = @(Get-ChildItem (Join-Path $root 'src/TV/Assets/Widgets') -Filter '*.js' -File)
    if ($widgets.Count -lt 6) { throw 'The built-in widget collection is incomplete.' }
    foreach ($script in $widgets) {
        if ($resources -cnotcontains "TV.Widgets.$($script.Name)") { throw "Missing built-in widget $($script.Name)" }
    }
} finally {
    if ($reader) { $reader.Dispose() }
    $stream.Dispose()
}

$scenes = @(Get-ChildItem (Join-Path $root 'src/TV/Assets/Scenes') -Filter '*.svg' -File)
if ($scenes.Count -lt 6) { throw 'Missing poster illustrations.' }
$fontDirectory = Join-Path $app 'Assets/Fonts'
$fonts = @(Get-ChildItem -LiteralPath $fontDirectory -File | Where-Object { $_.Extension -in '.ttf', '.otf', '.ttc', '.woff', '.woff2' })
if ($fonts.Count -ne 1 -or $fonts[0].Name -ne 'MiSansVF.ttf') { throw 'Only MiSans VF should be bundled.' }
$files = @('Cinema/Collection.jpg', 'Cinema/Spotlight.jpg', 'Fonts/MiSansVF.ttf', 'Fonts/MiSans-license.pdf', 'Fonts/NOTICE.txt')
$files += @($scenes | ForEach-Object { "Scenes/$($_.Name)" })
foreach ($relative in $files) {
    $file = Join-Path $app "Assets/$relative"
    $source = Join-Path $root "src/TV/Assets/$relative"
    if ((Get-FileHash -LiteralPath $file).Hash -ne (Get-FileHash -LiteralPath $source).Hash) {
        throw "Mismatched asset $relative"
    }
}
Write-Host "Verified release entry points, embedded notices, $($widgets.Count) widgets, $($scenes.Count) illustrations and MiSans VF."
