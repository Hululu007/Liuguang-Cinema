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
- 单独用 `-p:WinUIPlaybackQA=true` 构建，指定独立输出目录。使用无账号、含仓库配置的临时数据夹作为 `-FixtureDirectory`。用 `scripts/run-winui-playback.ps1` 分别运行长暂停、连续定位和 `-Site CloudFixture -Media <样片> -Hover`，检查真实图像、时间误差、悬停时的声音和关闭。一次只开一个测试窗口。对 CloudFixture 追加 `-SteadySeconds 55` 可在操作前连续观察 55 秒，取值 12–120 秒。使用长度足够的样片。测试同时记录 UI 调度、[DXGI 提交次数](https://learn.microsoft.com/en-us/windows/win32/api/dxgi/nf-dxgi-idxgiswapchain-getlastpresentcount)、解码器统计和 GC 停顿。提交计数用于定位停顿，不等于显示器实际刷新时间。仅限受控样片可加 `-TraceNative`，将标准错误的接收时间和事件类别写到 `native-events.log`，与 `diagnostic.log` 中的预览、播放及关闭事件对照。接收时间受缓冲、管道和调度影响。另在缩略图解码器的原生日志回调中记录分类和时刻，以区分缓冲输出和实际解码阶段。
- `scripts/run-winui-lifecycle.ps1` 默认循环切页。用 `-Scenario DesktopLayout` 检查不同窗口宽度、字号、主题、光心与离线模拟的 B 站账户切换。用 `-Scenario PlayerLayout` 检查主窗口、全屏、画中画和暂停返回，核对画面帧、解码音频和控件范围。用 `-Scenario PresenterTiming` 在相同切换时序下停用 XAML 抓帧，对照画面丢帧和音频计数。用 `-Scenario LineRecovery` 检查上游 410 后同集换线和断点。用 `-Scenario OutputLoss` 检查无播放设备时的视频、暂停恢复和悬浮预览。按场景指定 `-Mode software` 或 `-Mode hardware`。
- 当没有可用的扬声器端点时，只有明确传入 `-DecodeToMemory` 才使用测试音频回调。验证非零 PCM、时钟、定位和音画推进，单独注明实际输出设备、听感和回环采集未测。CI 也采用该模式。不要改系统音量或把静音当成音频通过。
- 测试结束重新构建常规 Release。`Test-PublishedAssets.ps1` 从程序集元数据拒绝测试入口，核对协议、免责声明、内置组件、缺图插画、MiSans 字体及许可。完整检查清单见[3.0 复验](项目经验/复验/流光影院3.0-2026-12-14.md)。

### 安装与升级

- 本地试包用 `scripts/build-installer.ps1 -ForceFullUpdate -ReleaseDirectory artifacts/installers/<独立子目录>`。安装器编译暂存目录要建在已校验的输出目录下。同一磁盘上的移动会保留文件的原完整性标签。禁止通过关掉保护或忽略标签检查解决安装失败。
- 用 `scripts/Test-InstallerLaunchSpeed.ps1 -InstallerPath <安装包> -Runs 4 -AssertIssSettings` 检查两个安装脚本及可见向导。分别报告进程创建、启动命令返回和窗口可见时间。默认冷、热上限是 2500、1000 毫秒，CI 显式指定 3500、1200 毫秒。请保留第一次结果。系统检查、文件签名、磁盘和运行负载都可能影响结果，不能把任一区间直接归因于安全软件。
- 在独立用户环境验证全新安装和卸载。Windows 发布任务用新建的临时数据目录执行注册版卸载，传入 `/KEEPDATA`，检查主程序、随附运行时和字体移除且测试数据完整保留。用户当前会话内测试便携覆盖时使用 `/PORTABLE /NOICONS /NORELAUNCH /NOCLOSEAPPLICATIONS` 与明确的隔离目标目录，确认旧清单文件被清理、自建文件保留。再核对附件哈希、全量文件、中文路径启动和本地媒体二次唤起。

## GitHub 预发行

Windows 流水线运行适配包校验时，保持该步骤的 `PYTHONIOENCODING=utf-8`。重定向输出时按系统代码页编码可能导致中文报告写入失败。Java SQLite 回归须用独立进程读回中文路径下的原数据库。

1. 对照上一个公开版本整理 `docs/releases/release-<版本>.md`，同步 Directory.Build.props。核对远端提交、标签与发行状态。确认无敏感内容，检查主文档和经验。
2. 先创建同名、无附件的 Release 草稿，标明预发行。beta 采用完整更新。3.0.0 同样在发布说明中保留 `[FORCE-FULL-UPDATE]`，推送目标提交和新标签，检查[发布工作流](../.github/workflows/release.yml)。
3. 检查构建、安装、升级、回归及附件上传。内置组件发布至主分支后，在对应提交上运行 `run-release-regressions.ps1 -AppDirectory $app -WidgetsOnly -VerifyPublishedWidgets`。逐个核对官方下载地址与包内脚本，以独立目录的临时旧版本验证更新预览、确认替换和重新读回。用 `scripts/archive-release.ps1 -Tag <标签>` 归档到本机 `artifacts/installers`。逐项验证安装包、便携包、适用的增量包和 SHA-256。完整更新不得混入增量包。
4. 只有验证通过才公开，核对远端提交、标签、预发行标志与下载文件。失败保留草稿和日志，避免改写公开标签或覆盖其他版本。撤回后明确基线，验证保留版本仍可下载。

更多细节见 [构建与归档](项目经验/专题/development.md) 和 [签名与系统提示](项目经验/专题/smart-app-control.md)。

安装器的共用逻辑位于 `installer/Common.iss`。完整和增量脚本共享关闭进程、文件锁及安装边界检查（含 UNC 与映射网络盘 `DRIVE_REMOTE` 预检跳过）；增量脚本在默认路径不存在 `TV.exe` 时继续回退到快捷方式查找。发布流水线检查六份主文档和链接、七份内置适配包、Java 目录兼容、中继生成物、升级与安装后回归。外部参考包未配置时只执行不需要该资源的 Java 组，不能计作完整的外部协议实测。详见 [旧版恢复与升级](项目经验/旧版恢复与升级.md) 与 [七仓与深度优化](项目经验/复验/七仓适配与深度优化-2026-12-14.md)。
