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

Windows 可能把是否使用代理的决定推迟到 `GetProxy`。即使 `IsBypassed` 返回 `false`，空结果也表示直连。先验证全部目标地址，直连仅可使用已核对的 IP。明确指定的代理不受支持、拒绝认证或连接失败时禁止擅自改为直连。见[升级对照](项目经验/复验/3.0.1升级实测与待办.md)。

| 任务 | 先查 | 注意 |
| --- | --- | --- |
| 仓库刷新 | SourceConfigService、VodViewModel、SearchViewModel | 稳定的仓库身份用于匹配适配包。首页缓存按站点内容和实际来源隔离。新配置替换实例后取消旧请求，保留仍有效的选择，重算搜索范围 |
| 搜索与联想 | SearchViewModel、SearchScoring、VodClientRouter | 优先指定站点，保留并发上限。命中按规范片名索引，复核年份、地区、导演和当前站点版本。同站候选歧义时不自动合并。聚合完成后打开详情沿用已有来源，只有手动「重新查找」才再次发起全站片名搜索 |
| 站点解析深度联动 | Services/Link、SiteLinkDialog、DatabaseService.Link | 先验证已配对身份，再委托当前站点。启用与同步范围分开控制，撤销绑定后不得接受旧连接。参见[连接与边界](项目经验/专题/多端设计/安卓手机辅助读取.md) |
| 双向投屏 | CastPickerPanel、BrowserCast、PairedMedia、CastNetwork、SsdpDiscovery | 就近展开面板。发现事件按 watcher 隔离，扫码只分享选中的媒体。配对过期、重连、切集与控制应答按会话检查。见[投屏与回看](项目经验/专题/casting.md) |
| 详情与选集 | VodViewModel、PlaybackParsing、EpisodeCollection | 有直链先展示，云端异步补齐。详情与分集缓存跟随站点和内容版本，取消、切源或替换配置后核对结果归属。长列表后台解析，批量刷新后检查选中项和历史定位 |
| 续播 | HistoryEntry、DatabaseService.EpisodeHistory、PlayerViewModel | 首次读取可接管已解析的记录，后续独立读取。按节目和分集键查询，保留旧库迁移、已看完和片尾逻辑 |
| 打开媒体 | PlaybackResolver、PlaybackInputPreparation、PlayerService | 文件探测离开 UI 线程。切集时取消旧操作，取消后不得继续改新页面 |
| 账户、存储与网络 | DatabaseService、SecretStore、SourceHttpClient、PublicHttpRoute、CloudMediaProxy | 会话隔离，备份和诊断脱敏，跳转后重新检查目标与请求头 |
| 桌面布局 | MainWindow.Placement、AppTypography、CoverLayout、ViewportPaging | 首次按工作区宽高的 75% 居中，之后恢复窗口。分数缩放用可用宽度下取整，重复页停止预取 |
| 媒体库与哔哩哔哩 | LibraryPage、BilibiliLibraryPage、BilibiliLibraryViewModel、BilibiliAccountService | 媒体库入口导航到独立子页，顶栏保持选中媒体库，返回保留原分区。设置与子页共享登录状态、收藏排序和追番偏好。CloudDriveViewModel 只持有网盘目录。个人列表不自动触发跨站片名检索。切换收藏夹、筛选、失效与退出均检查迟到回包，缓存的设置页再次加载要刷新身份 |
| 组件 | WidgetsPage、WidgetBoardPage、WidgetBoards、CinemaCollection、WidgetStore、WidgetWorker、WidgetNetwork、WidgetProxy | 我的频道和组件是独立主导航项。先预览再确认安装。按[开发约定](项目经验/专题/组件开发.md)检查离线数据、分类到片单、联网列表、权限和更新。使用 `-WidgetPath` 预览单个脚本 |
| 播放控制 | PlayerPage、PointerFeedback、PlayerSeekBar、SeekThumbnailService | 拖动、预览与正片时钟分离，验证换源后旧代理和旧缩略图不会继续生效 |

使用 `ConnectPublicAsync` 的传输层设置 `UseProxy = false`，交由 `PublicHttpRoute` 根据操作系统的选择建立连接。否则回调可能收到代理自身地址，无法核验实际目标。禁止把回环地址加入公网许可表，也不要把应用请求头复制到代理握手。对照 [.NET 的 CONNECT 处理](https://github.com/dotnet/runtime/blob/v10.0.0/src/libraries/System.Net.Http/src/System/Net/Http/SocketsHttpHandler/HttpConnection.cs#L704-L709) 和[系统代理的默认来源](https://learn.microsoft.com/en-us/dotnet/api/system.net.http.httpclient.defaultproxy?view=net-10.0)。用户主动导入或更新组件的 HTTPS 下载走该受限传输层。沙箱数据源与封面使用独立连接池。宿主只为 HTTPS 选择系统网络路径，仅向代理选择器传递协议和主机，不传路径或检索参数。组件不能配置或读取代理、账号或宿主请求头。

海报请求由 `ArtworkRequests` 合并。首屏和详情优先于预取，消费者各自可取消，最后一个消费者离开时终止底层请求。视图复用要核对请求身份，损坏缓存须能恢复，网络短暂失败与明确的 404 分开处理。用 `CoverLoading` 检查真实图片解码、滚动复用、短时间切页返回和错误重试。

验证交互耗时时分别记录点击、首批可见内容、首帧和后续补全时间，区分冷缓存与命中。详见 [性能经验](项目经验/加载与续播.md)、[环境和模块清单](项目经验/专题/development.md)、[编码规范](项目经验/专题/coding-standards.md)。

直播换源、云盘账户刷新和媒体服务器测连均需在异步返回时确认窗口、账户或请求仍然有效。防休眠优先使用电源请求句柄，降级时必须在同一个线程设置和清除线程状态。
