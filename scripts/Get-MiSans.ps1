#requires -Version 7.2
[CmdletBinding()]
param(
    [string] $Archive,
    [string] $License,
    [string] $Destination = (Join-Path $PSScriptRoot '../src/TV/Assets/Fonts')
)
$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'
$fontHash = '0DDEF90648998900175CFDCA9A6F087A2544C182F130B0AD4F7E94A03A115E79'
$licenseHash = '4A93A27CD2BD81B3B5ECFD0A853144A876FA26938A93A68443C67D74172FCB86'
$folder = [IO.Directory]::CreateDirectory([IO.Path]::GetFullPath($Destination)).FullName
$fontFile = Join-Path $folder 'MiSansVF.ttf'
$terms = Join-Path $folder 'MiSans-license.pdf'
$job = [Guid]::NewGuid().ToString('N')
$tempArchive = Join-Path $folder ".$job.zip"
$tempFont = Join-Path $folder ".$job.ttf"
$tempTerms = Join-Path $folder ".$job.pdf"
function Confirm-ResourceHash([string]$Path, [string]$Hash) {
    if (-not (Test-Path -LiteralPath $Path -PathType Leaf)) { return $false }
    return (Get-FileHash -LiteralPath $Path -Algorithm SHA256).Hash -eq $Hash
}
try {
    if (-not (Confirm-ResourceHash $terms $licenseHash)) {
        if ($License) {
            Copy-Item -LiteralPath $License -Destination $tempTerms
        } else {
            Invoke-WebRequest -Uri 'https://hyperos.mi.com/font-download/MiSans%E5%AD%97%E4%BD%93%E7%9F%A5%E8%AF%86%E4%BA%A7%E6%9D%83%E8%AE%B8%E5%8F%AF%E5%8D%8F%E8%AE%AE.pdf' -OutFile $tempTerms -TimeoutSec 90 -MaximumRetryCount 2
        }
        if (-not (Confirm-ResourceHash $tempTerms $licenseHash)) { throw 'MiSans 许可文件与受检版本不符，请重新核对小米授权。' }
        [IO.File]::Move($tempTerms, $terms, $true)
    }
    if (-not (Confirm-ResourceHash $fontFile $fontHash)) {
        if (-not $Archive) {
            Invoke-WebRequest -Uri 'https://hyperos.mi.com/font-download/MiSans.zip' -OutFile $tempArchive -TimeoutSec 360 -MaximumRetryCount 2
            $Archive = $tempArchive
        }
        $zip = [IO.Compression.ZipFile]::OpenRead((Resolve-Path -LiteralPath $Archive).Path)
        try {
            $entry = $zip.GetEntry('MiSans/可变字体/MiSansVF.ttf')
            if (-not $entry -or $entry.Length -ne 20093424) { throw '官方包不含预期的 MiSans VF 4.009。' }
            [IO.Compression.ZipFileExtensions]::ExtractToFile($entry, $tempFont, $false)
        }
        finally { $zip.Dispose() }
        if (-not (Confirm-ResourceHash $tempFont $fontHash)) { throw 'MiSans 字体哈希校验失败。' }
        [IO.File]::Move($tempFont, $fontFile, $true)
    }
    Write-Output 'MiSans VF 4.009 and license verified.'
}
finally {
    foreach ($file in @($tempTerms, $tempFont, $tempArchive)) {
        if (Test-Path -LiteralPath $file -PathType Leaf) { Remove-Item -LiteralPath $file -Force }
    }
}
