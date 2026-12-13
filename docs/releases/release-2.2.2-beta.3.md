# 流光影院 2.2.2-beta.3

[FORCE-FULL-UPDATE]

本次为深度治理预发行，仅提供完整安装包、便携包及 SHA-256，不含增量包。稳定版的检查更新保持稳定通道，不会自动安装此 beta；请从预发行页手动下载。beta 后续可以更新到同数字版本的正式版。

## 本次核心治理与新增

### 1. 播放核心、自定义渲染与流协议稳定性（W2）
- **播放与音画同步**：消除每 150ms 写回系统音量导致的混音器冲突与 aout 锁争抢；统一由 `PlaybackPositionSync` 裁决倍速感知拖动收敛与短 seek（≤500ms）防回跳，保留缓冲切换期间的显式暂停意图；修复含 `#EXT-X-DISCONTINUITY` 的 HLS 拖动偏移丢失；修复投送停止恢复本机、跨集倍速继承、本地文件彻底隔离在线换源与 `PlayerOnly` 清晰度开关双反写。
- **自定义 D3D11 渲染器安全**：`EnhancedVideoRenderer` 缓冲池扩至 12/16 槽并支持 retired 溢出分配，根治多线程解码池枯竭导致的 `LockFrame` 空指针风险；移除 250ms 提前窃帧并设 `MaximumFrameLatency=1` 降低呈现延迟；修正低帧率（24/25/30fps）及倍速场景下的帧预算计算；补齐 `DolbyVisionProfile5`、HDR10 峰值裁剪与 `DetachCallbacks` 内存释放。
- **流代理与协议**：`CloudMediaProxy` 升级 HTTP/1.1 Keep-Alive、直播 HLS `#EXT-X-MEDIA-SEQUENCE` 单调序号与滑窗裁剪、向后 seek 缓存清理、DASH `<BaseURL>` 重写与 CMAF `application/mp4` 支持、预算原子化；优化远端 ISO 2MB 复用缓冲与 UDF Tag 258 续链；保留磁力 tracker 并让出下载流锁；补全 `SniffService` 进程崩溃恢复与自定义 DNS 配置缓存。

### 2. 进度条悬浮缩略图三级抗争抢架构（W3）
- **播放态实时出图且零争抢**：Tier 0 优先提取最轻 SDR 子流 / 单视频轨 MP4 预览清单（修复 `#EXT-X-BYTERANGE` 整文件预取）；Tier 1 从主渲染器零开销被动采帧；Tier 2 在健康流播放态下以低开销独立解码（`:avcodec-threads=2 :avcodec-skip-frame=1`）实时出图，严格保留 4K 单流与音频管线承压时的缓存只读保护边界。
- **零跳变与零残帧**：预览卡片锁定固定 16:9 占位尺寸，跨桶悬停即清旧帧，32 槽 BGRA 缓冲池配合 `IBufferByteAccess` 零流分配拷贝，自动隐藏控制栏保留已解码位图；新增超时停滞解码核心自动回收。

### 3. 跳过片头片尾全路径修复与分层交互重构（W6）
- **五重手动切集根因根治**：修正手动选集、上下集、换线路、本地文件夹多集与投屏入站场景下的跳过失效——已完播或触发过片尾的剧集手动重进时归零起播；统一在读取续播点前加载节目级配置；本地文件夹多集共享节目级 timing key；严格等待 `canSeek && duration > 0` 再消耗跳过标记并统一经 `SeekTransport` 跳转。
- **弹窗分层重构**：新增独立「跳过片头」「跳过片尾」开关组（任一开关关闭立即折叠全部子输入），合并片尾时间与百分比为单输入框（兼容旧数据），支持 `1:5` / `90` / 全角冒号确定性失焦纠错与非法输入内联红字提示，精准锚定触发按钮。

### 4. 六大弹幕源治理、签名中继加固与字幕完善（W7）
- **默认弹弹play 零凭据中继回退**：构建未注入 `DANDANPLAY_RELAY_URL` 时默认使用已验公网中继 `https://danmaku.cryoconite.cn`（仍支持环境变量覆盖，客户端零密钥）；全适配器加固平台可信 IP 隔离、密钥 `.trim()`、12MB 流上限与 `node-server` 流错安全 `destroy()`。
- **六大实测弹幕源与对冲并发匹配**：修复 B 站 64 位 `aid`/`cid` Int32 溢出并补全 WBI + `buvid3` 签名；修复爱壹帆域名与数组解析；新增**腾讯视频**与**爱奇艺**公开弹幕源；升级单源开关持久化、3 次故障 3 分钟冷却隔离、瞬时错不毒化负缓存、800ms 对冲并发匹配（繁简折叠 + 罚分置信度门限）；支持逆向（mode 6）、安全降级高级（mode 7）与过滤代码弹幕（mode 8/9），4K 渲染画刷 alpha 下沉消除离屏表面。
- **AI 与外挂字幕**：补齐实时字幕断联通知、2 路翻译限流与非阻塞释放；外挂字幕保留多说话人重叠时间轴与跨集代次防护；音频提取增加 30s 停滞看门狗。

### 5. 详情页自动跨站片源整合与多级缓存提速（W8）
- 进入详情页后自动后台可取消整合多站同名片源（流式回填「片源」选择器，保留手动「查找换源」刷新与 UIA 名称），遵循「设置 → 网络 → 跨站搜索并发」（1–36）；新增 4 分钟有界详情缓存、`SharedRequests` 去重与 `SeedDetailCache`（已预载候选切源零网络请求）；扩展分类缓存至 1–3 页，并行加载收藏/历史与详情并渐进展开网盘线路。

### 6. 爬虫引擎并发优化、七仓 1.0.2 随包资源与全仓实网缺陷根治（W4 & W5）
- **Java `catvod-engine` 性能与字节码修复**：`Bridge.java` 解除 `computeIfAbsent` 桶锁与单站全方法串行（8 并发同站实测提速 **7.44x / -86.6%**）、新增 `SPIDERS`(64)/`loadedJars`(12) 有界 LRU 与零 DOM 紧凑 JSON 输出；`ExternalJarLoader` 升级流式哈希、24h TTL + ETag/304 与 32 包/256MB 磁盘 LRU；JVM 参数升级 G1GC + `-Xmx512m` + C2 JIT；`JvmFrameRepair` 根治三项 `dex2jar` 字节码违规（DEX `invoke-super` 自递归 `StackOverflowError`、Java 8 接口桥接 `ClassFormatError 0x1041`、接口静态方法 `IncompatibleClassChangeError`），并补齐 `SpiderApi`、`Build.ID`、`Looper.myLooper`、`KeyEvent.Callback`、`Shader`、`TextPaint`、`BroadcastReceiver`、`ProgressDialog`、`AsyncTask`、`DexClassLoader` 宿主契约。
- **七仓适配与 C# 原生修复**：产出全部 7 仓 1.0.2 正式随包资源（肥猫 41、摸鱼 104、潇洒 116、小虎斑 146、饭太硬 50、嗷呜 85、王二小 98，共 640 站点规则），接入 `preferredFlag` 线路排序与补充直播源 `lives`；修复 `BilibiliVodProvider` 公开搜索/详情/播放补齐 `buvid3` + WBI 解决跨仓 `HTTP 412`；修复 `JsSpiderClient` 识别本地重命名 drpy2 运行时及解压 base64-zlib 规则，严禁远程仓 `file://` 越权；`GuaziVodProvider` 原生支持 `csp_Gz360`；`WoggNativeProvider` 改为按主机限速并消除 `BrowsingContext` 泄漏。

### 7. 安全、网盘、自建库、直播、投屏、主题高对比度与安装器治理（D6/D8/D9/D10/W9）
- **安全与隐私**：`MediaServerService` 禁止 WebDAV DTD/XXE、严拒 NAS `..` 路径穿越、跨源重定向剥离认证头、历史封面剥离 `api_key`；`Diagnostics.Redact` 扩充 `rtsp/smb` 凭据、`X-Emby-Token`、`SESSDATA`/`bili_jct` 脱敏；`DatabaseService.GetSettingsByPrefixAsync` 过滤敏感键；`WM_ENDSESSION` 同步刷盘 WAL 与日志。
- **网盘、直播、投屏与下载**：修复阿里并发 401 丢一次性 `refresh_token`、百度 LRU 淘汰、夸克释放 `_jarLock` 跨网络等待；补齐 XMLTV `<channel><display-name>` 映射与跨组多线路切台；投屏隔离单网卡异常、钳制音量与完整卸载清理；HLS 下载升级 4 并发 + 3 次退避重试与 `HEAD`/`Range: 0-0` 扩展名探测。
- **UI 高对比度与生命周期**：补齐 `Styles/Controls.xaml` 全部 90 项 `HighContrast` 缺失键（`Tokens.xaml` 73/73/73 与 `Controls.xaml` 108/108/108 三主题 1:1 校验纳入回归）；修复 `DialogKit`、`NavigationMotion` 虚拟化泄漏、托盘最小化停动效与内存回收、`GlassOpticsEngine` / `SolarFieldVisuals` Composition COM 释放、`LibraryPage` `async void` 保护；安装器 `TV.iss` 补删 `repositories`，`TV-Update.iss` 补齐 9 项音频/ISO 关联；清理全部零引用死代码与孤儿资源包。

## 验证记录（严格分级）

- **构建通过**：`dotnet restore src/TV/TV.csproj --locked-mode` 与 `Release x64` 构建 **0 警告、0 错误**；Java `catvod-engine-1.0.0.jar` 由 JDK 17 Maven 打包通过。
- **离线与契约回归通过**：
  - `scripts/run-release-regressions.ps1 -VerifyDefaultService`：**581/581 项全部通过**（含七仓适配回归、默认中继实测、三主题 1:1 校验、安全/EPG/脱敏/片头片尾/详情聚合/W2/W3/W7 回归）；
  - `scripts/run-catvod-regressions.ps1`：**15/15 组共 876 项全部通过**；
  - `server/dandanplay-relay/worker.test.mjs`：**16/16 通过**；`scripts/test_site_matrix.py`：**4/4 通过**；
  - `scripts/validate-repo-packs.py --verify-sha`（随包与暂存仓）：**7/7 零错零警通过**；`scripts/run-pack-import-smoke.ps1`：**7/7 ZIP 导入并启用通过（14 项激活检查、饭太硬双入口）**；
  - `scripts/Test-PageNavigationSmoke.ps1` 与 `scripts/Test-LocalFileRelaunch.ps1`：**双通过**。
- **接口解析与短样本实播解码通过（七仓 657 项全量扫测 + 七仓全覆盖实播解码）**：
  - 六大弹幕源端到端实时拉取：弹弹play 主中继（5,993 条）、B 站 64 位 `aid`/`cid`（3,600 条）、腾讯视频（30,000 条）、爱奇艺（13,649 条）、爱壹帆（3,216 条）、人人视频（2,217 条）；
  - 七仓 657 项全量实网探测（去重后记录于 `docs/项目经验/专题/repository-debug-matrix.csv`）：首页 426 `SAMPLE`、分类 390 `SAMPLE`、搜索 212 `SAMPLE`、详情 292 `SAMPLE`、播放 **232 `RESOLVED` + 13 `SAMPLE` 真实解码**，覆盖全部 7 仓（肥猫 `csp_Bili`/`csp_Gz360`/`一起`、摸鱼 `bili`、潇洒 `漫国动漫`/`瓜子影视`、小虎斑 `miaokan`、饭太硬 `瓜子`/`花生`、嗷呜 `JinPai`/`DMxigua`、王二小 `WexAiWenCai`/`AiNewLibvio`，均输出 233–284 视频帧与有效音频缓冲、时钟推进 3650–4472 ms）。
- **长时连续播放·拖动·音画同步与播放态缩略图在线实测通过**：
  - `playback-stability-regressions.cs` 四模式（`online-direct` / `online-resolved` / `local` / `paced-proxy`）覆盖公网 HLS、DASH 与本地 1080p MP4：**3×36 = 108/108 全部通过**（`MainPlaybackActive=true` 播放态缩略图全出图，Shaka DASH 拖动恢复由 10012ms FAIL 降至 2952ms 且 `LostAudioBuffers=0`，HLS `maximumSeekSettleMs=843ms`，`paced-proxy` `LostAudioBuffers=0`）。
- **真实桌面 WinUI 在线播放实机验证通过**：
  - 独立 `TV_DATA_ROOT` 启动 `TV.exe`：自动匹配启用随包 `feimao-desktop v1.0.2` → 加载实时 `csp_Gz360` 首页 → 进入详情页自动后台跨站整合片源（「正在整合片源… 已找到 2 个」）→ 硬件解码（`d3d11va`/`direct3d11`，HDR surface）在线起播并绑定音轨 → 实测播放态/暂停态进度条悬停、快进 5 秒、暂停/恢复与 3s 沉浸隐藏 → `WM_CLOSE` 在 0.36s 内完成全服务释放并退出码 0，无 `last-error.log`。

## 已知限制与外部边界

- **上游与第三方站点边界**：第三方站点域名失效、HTTP 403/404/409/5xx、TLS 证书不匹配/握手中断、反爬验证及需登录网盘/账号权益均属上游边界，应用如实提示，不绕过 TLS 校验或破解 DRM。
- **Android 闭源二进制边界**：依赖 Android ARM64 `.so`（如 `FishGuard`、`awenc-v8.so` 未移植原生方法）或 Linux ELF 守护进程（如摸鱼 `goproxy-android-amd64`、`pvideo-x86_64`）的外部站点无法在 Windows 原生加载，客户端通过说明卡或原生替代适配器诚实处理。少数深度依赖 `drpy2.1` 自定义第三方 `drpy-core-lite.min.js` 闭包的规则脚本仍存在执行差异。
- **备用弹幕中继运维提醒**：主中继 `https://danmaku.cryoconite.cn` 实测正常；备用节点 `https://liuguang-danmaku.804758625.workers.dev` 当前因上游拒收/密钥配置返回 `502 upstream-403`，需在 Cloudflare Dashboard 核验环境变量或切至国内边缘节点。

## 下载

- `TV-Setup-2.2.2-x64.exe` 为 Windows x64 完整安装包。
- `TV-2.2.2-win-x64-portable.zip` 为免安装便携包。
- 两个 `.sha256` 文件为对应包的校验值。
