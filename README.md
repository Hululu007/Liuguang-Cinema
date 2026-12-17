# 流光影院 · Liuguang Cinema

[下载](https://github.com/binchen6/Liuguang-Cinema/releases) · [3.0.8 更新记录](docs/releases/release-3.0.8.md) · [Android 版](https://github.com/binchen6/Liuguang-Cinema-Android) · [九个使用场景](docs/项目经验/专题/showcase.md) · [文档中心](docs/README.md) · [项目经验](docs/项目经验/README.md) · [开发规则](AGENTS.md)

流光影院是一款 Windows x64 桌面播放器。你可以播放本地文件，导入自己有权使用的点播仓库和直播列表，连接媒体服务器、网盘和哔哩哔哩，或把手机上的视频投到电脑。全新安装从空片库开始。

配合 [Android 3.0.2](https://github.com/binchen6/Liuguang-Cinema-Android/releases/latest)，电脑可通过局域网、USB 数据线（ADB 反向本地回环，非 USB 网络共享）或经典蓝牙请求手机读取已授权的站点。视频仍在电脑上按本机设置播放。[查看连接与同步指南](docs/项目经验/专题/多端设计/安卓手机辅助读取.md)。

[![流光影院 3.0.1 的点播首页](docs/assets/promo/01-hero-cinema.png)](docs/项目经验/专题/showcase.md)

## 从哪里开始

| 想做的事 | 操作 |
| --- | --- |
| 导入片源 | 打开「设置 → 片源」，选择「导入链接」或「本地导入」。仓库和适配包分开管理，适配包不含视频资源。未加载对应仓库时可根据提示去导入。 |
| 用手机协助读取 | 在「设置 → 片源 → 站点解析深度联动」选择连接方式。手机从「我的」进入同名页面扫码，核对设备后选择站点。 |
| 打开我的频道 | 在主导航「直播」右侧选择「我的频道」。窄窗口下显示「频道」。 |
| 接着上次看 | 点播页选择「继续观看」。媒体库可以查找历史、收藏和本地文件。 |
| 查找影片或某一集 | 用 `Ctrl+K` 打开搜索。详情页可以切来源、查集名、倒序或按分段跳转，下载集中在同一个入口。 |
| 看 B 站收藏、追番和追剧 | 打开「媒体库 → 哔哩哔哩」扫码登录。也可在「设置 → 网盘」管理账号。进入收藏夹后可排序和搜索，追番、追剧按观看状态筛选。 |
| 发现片单 | 在「组件 → 流光精选」预览并安装组件。分类可进入片单，点击作品后用已导入的片源搜索。也可导入受信任的本地脚本和 HTTPS 订阅。 |
| 调整阅读体验 | 在「设置 → 外观与内容」选择经典深浅色、跟随系统、晴夏或夏夜。拖动字号滑块或输入百分比，可按场景指定字体。 |

## 3.0 系列桌面界面

首次启动时，主窗口宽、高各取可用工作区的 75%，受最小窗口尺寸限制。顶栏保留主要入口，列表接近底部时自动取下一页。点播页使用横向主图和两张完整海报，详情页将影片信息和分集操作分开。四套配色共用指针光效和减少动画设置。

界面默认使用 MiSans 可变字体。安装包只附带这一套字体。其他字体从本机选择，也可直接采用系统默认字体。

## 播放与扩展

- **影片和音乐**支持软硬解码、断点续看、倍速、分集、音轨、字幕、弹幕、章节跳过和进度预览。HDR 与杜比视界的实际表现取决于片源、显示器和解码器。
- **本地和云端**支持阿里云盘、夸克、UC、百度网盘和自建媒体库。个人云盘、分享线路与视频清晰度分别取决于登录状态、授权和上游服务。
- **直播与投屏**支持 M3U、TXT、节目单、可用线路的回看和局域网投屏。
- **我的频道**可把组件、观看记录和收藏组合到同一页。从主页「直播」右侧进入「我的频道」，打开默认的「流光放映室」，也能在「管理频道」新建频道。点小部件右上角的「… → 编辑小部件」，单独绑定已导入组件的片单或分类，换源保留位置和尺寸。5 种常规布局和 3 种轮播各有小、中、大三档。右键进入编辑模式，拖动标题调整顺序，拖动尺寸手柄调整宽高，点「完成」保存。窗口较窄时入口显示「频道」。需要安装、更新或管理组件时可直接打开「组件库」。
- **站点适配**优先使用原生 C# 规则。受信任的外部适配器只参与目录兼容。站点播放地址解析、协议解密和媒体代理都由 C# 实现。仅提供目录的影视站可按片名另找来源。酷狗、酷我榜单和稀饭的详情页可以用「打开原站」查看对应作品。仓库刷新时重新读取站点定义。电脑无法读取的站点保留原名和原因。手机连接并授权对应站点后，支持的目录可加入搜索。查看[七仓逐行复核](docs/项目经验/复验/七仓197行复核-2026-12-15.md)和[魔都、吉里长片实测](docs/项目经验/复验/流光影院3.0.1-2026-12-15.md)。
- **片单组件**支持 CapyPlayer / Forward 风格的 `WidgetMetadata` 和数据源函数。受限进程通过宿主访问公共网络，无法直接操作播放器。支持的接口、参数、更新方式和限制见[组件开发](docs/项目经验/专题/组件开发.md)。

## 下载与安装

### 系统要求

- **64 位 Windows 10 1809（Build 17763）及以上**（推荐 Windows 11；不支持 Mica 或 HDR 时自动降级）
- 支持 D3D11 的显卡驱动（不支持硬解时自动回退软解）
- 客户端自带 .NET、Java 17、VC++ CRT 和 Python 3 嵌入版。缺少 WebView2 时，可联网按需安装 Evergreen 运行时。

在 [GitHub Releases](https://github.com/binchen6/Liuguang-Cinema/releases) 选择所需版本。首次安装请选择完整安装包或便携包。增量安装包只适用于文件名注明的原版本。旧版能检查更新却无法下载时，先手动下载对应完整包并校验。
- `TV-Setup-<version>-x64.exe` — Windows x64 标准安装器（免提权、支持静默覆盖升级）
- `TV-Update-<version>-from-<base>-x64.exe` — 从指定已安装版本升级的小体积安装包
- `TV-<version>-win-x64-portable.zip` — 解压即用便携包（支持应用内纯净原地自动更新）

社区构建可能没有 Authenticode 签名。请对照同名的 `.sha256` 文件校验下载结果。若 Windows 发出提示，先核对下载来源和签名，详见[签名与系统提示](docs/项目经验/专题/smart-app-control.md)。

```powershell
Get-FileHash .\TV-Setup-3.0.8-x64.exe -Algorithm SHA256
Get-Content .\TV-Setup-3.0.8-x64.exe.sha256
```

---

## 常用操作与快捷键

- 在 **设置 → 片源** 导入仓库，在 **仓库资源包** 刷新清单、下载、更新、卸载或导入本地 ZIP。
- **媒体库 → 本地媒体** 按视频和音乐筛选。打开音乐后，可在播放器中读取内嵌或同名封面和歌词文件、导入文件，或按曲名和歌手在线匹配。
- **磁力播放**入口位于媒体库的「本地媒体」菜单和视频播放器的「更多播放选项」。确认连接后，播放器选择链接中体积最大的可播放音视频。停止播放会断开节点并清理本次缓存。
- **投屏**。在投屏页开启接收，从手机视频应用选择设备，或扫码发送相册视频、音乐文件、直播直链和磁力链接。大文件短暂断线可自动续传。电脑确认后可播放和保存媒体。在视频或音乐播放器点「投屏」，可选择附近设备，也可用 iPhone、iPad 扫码或用 Mac 打开配对链接，继续播放。[投屏与直播回看](docs/项目经验/专题/casting.md)
- **弹幕屏蔽**。右键点播放器里的弹幕开关，输入普通屏蔽词或正则表达式，再点「应用并关闭」。正则每行一条，`^跳过[0-9]{2,4}$` 会屏蔽「跳过120」。基础规则只筛选明确的整条招揽广告，可独立关闭。
- **沉浸播控**：无操作 3 秒且鼠标未悬停控件时自动收起顶/底栏并隐藏鼠标；播放期防息屏/防休眠默认开启，可在 **设置 → 播放** 或播放器菜单切换。

| 快捷键 | 功能 | 快捷键 | 功能 |
| --- | --- | --- | --- |
| `Space` | 播放 / 暂停 | `M` / `F` | 静音 / 全屏 |
| `←` / `→` | 后退 / 前进 5 秒 | `P` / `D` | 选集 / 弹幕开关 |
| `↑` / `↓` | 音量调节 | `Z` / `X` | 字幕前移 / 后移 0.5 秒 |
| `A` / `I` | 切换画面比例 / 媒体信息 | `F5` | 刷新当前页面 |
| `Esc` | 关闭浮层或返回 | `Ctrl+K` / `Ctrl+F` | 打开搜索 |

---

## 隐私与本地数据

默认数据目录为 `%LOCALAPPDATA%\TV`。它包含播放记录、设置、片源配置、已安装的扩展、缓存和诊断日志。请在分享配置或日志前检查其中的个人信息。

- 网盘、B 站等账号凭据由 Windows DPAPI 保护。退出 B 站账号会清空哔哩哔哩页的个人列表，已保存的本地历史和收藏可在媒体库单独管理。
- 片源、在线匹配、字幕、弹幕和组件数据源可能收到检索词、媒体信息或你输入的参数。只安装信任的组件，避免提交账号、密钥或私人链接。
- 在「设置 → 关于」可离线阅读[用户协议](docs/legal/用户协议.md)、[免责声明](docs/legal/免责声明.md)与[开源许可](LICENSE)。

---

## 从源码构建

新增片源仓库、站点或单独适配包时，见 [仓库与站点适配规范](docs/项目经验/专题/repository-site-adaptation.md)。

全新安装从空片库开始，可以在「设置 → 片源」导入点播仓库或直播列表。旧版饭太硬的已保存配置会迁移到「已导入仓库」，并在后台启用可选的饭太硬适配包。

开发需要 **.NET 10 SDK** 和 **Windows SDK 19041+**。构建 Java 目录引擎和完整发行包还需要 JDK 17 与 Maven，制作安装程序需要 Inno Setup 6。首次构建会校验并按需从小米获取 MiSans 和许可文件，离线准备方式见[开发指南](docs/development.md)。

```powershell
git clone https://github.com/binchen6/Liuguang-Cinema.git
cd Liuguang-Cinema

# 还原并编译 x64 Release 主程序
dotnet restore src/TV/TV.csproj --locked-mode
dotnet build src/TV/TV.csproj -c Release -p:Platform=x64 -p:RuntimeIdentifier=win-x64 --no-restore

# 可选：修改 engine/catvod 后重新打包 Java 引擎
mvn -DskipTests -f engine/catvod/pom.xml package

# 使用隔离目录运行，避免影响正式用户数据
$env:TV_DATA_ROOT = Join-Path $PWD 'artifacts/tmp/dev-profile'
& .\src\TV\bin\x64\Release\net10.0-windows10.0.19041.0\win-x64\TV.exe

# 打包安装器、便携包与增量补丁（输出至 artifacts/installers/）
pwsh -NoProfile -File ./scripts/build-installer.ps1
```

---

## 目录结构与文档

```text
src/TV/                  C# / WinUI 3 主程序
  Styles/ & Controls/    设计令牌、矢量图标、GlassSurface、GlassOpticsEngine、导航与弹幕层
  Views/ & ViewModels/   页面 XAML、状态绑定、响应式网格与 MotionService 动效编排
  Models/                媒体、站点、资源包、网盘与持久化模型
  Services/
    Vod/ & Spider/       C# 站点适配、通用协议、受信任的外部目录
    Widgets/             组件预览、隔离执行、联网与版本管理
    Packs/               仓库资源包清单解析、自动匹配、SHA-256/Zip-Slip 校验与热加载
    Playback/            播放解析、SeekCoordinator、LibVLC 泵、字幕、弹幕、防休眠与下载
    Cloud/               四网盘接口、纯 C# 阿里设备签名、CloudBlockCache 与回环代理
    AI/                  阿里云百炼字幕生成、翻译、音轨提取与 WASAPI 实时字幕
    Live/ & Casting/     直播源、EPG、DLNA 与扫码双向投屏
    Library/ & Metadata/ 本地媒体索引、目录监视与豆瓣公开元数据
    Http/ & Imaging/     GitHubMirrorService 国内加速、自定义 DNS、头隔离与 HTTP/2 图片池
    Persistence/         SQLite、DPAPI SecretStore 与安全清理（Maintenance/）
    Updates/             GitHub 更新检查、多镜断点下载与双向差异增量升级
engine/catvod/           Java 17/21 CatVod IPC 引擎、DEX 动态转译与 Android 兼容层
installer/ & scripts/    Inno Setup 安装/更新脚本、构建打包、协议回归与站点探测脚本
docs/                    功能介绍、视觉与光学玻璃规范、设计契约、动效规范与站点验收
```

更多内容见[文档中心](docs/README.md)、[开发指南](docs/development.md)和[发版流程](docs/release.md)。移动端与电视端的规划见[多端统一设计规范](docs/项目经验/专题/多端设计/README.md)。

---

## 许可与致谢

- 原创代码遵循 [MIT License](LICENSE)；第三方组件与上游服务适用各自许可，详见 [THIRD_PARTY.md](THIRD_PARTY.md)。
- 致谢：FongMi/TV 与 CatVodSpider 社区、bizhangjie、AndroidCatVodSpider、VideoLAN / LibVLCSharp、Jint、dex2jar、AngleSharp、SkiaSharp、QRCoder、.NET 与 Windows App SDK 及相关开源维护者。
