# 流光影院 2.2.2-beta.4

[FORCE-FULL-UPDATE]

本次为深度稳定性与七仓适配预发行，仅提供完整安装包、便携包及 SHA-256，不含增量包。稳定版的检查更新保持稳定通道，不会自动安装此 beta；请从预发行页手动下载。beta 后续可以更新到同数字版本的正式版。

## 本次核心修复与新增

### 1. 根治在线音频消失、跳帧与暂停后跳音/卡顿
- **原画解复用优化**：`PlaybackResolver` 仅对夸克/UC 非原画转码流启用 `:demux=avformat`，原画 4K/高清文件改走 LibVLC 原生 `mp4`/`mkv` 解复用器，消除 `avformat` 下的 `DEMUX_SET_TIME` 异常与暂停后丢音轨问题。
- **音频管线与渲染器加固**：
  - `PlayerService` 禁用 `--mmdevice-passthrough=0`、保留 2 线程余量防 4K 软解抢占音频线程、缩短暂停恢复与设备断联（WASAPI `0x88890004` / MMDevice `session disconnected`）后的音轨快速自愈窗口至 800ms，并在「设置 → 播放」新增「音频输出模式（自动 WASAPI / DirectSound 兼容）」切换项。
  - `EnhancedVideoRenderer` 补齐 10-bit FourCC 检测避免 8-bit `swscale` 递归转换失败、初始帧缓冲池扩至 6 槽，并为 DXGI 交换链正确附带 `DXGI_SWAP_CHAIN_FLAG_FRAME_LATENCY_WAITABLE_OBJECT` 消除每次起播的 `MaximumFrameLatency` 异常。
- **一键导出诊断包**：新增 `DiagnosticBundleService` 与「设置 → 关于 & 存储 → 导出诊断包」入口，一键生成严格脱敏的 ZIP 诊断包（含系统/播放/GPU/音轨遥测摘要与运行日志，不含数据库与任何密钥/Token/Cookie）。

### 2. 修复进度条全范围缩略图预览（含 2K/4K 单码率与远程流）
- **解除 2K/4K 与软解永久禁解限制**：修复此前除当前已观看小范围（被动采帧）外其他进度位置不显示缩略图的问题。`SeekThumbnailService` 取消对 ≥1440p / ≥12Mbps 单码率流播放态悬停解码的硬性拦截，改为 **1 线程节能解码（`:avcodec-threads=1 :avcodec-skip-frame=1`）+ 160ms 悬停防抖**，在任意进度点停留即可出图且不争抢主播放音频。
- **音频压力冷却与长 GOP/远程连接自愈**：`PlayerService.IsAudioPipelineUnderPressure` 改为仅在真实音频刷新/补静音/设备断联或 2 秒内连续丢包 ≥3 次时短暂冷却 5 秒（不再因单次启播警告锁死 20 秒或永久锁死软解 4K）；`SeekThumbnailService` 放宽长 GOP 关键帧窗口至 `[-16s, +3s]`、延长远端超时，并在暖连接失效时自动冷重启回退抓帧。

### 3. 旧版适配包在线升级与升级自动更新
- `RepoPackService` 支持旧版未打标/别名适配包识别、官方清单与内置新包合并检查及批量在线升级，并在应用启动后检测到版本升级（如升级至 `2.2.2`）时自动静默升级旧版已安装适配包，清理被替代的旧别名目录。

### 4. 特殊站点统一桌面跳转页
- `SourceModels.ClassifyTool` 统一识别七仓各类设置/配置中心、个人网盘、本地/AList/WebDAV/Emby 文件、推送接收与网盘市场站点，`VodPage` / `VodViewModel` 提供统一的桌面功能跳转页，点击即可直达对应内置页面。

### 5. 七仓深度桌面适配、通用原生引擎与智能换源
- **全新原生 C# XBPQ 引擎**：新增 `XbpqVodProvider`，原生解析 `csp_XBPQ` / `csp_XBPQGuard` / `csp_HBPQCAT` / `csp_XBPQCAT` 规则（支持 `&&`、`*`、`||`、`+`、`player_aaaa` 与网盘展开），脱离 Android DEX 直接运行。
- **原生与 JS 适配器扩充**：`ReboVodProvider` 扩展支持 `csp_AppRJ`（`rbotv`/`rebozj`）；`HttpSpiderProvider` 原生支持 `csp_HBcms10CAT` / `csp_Cms10`；`BilibiliVodProvider` 新增 `.gz` 解压、外链 403 默认分类降级与 `csp_BiliAmns`/`csp_BiliYS`/`csp_BiliCAT`；`Wogg`/`Guazi`/`Douban` 补全 25+ 跨仓别名并修复 `IsSupported` 判定；`JsSpiderClient` 补齐 `$js`/`jsp`/`MOBILE_UA`/`urljoin`/`post`；`ImageCacheService` 自动剥离海报 URL 中的 `@Referer`/`@User-Agent`/`@Headers` 后缀。
- **Java 桌面引擎标准 JCA 兼容**：`engine/catvod` 注册标准 `BouncyCastleProvider` 解决 OpenJDK 17 下 `AES/CBC/PKCS7Padding` 缺失导致的 `csp_AppDrama` 等站点崩溃，并修复 `DesktopApplication.getExternalFilesDir` 返回真实目录。
- **桌面优先搜索与跨仓换源**：`SourceRecoveryService` 与 `SearchViewModel` 按桌面原生/XBPQ/CMS > JS/Py > 通用 Java 排序调度，自动会话级跳过需 Android `.so` 原生库的站点，并在当前仓可用桌面原生源不足时自动跨已导入仓库兜底换源（修复跨仓 `SiteKey` 同名遮蔽风险）。
- **七仓 `v1.0.3` 随包适配包**：重建全部 7 仓 `v1.0.3` 适配包（原生覆盖提升至 166 站点）并同步 SHA-256 清单。
- **仓库作者实战指南**：新增 [Windows 端仓库接口制作与安卓源移植指南](../项目经验/专题/repo-author-guide.md)，提供 30 秒选型表、6 类开箱即用原生/XBPQ/JS/工具站模板、安卓源 5 步移植对照表、RepoPack 打包与一键命令行验收脚本。

## 验证记录

- **构建通过**：`src/TV/TV.csproj` Release x64 **0 警告、0 错误**；Java `catvod-engine-1.0.0.jar`（JDK 17 字节码）构建通过。
- **全量回归与冒烟通过**：
  - `scripts/run-release-regressions.ps1`：**582/582 项全部通过**（含全进度条 4K 缩略图、音频断联/重绑、诊断包脱敏导出、XBPQ/AppRJ/CMS10、桌面优先换源与 `.so` 会话熔断回归）；
  - `scripts/validate-repo-packs.py --verify-sha`：**7/7 零警告通过**；
  - `scripts/run-pack-import-smoke.ps1`：**7/7 ZIP 导入启用通过**；
  - 七仓实网探针抽测覆盖小虎斑、潇洒、摸鱼、嗷呜、肥猫、王二小、饭太硬（验证 `XbpqVodProvider`、`ReboVodProvider`/`csp_AppRJ`、Java BouncyCastle `csp_AppDrama`/`csp_AppDrama2`、`BilibiliVodProvider` 外链降级、`GuaziVodProvider`、`WoggNativeProvider`）。
- **安装包与便携包构建通过**：`scripts/build-installer.ps1 -ForceFullUpdate` 产出 `TV-Setup-2.2.2-x64.exe`、`TV-2.2.2-win-x64-portable.zip` 与对应 `.sha256` 校验文件。

## 下载

- `TV-Setup-2.2.2-x64.exe` 为 Windows x64 完整安装包。
- `TV-2.2.2-win-x64-portable.zip` 为免安装便携包。
- 两个 `.sha256` 文件为对应包的校验值。
