# 开发指南

## 1. 环境与构建

项目基于 **C#、WinUI 3、Windows App SDK 1.8、.NET 10 与 LibVLC**，目标为 Windows x64 非打包桌面应用。完整打包另需 JDK 17+（推荐 Microsoft Build of OpenJDK 21）、Maven 与 Inno Setup 6。

```powershell
New-Item -ItemType Directory -Force 'artifacts/tmp' | Out-Null
$env:TMP = $env:TEMP = (Resolve-Path 'artifacts/tmp').Path
.\.dotnet\dotnet.exe restore src/TV/TV.csproj --locked-mode
.\.dotnet\dotnet.exe build src/TV/TV.csproj -c Release -p:Platform=x64 -p:RuntimeIdentifier=win-x64 --no-restore
```

构建产物位于 `src/TV/bin/x64/Release/net10.0-windows10.0.19041.0/win-x64/TV.exe`（使用系统 SDK 可将 `.\.dotnet\dotnet.exe` 换为 `dotnet`）。

## 2. 隔离运行与数据目录

开发与测试必须通过 `TV_DATA_ROOT` 隔离用户数据：

```powershell
$env:TV_DATA_ROOT = Join-Path $PWD 'artifacts/tmp/dev-profile'
& .\src\TV\bin\x64\Release\net10.0-windows10.0.19041.0\win-x64\TV.exe
```

未设置时默认写入 `%LOCALAPPDATA%\TV`：

| 路径 | 说明 |
| --- | --- |
| `tv.db` | 设置、历史、收藏、下载、本地媒体索引、自建影视库配置及 DPAPI 加密凭据（退出自动 WAL Checkpoint，支持设置页 `VACUUM` 压缩） |
| `config/last-good.json` | 最近一次成功的配置缓存 |
| `packs/` | 已下载的仓库资源包与清单缓存（支持按包热重载/卸载） |
| `spider/jar-cache/` | 外部 Android DEX 实时转译的 JVM 字节码缓存 |
| `cache/` | 图片、弹幕、在线与 AI 字幕、更新安装包及磁力/投屏临时缓存 |
| `webview2/` | 内置浏览器缓存与会话目录（安全清理仅清网页/着色器缓存，保留登录 Cookie） |
| `window.json` | 窗口位置与尺寸状态缓存 |
| `diagnostic.log`、`last-error.log`、`update-install.log` | 轮转诊断日志（上限 2 MB，已自动脱敏）、未处理异常记录与更新安装日志 |

> 提交 Issue 日志前请复查并移除私人路径与媒体地址，切勿上传 `tv.db` 或真实凭据；设置页「导出数据备份」默认自动排除所有敏感凭据与 Cookie。

## 3. 代码结构

| 路径 | 职责 |
| --- | --- |
| `src/TV/MainWindow.xaml(.cs)` | 窗口壳、无白边 Win32 边框治理、光学磨砂侧栏、返回栈与播放页进出 |
| `src/TV/Styles/`、`Controls/` | 设计令牌、24×24 图标库、`LiquidBackdrop`（视口相对无缝光晕）、`GlassSurface`、`GlassOpticsEngine`（多态鼠标手势光学引擎）、`DialogKit`（统一弹窗布局与双主题/高危按钮样式）、`NavigationMotion`、`ScrollWheelBehavior`、`WrapPanel`、弹幕层、`EnhancedVideoRenderer`（独立线程 D3D11 NV12/P010/HDR10 渲染）、`PlayerSeekBar`（悬停缩略图）、`LibraryPoster`、`MediaServerDialog` |
| `src/TV/Views/`、`ViewModels/` | 页面 XAML（含 `LibraryPage` 五标签与自适应宽屏历史网格、`SettingsPage` 仓库/资源包/分项数据管理与备份恢复）、状态绑定与 `MotionService` |
| `src/TV/Models/` | 媒体、站点、多仓库、资源包、网盘、自建影视库（`MediaServerModels`）与持久化模型 |
| `src/TV/Services/Vod/`、`Spider/` | `VodClientRouter` 三层调度、22 个原生站点适配器、`UniversalProtocolVodProvider`、`UniversalAutoHtmlVodProvider`、`JsSpiderClient`（`drpy2 js:` + `CryptoJS.AES` + T3）、`PySpiderClient` 与 Java IPC |
| `src/TV/Services/Packs/` | `RepoPackService` / `RepoPackVodProvider`：独立 GitHub 资源包清单解析、自动匹配安装、SHA-256 与 Zip-Slip 校验、热重载 |
| `src/TV/Services/Http/`、`Imaging/` | `GitHubMirrorService`（5 条国内镜像加速 + 流式 SHA-256）、自定义 DNS、跨域请求头隔离、分片头部探测与 HTTP/2 图片池 |
| `src/TV/Services/Playback/` | `PlaybackSeekCoordinator` 无回弹状态机、`AdaptivePlaybackController`（无极码率与自动画质统一联动 + 防震荡 + 右上角轻提示）、`SmartPlaybackOrchestrator`（智能画质与弱网全项深度联动 + 内存与清晰度补偿协同）、`MediaColorProbe`（杜比视界 Profile 5/8、漏标 HDR `.m3u8`/`.ts` SPS VUI 自动探测、远程 MP4 有限 Range 尺寸与色彩探测）、`VideoColorRestorer`（预计算 LUT 加速 BT.2390 + HLG OOTF 色彩还原与双尺度自适应清晰度增强 + 650ms 光学扫描切换动画）、`IsoMediaReader`（`.iso` 光盘镜像播放）、`SeekThumbnailService`（播放中仅预取轻量清单、暂停帧预取、真实时间窗缓存、按媒体类型选择硬解/软解、远程 MP4 可定位后单次 seek、HLS 分片定位与真实帧追赶、弱网后台预取限流）、`PlaybackHistoryWriter`（即时落盘与退出同步冲刷）、字幕、弹幕匹配（`MediaMatching`）、防休眠与离线下载 |
| `src/TV/Services/Cloud/` | 四网盘接口、纯 C# secp256k1 阿里设备签名、跳转感知 `CloudBlockCache` 与回环安全媒体代理 `CloudMediaProxy`（VOD 首片独占预热、3 次 HTTP Range 206 断流续传、动态前向预取与实时吞吐/缓冲遥测） |
| `src/TV/Services/AI/` | 阿里云百炼字幕生成、双语翻译、无头音轨提取与 WASAPI 进程环回实时字幕 |
| `src/TV/Services/Live/`、`Casting/` | 直播源聚合、EPG 节目单、DLNA/UPnP 与手机扫码投屏接收 |
| `src/TV/Services/Library/`、`Metadata/` | 本地媒体索引、侧车字幕/弹幕、目录监视、`MediaServerService`（Emby / Jellyfin / WebDAV / NAS 导入与播放）、`NasShareConnector`（SMB/UNC/映射盘凭据与根边界校验）及豆瓣公开元数据 |
| `src/TV/Services/Persistence/`、`Maintenance/` | SQLite（3 MB 页缓存、24h 节流过期元数据清理、退出 WAL Checkpoint、`VACUUM` 压缩与无敏备份恢复）、Windows DPAPI `SecretStore` 与分项风险分级清理引擎 `CleanupService` |
| `src/TV/Services/Updates/` | GitHub Release 检查、复用 `GitHubMirrorService` 多镜分片下载与双向差异增量升级 |
| `engine/catvod/` | Java 17/21 CatVod JSON IPC 引擎、`ExternalJarLoader`（DEX 转译 + 5 条国内镜像）、Android 兼容层及 `org.json` 数字/布尔标量读取兼容 |
| `installer/`、`scripts/` | Inno Setup 完整/增量安装脚本（含污染/失效旧安装路径自愈与分项卸载数据选项对话框）、打包签名（自动清理临时暂存目录）、启动测速、离线协议回归与注册表隔离 QA 脚本 |

## 4. 安全与仓库资源包约定

新增仓库、站点或单独适配包时，按 [仓库与站点适配规范](repository-site-adaptation.md) 选择实现方式、填写配置并完成验收。

- **零明文凭据入仓**：严禁提交 API Key、AppSecret、Cookie、Token 或本机绝对路径；网盘凭据、百炼 API Key 与自定义弹幕凭证统一经 Windows DPAPI 落库，`Diagnostics.Log` 自动脱敏敏感字段。
- **仓库资源包安全（`binchen6/Liuguang-RepoPacks`）**：
  - `RepoPackService` 从配置的 HTTPS 来源读取清单。ZIP 可通过国内镜像下载，安装前按清单校验 SHA-256、资源包标识和版本。
  - 解压前由 `ExtractZipSafely` 严格拦截 Zip-Slip 路径穿越，校验通过后通过临时 staging 目录原子切换并热重载；
  - 资源包仅允许声明式规则（`alias` / `js` / `cms` / `bili-preset` / `info`），不执行任意原生二进制，不破解闭源 DRM / `.so`。
- **请求与解码守卫**：页面异步任务必带取消令牌与代际守卫；LibVLC 仅经 `PlayerService` 串行队列访问；跨域重定向经 `MediaRequestHeaders.ForTarget` 剥离敏感头；本地代理仅监听 `127.0.0.1`；XML 禁用 DTD；本地清理绝不删除未勾选磁盘文件。
- **UI 边界**：修改界面须遵循 [代码书写规范](coding-standards.md)、[视觉与材质规范](brand-design-system.md)、[设计契约](design-guide.md) 与 [动效工程规范](motion-spec.md)，保留全部 UIA 名称。

## 5. Java 引擎与安装器打包

```powershell
# 仅修改 Java 引擎后重新编译（需 JDK 17+，指定 JAVA_HOME）
mvn -o -q -DskipTests -f engine/catvod/pom.xml package

# 构建完整安装器、便携包与基于上一版的增量包（输出至 artifacts/installers/）
$env:TMP = $env:TEMP = (Resolve-Path 'artifacts/tmp').Path
& .\scripts\build-installer.ps1 -MavenOffline -NoRestore -IncrementalBaseZip .\artifacts\installers\TV-<上一版本>-win-x64-portable.zip
# 仅紧急停用增量发布时才使用 -ForceFullUpdate；CI 由草稿发布说明中的 [FORCE-FULL-UPDATE] 自动传入该开关
# 下一版发布说明不带标记即自动恢复增量基线、差异包生成、测试和上传
```

打包核心机制（版本取自 `Directory.Build.props`）：
1. **清单驱动的跨版本全量、便携版与安全增量升级**：打包自动生成 `install-manifest.txt`（记录全部文件的路径、字节大小与 SHA-256），同时内置于标准安装包与便携 ZIP；完整安装包覆盖升级时自动清理旧版受管运行时与历史清单中已移除的残留文件，静默升级完成后自动重启应用，对便携目录升级时自动跳过卸载程序/快捷方式/注册表写入；后续增量更新在下载前由 `AppUpdateService` 强制校验本地清单、核心文件哈希与历史失败标记，任何异常或跨版本跳跃均自动回退完整安装包自愈。打包完成后自动清理临时 `publish-*` / `installer-*` 暂存目录（需要保留时可传 `-KeepPublish`）。传入 `-ForceFullUpdate` 可强制仅发布全量安装包（附带便携 ZIP）。
2. **安装路径自愈与分项卸载数据选项**：`TV.iss` 与 `TV-Update.iss` 在 `InitializeWizard` 中校验注册表记录的历史安装路径；当未显式传入 `/DIR=` 且历史路径指向临时/QA 目录或已失效目录时，自动从开始菜单/桌面快捷方式恢复真实安装目录或回退至 `%LOCALAPPDATA%\Programs\流光影院`。卸载时提供多 DPI 适配的**分项数据清理对话框**（区分应用与 WebView2 缓存、诊断日志、个人数据库/配置/凭据，绝不删除已下载视频与原始媒体文件），并支持静默参数 `/KEEPDATA`、`/REMOVECACHE`、`/REMOVELOGS`、`/REMOVEUSERDATA` 与 `/REMOVEALLDATA`。
3. **高签名覆盖与免提权**：`jlink` 后还原微软官方签名 OpenJDK PE 文件并附带 6 个微软签名本地 VC++ CRT DLL（免 UAC，98.4% 已签名）。
4. **双层 Authenticode 签名与启动耗时守卫**：`installer/TV.iss` 必须保持 `InternalCompressLevel=none`、`SolidCompression=no` 且不嵌套外部 `.exe`，发版前执行：

```powershell
pwsh -NoProfile -File .\scripts\Test-InstallerLaunchSpeed.ps1 -InstallerPath .\artifacts\installers\TV-Setup-<version>-x64.exe -AssertIssSettings -Runs 3 -MaxColdMs 1500 -MaxWarmMs 600
```

## 6. 回归与验收

正式发版先准备与版本标签同名的 GitHub 草稿，再推送标签。常规发布工作流下载上一公开版本的便携包作为增量基线，验证静默升级后的文件与新便携包逐项一致，并上传全量安装包、便携包、增量包和校验文件。强制完整版本只上传全量安装包、便携包及各自校验文件，且必须通过 2.1.0 → 新版本的运行中/无进程覆盖、`clrjit.dll` 占用和持久锁文件保护回归。

**每次发版都必须完成本地归档，包括重新发版或只更新部分资产时。** 公开发布前，将该版本的完整安装包、便携包、全部增量包及对应 SHA-256 文件同步到本机 `artifacts/installers`，并逐项校验 SHA-256；常规版本缺少增量包或校验文件都视为归档未完成；带 `[FORCE-FULL-UPDATE]` 的版本则必须确认不存在增量资产，只归档完整安装包、便携包及各自校验文件。`artifacts/` 已被 `.gitignore` 排除，归档文件只保留在本机，**不得提交或上传到 GitHub 仓库**；GitHub Release 仅用于发布下载。归档脚本不会自动公开草稿。旧版本可用同一命令补档。

```powershell
pwsh -NoProfile -File ./scripts/archive-release.ps1 -Tag v2.1.0
```

```powershell
# 离线 C# 协议、三层路由、JS/AES、缓存预取、镜像、资源包与 XAML/C# 资源键及三主题齐备性回归
pwsh -NoProfile -File ./scripts/run-release-regressions.ps1

# 实机 WinUI 3 全一级页面与设置页分区导航冒烟门禁（本地发版前与 CI 必跑，拦截运行时 XamlParseException）
pwsh -NoProfile -File ./scripts/Test-PageNavigationSmoke.ps1 -AppDirectory ./src/TV/bin/x64/Release/net10.0-windows10.0.19041.0/win-x64

# 完整安装包：全新/覆盖/托盘运行/clrjit.dll 占用/持久锁文件保护（自动快照并还原 HKCU 注册表且通过后清理临时目录，需保留时加 -KeepArtifacts）
pwsh -NoProfile -File ./scripts/Test-FullInstallerUpgrade.ps1 `
  -InstallerPath ./artifacts/installers/TV-Setup-2.1.2-x64.exe `
  -BaseInstallerPath ./artifacts/installers/TV-Setup-2.1.0-x64.exe `
  -TargetPortableZip ./artifacts/installers/TV-2.1.2-win-x64-portable.zip `
  -OutputDirectory ./artifacts/qa-full-installer

# 后台多站探测（支持 -ImportUrl 与 -DecodeSample，不抢焦点）
pwsh -NoProfile -File ./scripts/run-site-probe.ps1 -OutputDirectory 'artifacts/probe-current'

# 桌面 UIA 回归（须在空闲桌面串行运行）
& .\scripts\run-site-regressions.ps1 -Python (Get-Command py).Source -OutputDirectory 'artifacts/qa-current'
```

## 7. 弹弹play 签名中继（功能模块）

默认在线弹幕功能的签名中继源码位于 `server/dandanplay-relay/`（核心 `relay-core.mjs`），仅转发对 `api.dandanplay.net` 的剧集搜索、文件匹配与弹幕查询，不泄露签名头至第三方域名：
- 支持阿里云 ESA Pages、腾讯云 EdgeOne Pages、Laf、自建 Node.js 与 Cloudflare Workers 兜底，通过 `X-Relay-Delivery: direct` 让客户端直连 `cas2.dandanplay.net` 下载弹幕主体；
- 环境变量 `DANDANPLAY_RELAY_URL` 支持英文逗号分隔多节点自动故障转移，单测运行 `node --test server/dandanplay-relay/worker.test.mjs`，实网验证可附带 `run-release-regressions.ps1 -VerifyDefaultService`。
