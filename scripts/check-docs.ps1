[CmdletBinding()]
param()
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$docs = Join-Path $root 'docs'
$expected = 'README.md','development.md','playback.md','repository-site-adaptation.md','design-guide.md','release.md'
$actual = @(Get-ChildItem -LiteralPath $docs -Filter '*.md' -File)
if (Compare-Object $expected $actual.Name) { throw 'Unexpected main documents under docs/' }
$files = @($actual) + @(Get-ChildItem -LiteralPath "$docs/项目经验" -File -Recurse -Filter '*.md') +
    @(Get-Item -LiteralPath "$root/AGENTS.md","$root/README.md","$docs/项目经验/README.md") +
    @(Get-ChildItem -LiteralPath "$docs/legal" -File -Filter '*.md') +
    @(Get-ChildItem -LiteralPath "$docs/releases" -Filter '*.md' -File)
& (Join-Path $PSScriptRoot 'sync-design-tokens.ps1')
$errors = @()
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
"PASS 6 main documents, $count local link targets"
