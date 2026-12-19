# 验证与发布

## 本地检查

使用 [开发指南](development.md) 的常规 Release 输出。完整发行需使用带对应运行时的安装目录核对捆绑组件。

```powershell
git diff --check
pwsh -File scripts/check-docs.ps1
pwsh -File scripts/Test-PublishedAssets.ps1 -AppDirectory $app
pwsh -File scripts/run-release-regressions.ps1 -AppDirectory $app
pwsh -File scripts/run-release-regressions.ps1 -AppDirectory $app -WidgetsOnly -VerifyWidgetNetwork
pwsh -File scripts/Test-PageNavigationSmoke.ps1 -AppDirectory $app
```

常规回归可按变更范围先跑 `-RepositoryAdaptationOnly`、`-DesktopOnly` 或 `-WidgetsOnly`。测试组件联网时确认公开站点有有效条目，不能将环境断网计作成功。安装后再做 `-VerifyBundledRuntimes`。站点变更同时检查 Java 目录桥、网络边界和[实际媒体样本](repository-site-adaptation.md)。

### 播放与主窗口

- 通过 `scripts/run-playback-stress.ps1` 和已知音视频样片检查冷起、连续播放、暂停、倍速、快速定位、弹幕与限速代理。比较掉帧增量时也保留首帧之前和刚打开时的数据。
- 单独用 `-p:WinUIPlaybackQA=true` 构建，指定独立输出目录。使用无账号、含仓库配置的临时数据夹作为 `-FixtureDirectory`。离线窗口场景可先用 `pwsh -File scripts/New-WinUIFixture.ps1 -AppDirectory $app -Destination $fixture` 创建独立样本。它包含一个本地仓库，禁止指向已有目录。测首次播放前在 `artifacts` 下为该测试输出单独建立插件索引，记录缓存状态。用 `scripts/run-winui-playback.ps1` 分别运行长暂停、连续定位和 `-Site CloudFixture -Media <样片> -Hover`，检查真实图像、时间误差、悬停时的声音和关闭。一次只开一个测试窗口。对 CloudFixture 或使用内存音频的真实站点追加 `-SteadySeconds 55` 可在操作前连续观察 55 秒，普通样本可选 12–120 秒，指定长片类型后可选 12–1800 秒。使用长度足够的样片。测试同时记录 UI 调度、[DXGI 提交次数](https://learn.microsoft.com/en-us/windows/win32/api/dxgi/nf-dxgi-idxgiswapchain-getlastpresentcount)、解码器统计和 GC 停顿。独立帧队列按成功提交次数和队列丢帧另行计数。检查锁帧、解锁、显示回调间隔，以及超时帧的纹理上传、绘制和提交耗时。连续定位时分别列出落点耗时 TimingsMs 和恢复推进耗时 ProgressMs。连续跳转和恢复同时记录新画面首次提交及后续间隔。任一步出现 3 帧及以上集中丢失、独立队列丢帧或持续画面提交间隔超过 500 毫秒，需要复核。保留更小的解码丢帧数。使用内存音频并加上 `-TraceNative` 时，还会记录原生 D3D11 首次等待及超过 12 毫秒的帧等待。异常发生时单独写入事件行，持续长播每分钟记录一次，切换媒体会话会中止同次稳态验收。提交计数用于定位停顿，不等于显示器实际刷新时间。受控本地样片或已固定类型、作品编号且只向内存解码的长片可加 `-TraceNative`，将标准错误的接收时间和事件类别写到 `native-events.log`，与 `diagnostic.log` 中的预览、播放及关闭事件对照。内存音频诊断会定期刷新进程内的原生输出流。接收时间仍受缓冲、管道和调度影响。另在缩略图解码器的原生日志回调中记录分类和时刻，以区分缓冲输出和实际解码阶段。
- `scripts/run-winui-lifecycle.ps1` 默认循环切页。用 `-Scenario DesktopLayout` 检查不同窗口宽度、字号、主题、光心与离线模拟的 B 站账户切换。在本地设置 `TV_QA_BOARD_EDIT=1` 后，DesktopLayout 还会在主导航「我的频道」停留至多 85 秒，供手动验证右键、拖动和取消。常规测试核对默认放映室首次加载、单个小部件改绑片单与筛选、布局草稿、取消还原、8 种样式的三档尺寸和组件移除后的状态。只在该次临时目录写入 `resume.qa` 可提前继续。用 `-Scenario PlayerLayout` 检查主窗口、全屏、画中画和暂停返回，核对画面帧、解码音频和控件范围。恢复窗口后，在 1.5 倍速下展开「解码、渲染与画质」，检查实际子菜单各行边界。暂停时切换软硬解，继续后切回，检查媒体地址、播放状态、进度、音轨、字幕轨、倍速及设置回写。用 `-Scenario PresenterTiming` 在相同切换时序下停用 XAML 抓帧，对照画面丢帧和音频计数。用内存音频跑布局时，核对 0、9、10、35、99、100% 的文字和轨道位置，检查失去离开事件、静音恢复、键盘焦点和缩略图撤回。用 `-Scenario LineRecovery` 检查上游 410 后同集换线和断点。用 `-Scenario OutputLoss` 检查无播放设备时的视频、暂停恢复和悬浮预览。按场景指定 `-Mode software` 或 `-Mode hardware`。
- 使用上述 QA 构建和隔离目录运行 `scripts/run-winui-lifecycle.ps1 -Scenario RepositorySync`，在临时副本中替换站名、目录和检索开关，再验证站点增删、首页数据和搜索范围。测试窗口自动关闭。
- 真实站点以超过 30 分钟的电视剧、动画和电影为样本。给 `scripts/run-winui-playback.ps1` 传入 `-AppDirectory`、`-FixtureDirectory`、`-OutputDirectory`、`-Processors` 和 `-DecodeToMemory`。电视剧用 `-Site JPian -Genre drama`，电影用 `-Site JPian -Genre movie`，动画用 `-Site DMmodu -Genre animation` 与 `-Site giri -Genre animation`。用 `-SamplePage` 选候选页，脚本记录随机种子并打乱片单，再在所选线路上抽集。排除明显的短剧、解说、预告与动态漫，复核片名，播放器实际读出的片长必须超过 30 分钟。复测用 `-SampleSeed`、`-SampleRank`、`-SampleLine` 与 `-ExpectedSampleId`，源端变更后要再次核对片名和集号。对有插播的原片，同时核对 `window.jsonl` 中的 `cleanup`、实际播放时长与跳转后的音画。清单识别与播放验收分别记录。
- 分片阻塞测试使用本机 200 秒连续音画样本，`index.m3u8` 包含 50 个 4 秒的独立分片，文件依次为 `chunk-000.ts` 至 `chunk-049.ts`。给 `scripts/run-winui-playback.ps1` 传入 `-Site CloudFixture -Media <清单> -DecodeToMemory -SteadySeconds 16`，分别追加 `-SeekDuringStall` 和 `-StopDuringStall`。再加 `-DisableSmartPrefetch` 各跑一次。第 6 片只传开头，随后停 34 秒。检查快进目的片在阻塞期间已请求且 3.5 秒内音画推进，单独停止在 2.5 秒内完成。检查自动退出和后续重开。
- 长稳态用 `-SteadySeconds 1800`。从片头正常播放，稳态期间不得定位或更换媒体会话。实际时间与播放位置都至少推进 30 分钟，两者之差最多 2 秒。解码 PCM 累计时长与媒体推进之差最多 1 秒。UI 调度、画面提交间隔和回调间隔分别验收。暂停和连续拖动分开看定位回报 `settleMs` 与画面、PCM 和时钟共同推进耗时 `progressMs`，后者含 150 毫秒时钟推进阈值。门槛仍包括时间戳告警和丢缓冲。
- 用 `scripts/run-winui-lifecycle.ps1 -Scenario PairedCast` 和本地带音轨的 MP4（至少 45 秒）检查按钮、旧码撤销、浏览器播放、短时重连、暂停接回与反向发送。用相同样本加 `-Scenario CastReception` 另测实际接收页。通过界面开启接收、打开扫码框、拒绝后再接收、远端控制、逐项替换、清理和关闭。验证迟到的旧指令不能回滚定位，暂停静音首开后能恢复原音量。测试续传时中断第二段并丢弃一次已写入的回执，比较完整原件与接收文件的 SHA-256。另测主动取消和关页后的回收。仅限带测试标记的独立目录。电脑端 PCM 只进内存，浏览器在导航前静音。随后在同一页面按原生、增强、音乐、增强、原生、增强的顺序切换。逐次验证新媒体时间、音轨、输出类型及至少 8 次视频提交。可给完整回归脚本加 `-VerifyCastDiscovery`，在可用的局域网接口上检查本机测试接收端的五次定向 SSDP 应答，含手动刷新。单独记录真机 Safari、局域网、实际扬声器和无线接收端验证范围。
- 用 `-Scenario SportsSchedule` 做瓜子体育公开赛程的主窗口联网检查，验证当日条目、详情和原站入口，不据此认定体育视频可播。小虎斑参考配置下运行 `-Scenario RenderedCatalog`，确认看剧 AI 与懂片帝的分栏、追剧周表及作品链接均按原站隔离。
- 当没有可用的扬声器端点时，只有明确传入 `-DecodeToMemory` 才使用测试音频回调。验证非零 PCM、时钟、定位和音画推进，单独注明实际输出设备、听感和回环采集未测。CI 也采用该模式。不要改系统音量或把静音当成音频通过。
- 构建正式包时，先裁剪插件，再用独立的 PowerShell 进程调用 `scripts/New-LibVlcPluginCache.ps1`。仅索引随包的 x64 插件，不打开音视频。用 `scripts/Test-PublishedAssets.ps1 -AppDirectory $app -RequireVlcCache` 校验发布树和安装结果。插件列表、路径或修改时间变化后应重新构建。仍保留 LibVLC 对陈旧索引的扫描回退。
- 测试结束重新构建常规 Release。`Test-PublishedAssets.ps1` 从程序集元数据拒绝测试入口，核对协议、免责声明、扫码发送与接收页面、内置组件、默认放映室的两份图片、缺图插画、MiSans 字体及许可。完整检查清单见[3.0 复验](项目经验/复验/流光影院3.0-2026-12-14.md)。

- 在同一套隔离窗口夹具运行 `-Scenario CoverReuse`，核对冷加载、两处共用封面、恢复损坏磁盘项、请求头隔离与跨域跳转。需要联网检查真实封面时另用 `CoverLoading`。两种场景分别报告服务与缓存状态。

### 高码率和独立音轨

用 [New-SplitClockFixture.ps1](../scripts/New-SplitClockFixture.ps1) 的 `-OutputDirectory` 生成 128 秒 1440p60 画面和三条独立 AAC 轨道。在另一个终端运行 `node scripts/av-clock-fixture.mjs <样片目录>`。端口 41793 仅供本机合成样片使用。主窗口仍使用独立 QA 构建、隔离的 `TV_DATA_ROOT`、测试仓库和正常的 `-Media` 参数。

- 内存输出使用 `-Site CloudFixture -SplitClock steady -DecodeToMemory -Hover -SteadySeconds 40`。分别记录起播损失、持续播放、悬停预览和关闭。结合 `short`、`long`、`early`、`audio` 和 `jitter` 复测短抖动、长断流与音频迟到。
- 系统音频链路使用 `-Site CloudFixture -NativeClock jitter -SteadySeconds 80`，另用 `-NativeClock outage -SteadySeconds 76` 检查暂停与恢复。应用默认静音。同样的 `-NativeClock` 场景可另加 `-UseDirectSound` 对照系统兼容后端，隔离配置只影响本次进程。`window.jsonl` 在损失计数变化时记录进度、缓存、音轨与画面，另保留暂停前快照和恢复时刻。两类检查单独运行，不改系统音量。仅在用户明确允许时用 `-AudibleProbe` 对合成样片做短时低音量检查。
- 在常规构建上用 `scripts/run-release-regressions.ps1 -ClockMode proxy-pause -ClockNetwork jitter -PlaybackStressSeconds 80` 单独复验静音设备输出。用 `-ClockMode proxy -ClockNetwork jitter -DecodeToMemory -PlaybackStressSeconds 88` 检查波形。两者都使用正式的分片并发上限。分离音轨只有在持续丢包、冲刷和漂移同时达标时才允许跳过原地校时，重开次数仍限一次。
- 核对单调时钟、播放进度、音频缓冲、连续迟到、冲刷、静音插入、丢帧及自愈次数。发生手动暂停、定位、选择音轨或更换媒体时，旧操作不能复写当前进度或自动恢复声音。保留首帧和异常窗口的原始计数。

### 双端联动与 Android 发行

本机签名后可用 `scripts/Test-AndroidApkUpgrade.ps1 -Apk <候选包> -Profile phone`，再用 `-Profile tv` 复查大屏。基线是本机归档的 Android 3.0.3 原包。脚本核对基线摘要、双方签名和版本，在空白只读模拟器临时盘导入本机测试仓、收藏并播放后覆盖安装。检查 UID、首次安装时间、主题或大屏布局、观看记录、收藏与续播，电视端还需打开九键搜索。宽屏 AOSP 布局测试不能证明实体电视自动识别或真实蓝牙配对保留。

- [Android 项目](https://github.com/binchen6/Liuguang-Cinema-Android)独立维护，放在本地 `Android` 子目录或通过参数 `-AndroidDirectory` 指向其他检出目录。电脑端不能依赖该目录才能构建。参照[构建与验证说明](https://github.com/binchen6/Liuguang-Cinema-Android/blob/main/CONTRIBUTING.md)准备公开资源和 SDK。
- 先运行 `scripts/test-site-link-jvm.ps1`。再用专用模拟器的调试包分别运行局域网与媒体 `scripts/test-site-link-android.ps1 -Serial <模拟器序列号> -VerifyMedia`、USB 数据线 ADB 反向隧道 `-Cable` 与蓝牙中继 `-RadioRelaySerial <第二台模拟器>`。传入 `-RadioRelaySerial` 时，第二台模拟器只转发蓝牙连接中的加密流量（Android 17 模拟器需同时授予 `ACCESS_LOCAL_NETWORK`）。模拟器不能覆盖物理蓝牙适配器、网卡切换和厂商后台策略。
- `scripts/test-android-cast.ps1` 接收 `-Serial`、`-AppDirectory`、`-FixtureDirectory` 和 `-Media`。用临时配置和自制样片检查双向投屏、重新选集、暂停和取回。以上两项设备脚本退出时恢复 `TV_DATA_ROOT`，清理本次启动的进程和临时邀请。启动蓝牙测试前检查两台模拟器的 `dumpsys bluetooth_manager` 均为 `ON` 且仍互相绑定。若日志出现 `Unable to connect to packet streamer`，先检查虚拟网络服务的临时目录与端口，再启动两台模拟器。只在绑定和授权范围内交换数据，密钥、登录状态和媒体凭据不得出现在日志或发布物中。
- 按[四套布局与遥控路径](项目经验/专题/多端设计/Android与TV.md)和[验收表](项目经验/专题/多端设计/状态与验收.md)逐项验证。Android 独立发版。联动改动需验证两端分批、重连、不同步范围和旧端降级。使用 `-BulkSync` 复查超过两批的收藏，虚拟与实体蓝牙分开记录。主分支通过后建空附件正式版草稿，再推新标签。核对标签 CI 归档的提交和摘要，用原发行证书签名，下载草稿复核 APK 与原生组件源码。[Windows 3.0.9](releases/release-3.0.9.md) 走下方 Windows 工作流。
- Android 补丁用 `Test-ReleaseApk.ps1 -Signed -UpgradeFrom` 同时核对生产包名、更大的版本码和新旧平台证书。公开前在保留数据的手机与电视上实装。公开后用旧版在「我的 → 关于流光影院」实际检查，跟随发布页下载并由系统确认更新。记录 UID、首次安装时间、仓库、播放记录、收藏、偏好与绑定是否保留。关闭电脑同步，避免把重新同步计作原地保留。参见[双端 3.0.6 与 Android 3.0.2 复验](项目经验/复验/双端3.0.6与Android3.0.2-2026-12-17.md)与[3.0 到 3.0.1 的复验](项目经验/复验/Android3.0.1-2026-12-17.md)。

发版前双端以正常应用入口进行人工验收，测试用例仅作辅助。两端分别打新版本、构建、验收与归档，更新记录写明各自的改动和联动兼容性。Windows 同时检查主窗口、站点读取、解码、安装升级和配对前后的行为。人工检查导航、所有设置分区、键盘、返回、弹层、深浅主题与小屏、大字，再按协议和媒体类型分层抽查七仓首页、刷新、搜索、详情、换线、画质、授权、续播与三路联动。记录真实失败和未测设备，不以“无 bug”替代验收证据。

Android 站点修复另跑 `HomeDeviceTest` 的切仓搜索、显式刷新和详情自动查源，`VaultDeviceTest` 的分集进度保留，以及 `PlayerSettingsDeviceTest` 的并发设置和清晰度交互。七仓地址仅通过私有管道写入调试包缓存，`DirectoryInventoryDeviceTest` 的清单与场景回归分开运行；记录逐行失败、目录专用和授权交互，不把解析地址计为解码通过。真实网盘扫码、物理蓝牙、手机/电视覆盖升级未完成时不得正式公开，保留候选包与明确未测范围。

Android 高帧率回归使用 `qa/make-hfr.ps1` 复用素材，`qa/Test-Hfr.ps1` 仅接受独立的游客包，按正常网络、短时降速和持续带宽不足分别记录。不能把地址解析、首包、播放时钟、解码器交帧和屏幕实际显示混为一项。命令和数据定义见 Android 仓库的 CONTRIBUTING.md。

### 安装与升级

适配包分两路验收。先带旧版在线包升级应用，验证随包更新、线上版本确认、重启与再次检查。另用正式标签索引和独立目录验证实际下载、校验及替换，确保没有命中内置副本。分别记录在线索引来源、成功数、失败数和解压文件比对结果。复测 Windows 返回直连和明确配置代理的场景。见[3.0.1 升级实测与待办](项目经验/复验/3.0.1升级实测与待办.md)。

- 本地试包用 `scripts/build-installer.ps1 -ForceFullUpdate -ReleaseDirectory artifacts/installers/<独立子目录>`。安装器编译暂存目录要建在已校验的输出目录下。同一磁盘上的移动会保留文件的原完整性标签。禁止通过关掉保护或忽略标签检查解决安装失败。
- 用 `scripts/Test-InstallerLaunchSpeed.ps1 -InstallerPath <安装包> -Runs 4 -AssertIssSettings` 检查两个安装脚本及可见向导。分别报告进程创建、启动命令返回和窗口可见时间。默认冷、热上限是 2500、1000 毫秒，CI 显式指定 3500、1200 毫秒。请保留第一次结果。系统检查、文件签名、磁盘和运行负载都可能影响结果，不能把任一区间直接归因于安全软件。
- 在独立用户环境验证全新安装和卸载。Windows 发布任务用新建的临时数据目录执行注册版卸载，传入 `/KEEPDATA`，检查主程序、随附运行时和字体移除且测试数据完整保留。用户当前会话内测试便携覆盖时使用 `/PORTABLE /NOICONS /NORELAUNCH /NOCLOSEAPPLICATIONS` 与明确的隔离目标目录，确认旧清单文件被清理、自建文件保留。再核对附件哈希、全量文件、中文路径启动和本地媒体二次唤起。
- 本机有正在使用的注册版时，运行 `scripts/Test-FullInstallerUpgrade.ps1 -PortableOnly`，增量脚本 `scripts/Test-IncrementalUpgrade.ps1` 省去 `-BaseInstallerPath`。两者都显式指定测试目录，仅读核对安装记录与文件关联。测试进程退出和 DLL 占用的用例只针对临时副本。注册版升级留给独立用户或 CI。注册表备份或恢复核对失败时应报告失败并保留回退文件，不得重建整个扩展名关联项。

补测 `-Scenario CoverLoading` 和 `-Scenario SeedVerification`。前者核对图片解码与真实控件，后者用本地页面检查验证窗口，不能据此宣称上游已放行。QA 编译后必须另做未定义 `WINUI_PLAYBACK_QA` 的正式构建，再运行安装包和便携版检查。

## GitHub 正式发布

Windows 流水线运行适配包校验时，保持该步骤的 `PYTHONIOENCODING=utf-8`。重定向输出时按系统代码页编码可能导致中文报告写入失败。Java SQLite 回归须用独立进程读回中文路径下的原数据库。

1. 对照上一个公开版本整理 `docs/releases/release-<版本>.md`，同步 Directory.Build.props。核对远端提交、标签与发行状态。确认无敏感内容，检查主文档和经验。
2. 先创建同名、无附件的 Release 草稿，关闭预发行标志。使用正式版本号和新标签。推送目标提交和新标签，检查[发布工作流](../.github/workflows/release.yml)。
3. 检查构建、安装、升级、回归及附件上传。内置组件发布至主分支后，在对应提交上运行 `run-release-regressions.ps1 -AppDirectory $app -WidgetsOnly -VerifyPublishedWidgets`。逐个核对官方下载地址与包内脚本，以独立目录的临时旧版本验证更新预览、确认替换和重新读回。用 `scripts/archive-release.ps1 -Tag <标签>` 归档到本机 `artifacts/installers`。逐项验证安装包、便携包、适用的增量包和 SHA-256。完整更新不得混入增量包。
4. 只有验证通过才从草稿直接公开为正式版，并设为 Latest。核对远端提交、标签、正式版标志、更新通道、下载地址及资产清单。七仓适配包有变动时，主程序发布后再发布同版 ZIP 和索引，核对两端 SHA-256。失败保留草稿和日志，避免改写公开标签或覆盖其他版本。撤回后明确基线，验证保留版本仍可下载。

更多细节见 [构建与归档](项目经验/专题/development.md) 和 [签名与系统提示](项目经验/专题/smart-app-control.md)。

安装器的共用逻辑位于 `installer/Common.iss`。完整和增量脚本共享关闭进程、文件锁及安装边界检查（含 UNC 与映射网络盘 `DRIVE_REMOTE` 预检跳过）；增量脚本在默认路径不存在 `TV.exe` 时继续回退到快捷方式查找。发布流水线检查六份主文档和链接、七份内置适配包、Java 目录兼容、中继生成物、升级与安装后回归。外部参考包未配置时只执行不需要该资源的 Java 组，不能计作完整的外部协议实测。详见 [旧版恢复与升级](项目经验/旧版恢复与升级.md) 与 [七仓与深度优化](项目经验/复验/七仓适配与深度优化-2026-12-14.md)。
