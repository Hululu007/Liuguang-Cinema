# 开发与性能

在 Windows x64、PowerShell 7 和 .NET 10 下从仓库根目录运行。可用系统 SDK 代替下列本地 SDK。

```powershell
.\.dotnet\dotnet.exe restore src/TV/TV.csproj --locked-mode
.\.dotnet\dotnet.exe build src/TV/TV.csproj -c Release -p:Platform=x64 --no-restore
$app = 'src/TV/bin/x64/Release/net10.0-windows10.0.19041.0/win-x64'
$env:TV_DATA_ROOT = Join-Path $PWD ('artifacts/dev-' + [guid]::NewGuid())
& "$app/TV.exe"
```

首次构建只准备 MiSans VF 和许可，应用内选择的其他字体从本机读取。离线环境用 `scripts/Get-MiSans.ps1 -Archive <原版归档> -License <许可文件>` 预置两项。脚本和项目均核对固定 SHA-256。更换字体版本前先复核上游许可与哈希。

## 从入口定位

| 任务 | 先查 | 注意 |
| --- | --- | --- |
| 搜索与联想 | SearchViewModel、SearchScoring、VodClientRouter | 优先指定站点，保留并发上限。按当次搜索缓存规范片名，年份、地区和导演仍要复核 |
| 详情与选集 | VodViewModel、PlaybackParsing、EpisodeCollection | 有直链先展示，云端异步补齐。长列表后台解析，批量刷新后检查选中项和历史定位 |
| 续播 | HistoryEntry、DatabaseService.EpisodeHistory、PlayerViewModel | 首次读取可接管已解析的记录，后续独立读取。按节目和分集键查询，保留旧库迁移、已看完和片尾逻辑 |
| 打开媒体 | PlaybackResolver、PlaybackInputPreparation、PlayerService | 文件探测离开 UI 线程。切集时取消旧操作，取消后不得继续改新页面 |
| 账户、存储与网络 | DatabaseService、SecretStore、SourceHttpClient、CloudMediaProxy | 会话隔离，备份和诊断脱敏，跳转后重新检查目标与请求头 |
| 桌面布局 | MainWindow.Placement、AppTypography、CoverLayout、ViewportPaging | 首次按工作区宽高的 75% 居中，之后恢复窗口。分数缩放用可用宽度下取整，重复页停止预取 |
| 云盘与 B 站 | CloudDriveViewModel、BilibiliLibraryViewModel、BilibiliAccountService | 账号、收藏排序和追番状态两页共用。个人列表不自动触发跨站片名检索。切换收藏夹、筛选、失效与退出均检查迟到回包，缓存的设置页再次加载要刷新身份 |
| 组件 | WidgetsPage、WidgetStore、WidgetWorker、WidgetNetwork | 先预览再确认安装。按[开发约定](项目经验/专题/组件开发.md)检查离线数据、分类到片单、联网列表、权限和更新。使用 `-WidgetPath` 预览单个脚本 |
| 播放控制 | PlayerPage、PlayerSeekBar、SeekThumbnailService | 拖动、预览与正片时钟分离，验证换源后旧代理和旧缩略图不会继续生效 |

验证交互耗时时分别记录点击、首批可见内容、首帧和后续补全时间，区分冷缓存与命中。详见 [性能经验](项目经验/加载与续播.md)、[环境和模块清单](项目经验/专题/development.md)、[编码规范](项目经验/专题/coding-standards.md)。

直播换源、云盘账户刷新和媒体服务器测连均需在异步返回时确认窗口、账户或请求仍然有效。防休眠优先使用电源请求句柄，降级时必须在同一个线程设置和清除线程状态。
