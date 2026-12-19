#requires -Version 7.2
[CmdletBinding(SupportsShouldProcess)]
param(
    [ValidateRange(1,3650)][int]$OlderThanDays = 2,
    [switch]$Clean
)
$ErrorActionPreference = 'Stop'
Import-Module "$PSScriptRoot/WorkspaceStorage.psm1" -Force
$root = Split-Path -Parent $PSScriptRoot
# Logical workspace totals can change independently of actual disk space.
# Report the system-managed page file separately, never as a cleanup candidate.
$volume = [IO.DriveInfo]::new([IO.Path]::GetPathRoot($root))
if ($volume.IsReady) {
    Write-Host ('项目盘 {0} 可用空间 {1:N2} GiB' -f $volume.Name,($volume.AvailableFreeSpace / 1GB))
    if ($IsWindows) {
        $pageFile = Get-Item -LiteralPath (Join-Path $volume.Name 'pagefile.sys') -Force -ErrorAction SilentlyContinue
        if ($pageFile) {
            Write-Host ('同盘 Windows 分页文件 {0:N2} GiB，不计入项目或清理范围。' -f ($pageFile.Length / 1GB))
        }
    }
}
$scan = [IO.EnumerationOptions]::new()
$scan.RecurseSubdirectories = $true
$scan.AttributesToSkip = [IO.FileAttributes]::ReparsePoint
$scan.IgnoreInaccessible = $true
# Count logical bytes from metadata only. VM images can be sparse and files can be hard-linked.
$categories = [ordered]@{
    '工具与环境' = @('.dotnet','.tools/android','.tools/ffmpeg-qa','.tools/.store')
    '包与编译缓存' = @('.tools/nuget-packages','.tools/nuget-http','.tools/gradle-home','.tools/qa-build',
        'Android/.gradle','Android/.kotlin','Android/build/source-cache')
    '本地构建' = @('src/TV/bin','src/TV/obj','engine/catvod/target','Android/app/build','installer/Output')
    '样片和测试工作区' = @('.tools/fixtures','Android/qa-private','artifacts/runs')
    '发布归档' = @('artifacts/installers','Android/build/release-*')
}
$groups = @{}
foreach ($pair in $categories.GetEnumerator()) {
    foreach ($pattern in $pair.Value) { $groups[$pattern] = $pair.Key }
}
function Get-StorageRow([IO.FileSystemInfo]$Item) {
    if ($Item.Attributes -band [IO.FileAttributes]::ReparsePoint) { return }
    $relative = [IO.Path]::GetRelativePath($root,$Item.FullName).Replace('\','/')
    $key = $groups.Keys | Where-Object { $relative -like $_ } | Select-Object -First 1
    $group = if ($key) { $groups[$key] } else { '源码及其他' }
    if (!$key -and $Item -is [IO.DirectoryInfo] -and $relative -in @('.tools','artifacts','src','src/TV','installer',
            'engine','engine/catvod','Android','Android/app','Android/build')) {
        foreach ($entry in $Item.EnumerateFileSystemInfos()) { Get-StorageRow $entry }
        return
    }
    [long]$bytes = 0
    [long]$count = 0
    if ($Item -is [IO.DirectoryInfo]) {
        foreach ($file in $Item.EnumerateFiles('*',$scan)) { $bytes += $file.Length; $count++ }
    } else { $bytes = $Item.Length; $count++ }
    [pscustomobject]@{ Category=$group; RelativePath=$relative; Files=$count; Bytes=$bytes; MiB=[math]::Round($bytes/1MB,1) }
}
$stale = @(Get-CinemaStaleRun -Days $OlderThanDays)
Write-Host "超过 $OlderThanDays 天且未占用的已标记测试目录数 $($stale.Count)"
if ($Clean) {
    if ($stale.Count -and $PSCmdlet.ShouldProcess('artifacts/runs','回收已标记且无占用的过期测试目录')) {
        Clear-CinemaStaleRun -Days $OlderThanDays -Confirm:$false
    }
}
$stats = @(foreach ($item in (Get-ChildItem -LiteralPath $root -Force)) { Get-StorageRow $item })
Write-Host ('逻辑大小 {0:N2} GiB，含稀疏文件和硬链接。' -f (($stats | Measure-Object Bytes -Sum).Sum/1GB))
$stats | Sort-Object Bytes -Descending
