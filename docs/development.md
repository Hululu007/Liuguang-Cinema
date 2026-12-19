# 开发与性能

在 Windows x64 使用 PowerShell 7.2 及以上和 .NET 10。以下命令复用工作区或系统 SDK，并在程序退出后回收本次测试配置。

```powershell
. ./scripts/Use-Workspace.ps1
dotnet restore src/TV/TV.csproj --locked-mode
if ($LASTEXITCODE) { throw '还原失败' }
dotnet build src/TV/TV.csproj -c Release -p:Platform=x64 --no-restore
if ($LASTEXITCODE) { throw '构建失败' }
$app = 'src/TV/bin/x64/Release/net10.0-windows10.0.19041.0/win-x64'
Import-Module ./scripts/WorkspaceStorage.psm1
$previous = $env:TV_DATA_ROOT
$run = New-CinemaTestRun -Purpose desktop
try {
    $env:TV_DATA_ROOT = Join-Path $run.Path 'profile'
    Start-Process -FilePath "$app/TV.exe" -Wait
} finally {
    $env:TV_DATA_ROOT = $previous
    Close-CinemaTestRun -Run $run
}
```

首次构建只准备 MiSans VF 和许可，应用内选择的其他字体从本机读取。离线环境用 `scripts/Get-MiSans.ps1 -Archive <原版归档> -License <许可文件>` 预置两项。脚本和项目均核对固定 SHA-256。更换字体版本前先复核上游许可与哈希。

## 工具与测试目录

在仓库根目录执行 `. ./scripts/Use-Workspace.ps1`，复用现有 .NET、NuGet、JDK、Gradle、Android SDK 和 FFmpeg。显式指定的可用环境优先。构建 Android 时用 `. ./scripts/Use-Workspace.ps1 -AndroidBuild`，会检查当前 JDK 是否达到 17。若 Windows 默认仍用 Java 8，会在当前进程内查找已有的 JDK 21 或 PATH 中兼容的 JDK，不修改系统配置。`./scripts/Measure-Workspace.ps1` 分开报告项目逻辑大小、磁盘可用空间和同盘可见的 Windows 分页文件大小。稀疏文件、硬链接和系统管理的分页占用都会影响对比。分页文件仅供观察，不参与清理。工具、依赖、模拟器镜像、合成素材与发版归档分别保存。版本变化时先检查输入和校验值，避免重复准备相同环境。

- `./scripts/Invoke-AndroidTest.ps1 -Profile phone` 检查固定配置。可选 `small`、`tablet`、`tv`。加 `-Test { param($serial,$scratch) ... }` 时启动只读实例，结束后关闭本次实例并回收临时盘。用 `-Fixtures catalog,media` 启动本机样例，脚本会检查已运行样例的启动时间。若端口占用进程早于脚本更新时间，先确认归属并结束旧测试。需要联网测试时加 `-RequireNetwork`，使用 `-Fixtures` 会自动检查网络。只有确认 AVD 名、端口和模拟器标志一致时，脚本才会在临时覆盖层内重新关联停用的 AndroidWifi。电视布局仍需真机解码与遥控器验收。
- `./scripts/Test-AndroidRadio.ps1` 复用只读 `phone`、`small` 和同一次运行的虚拟蓝牙服务，检查真实 Windows 加密连接与两次虚拟 RFCOMM 会话。仅在独立游客包、匹配的虚拟地址和模拟器系统配对窗内确认。无需为每次验证重新创建系统镜像。传输大文件和测试邀请使用管道，校验接收端字节摘要，结束后清理。
- `./scripts/Test-AndroidComponentReplay.ps1` 只用于用户授权的无账号 ARM 游客包。按仓库序号、组件位置、站点位置选择样本。在隔离模拟器获取已选组件，跨设备校验摘要，按原来源审核。不得借用主包或登录测试包。只在需要时指定 `-InstallGuest`。
- Windows 回归程序在 `.tools/qa-build` 按工具复用。编译器、源码、依赖、参数或输出校验变化时才重编。Android 合成媒体在独立工程的 `qa-private/fixtures` 复用，按分片和参数校验。
- 新的临时任务用 `scripts/WorkspaceStorage.psm1` 的 `New-CinemaTestRun`，把 `TV_DATA_ROOT` 指向其子目录，在 `finally` 中还原环境并执行 `Close-CinemaTestRun`。明确需要的报告在关闭前另存。长测只写限量的异常与汇总，不把解码器逐帧输出直接重定向到常驻工具的临时日志。运行结束复核 C 盘可用空间，项目统计不会计入系统临时目录。异常遗留先用 `./scripts/Measure-Workspace.ps1 -Clean -OlderThanDays 2 -WhatIf` 预览，确认范围后去掉 `-WhatIf`。只清理带有效标识、未被占用且无近期写入的测试目录。
- 单次遗留任务也可用 `Remove-CinemaTestRun -Name <完整运行目录名>`。删除前核对标识、占用状态、路径与重解析点。回归目录中扩展名为 `.img` 的微型测试 PNG 只按固定目录、长度与 SHA-256 识别，其他磁盘镜像仍受保护。
- 用 `./scripts/Test-WorkspaceStorage.ps1` 复验占用保护、过期识别、素材损坏和清理。`.img` 默认按磁盘镜像保护。只有路径、测试标记、长度和摘要均匹配已知合成样本时，才按封面缓存回收。检查失败时先核对来源，保留未知文件。授权和真机记录见[安卓 3.0.4 候选版复验](项目经验/复验/Android3.0.4-2026-12-18.md)。

### 封面请求与帧时间

Windows 封面入口在 `ImageCacheService`，Android 在 `CoverArt`、`CoverFlight`、`Artwork`。区分 URL、允许的图片请求头和访问范围。对同图重复显示、同地址不同来源、重定向、更换来源、取消后重新进入分别回归。测试使用本机 HTTP 服务和可辨认的像素样本，不记录真实地址与请求头。

安卓动效对照使用同一块屏幕及相同操作。分开记录系统分配的帧间隔、应用绘制耗时、GPU 完成与首次可见图像。控件检测和截图会干扰帧时间，手势功能用例与外部帧统计分开跑。只测刷新率偏好无法证明实际显示帧率。

## 双端偏好与迁移

`LinkedChoices` 在两端规定可同步键名、范围和单位。持久化键为 `pref.v2.<id>`，记录的 `value` 使用不受地区影响的文本，`at` 为 UTC 毫秒。比例和小数字号保留精度，时间偏移使用毫秒。`~` 表示该项已显式重置。Windows 使用本机数据库，Android 通过 Vault 写入。更新一个字段不覆盖其他字段，读取旧键时迁移，已迁移的值优先。

作品的分集顺序、跳过时间和全局偏好分开处理。对照 `scripts/fixtures/preferences-v2.txt` 与 Android 的 `app/src/test/resources/preferences-v2.txt`，增删键时一并维护边界校验、迁移与双向回归。详情见[同步范围](项目经验/专题/多端设计/安卓手机辅助读取.md#同步范围由双方共同决定)。

## 从入口定位

Windows 可能把是否使用代理的决定推迟到 `GetProxy`。即使 `IsBypassed` 返回 `false`，空结果也表示直连。先验证全部目标地址，直连仅可使用已核对的 IP。明确指定的代理不受支持、拒绝认证或连接失败时禁止擅自改为直连。见[升级对照](项目经验/复验/3.0.1升级实测与待办.md)。

使用 `ConnectPublicAsync` 时设置 `UseProxy = false`，由 `PublicHttpRoute` 按系统选择建立连接，防止回调仅收到代理地址而无法核验目标。禁止将回环地址加入公网许可表，禁止将应用请求头复制到代理握手。参考 [.NET CONNECT 处理](https://github.com/dotnet/runtime/blob/v10.0.0/src/libraries/System.Net.Http/src/System/Net/Http/SocketsHttpHandler/HttpConnection.cs#L704-L709) 和[默认代理来源](https://learn.microsoft.com/en-us/dotnet/api/system.net.http.httpclient.defaultproxy?view=net-10.0)。

组件的 HTTPS 导入和更新使用上述受限传输层。沙箱数据源与封面分用连接池。仅 HTTPS 请求向系统询问网络路径，只传协议和主机。组件不能读取或配置代理、账号和宿主请求头。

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

海报请求由 `ArtworkRequests` 合并。首屏和详情优先于预取，消费者各自可取消，最后一个消费者离开时终止底层请求。视图复用要核对请求身份，损坏缓存须能恢复，网络短暂失败与明确的 404 分开处理。用 `CoverLoading` 检查真实图片解码、滚动复用、短时间切页返回和错误重试。

Android 的 `SearchBatch` 以关键词、站点范围和仓库版本为边界。单站重试沿用原请求页码、全局并发和组件限制，保留成功结果。合并和排序在后台完成。搜索预测先查本地记录与片单，在线建议和站点预测分别授权，后者最多查询当前范围的两个站点。无痕、切仓和换范围都要检查缓存和迟到回写。

TV 模式的 `TitlePronunciations` 复用当前片单及 `CatalogMemo` 中仍有效的首页和分类，限定版本、账号、授权和站点范围。只读快照不延长有效期。拼音表来自 [Unicode 17.0 的 Unihan 数据](https://www.unicode.org/Public/17.0.0/ucd/)，正式构建直接打包。按字符匹配中文、首字母、全拼或混输，多音字不展开整条读音组合。只有从首字到末字完整、唯一命中才将输入替换成标题，其他候选和原文由观众选择。系统输入法完成动作可以紧跟最后一次编辑，按最新文本确认，只等本地索引。无痕时不读历史、收藏、目录缓存或在线建议。

Android 跨站搜索并发在「我的 → 外观与偏好」顶部设置为 1–32，默认 8。切仓取消旧搜索并重算范围；已有搜索来源可直接复用，普通详情的自动查源在后台读取真实剧集，不阻塞首屏，无痕不自动查源。换线与续播使用归一化集名，保留季数及歧义检查，每作品保留最近 30 条分集进度。

验证交互耗时时分别记录点击、首批可见内容、首帧和后续补全时间，区分冷缓存与命中。详见 [性能经验](项目经验/加载与续播.md)、[环境和模块清单](项目经验/专题/development.md)、[编码规范](项目经验/专题/coding-standards.md)。

直播换源、云盘账户刷新和媒体服务器测连均需在异步返回时确认窗口、账户或请求仍然有效。防休眠优先使用电源请求句柄，降级时必须在同一个线程设置和清除线程状态。
