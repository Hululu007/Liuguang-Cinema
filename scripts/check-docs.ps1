[CmdletBinding()]
param()
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$docs = Join-Path $root 'docs'
$expected = 'README.md','development.md','playback.md','repository-site-adaptation.md','design-guide.md','release.md'
$actual = @(Get-ChildItem -LiteralPath $docs -Filter '*.md' -File)
if (Compare-Object $expected $actual.Name) { throw 'Unexpected main documents under docs/' }
$files = @($actual) + @(Get-ChildItem -LiteralPath "$docs/项目经验" -File -Recurse -Filter '*.md') +
    @(Get-Item -LiteralPath "$root/AGENTS.md","$root/README.md","$root/THIRD_PARTY.md") +
    @(Get-ChildItem -LiteralPath "$docs/legal" -File -Filter '*.md') +
    @(Get-ChildItem -LiteralPath "$docs/releases" -Filter '*.md' -File)
& (Join-Path $PSScriptRoot 'sync-design-tokens.ps1')
$errors = @()
$props = [xml](Get-Content -LiteralPath "$root/Directory.Build.props" -Raw)
$version = [string]$props.Project.PropertyGroup.Version
$release = "releases/release-$version.md"
foreach ($index in "$root/README.md","$docs/README.md") {
    if (![IO.File]::ReadAllText($index).Contains($release)) {
        $errors += "Check the release link for $version in $index"
    }
}
if ($version -notmatch '^\d+\.\d+(\.\d+)?$' -or
    !(Test-Path -LiteralPath "$docs/$release" -PathType Leaf) -or
    !(Get-Content -LiteralPath "$docs/$release" -TotalCount 1).Contains("Windows $version")) {
    $errors += "Missing Windows $version release heading"
}
$count = 0
foreach ($file in ($files | Sort-Object FullName -Unique)) {
    $content = [IO.File]::ReadAllText($file.FullName)
    foreach ($link in [regex]::Matches($content, '\]\((?![a-zA-Z]+:|#|/)([^)#]+)(?:#[^)]*)?\)')) {
        $path = [Uri]::UnescapeDataString($link.Groups[1].Value)
        $target = [IO.Path]::GetFullPath($path, $file.DirectoryName)
        if (!(Test-Path -LiteralPath $target)) { $errors += "$($file.Name) -> $path" }
        $count++
    }
}
if ($errors) { throw ($errors -join [Environment]::NewLine) }
"PASS Windows $version, 6 main documents, $count local link targets"
