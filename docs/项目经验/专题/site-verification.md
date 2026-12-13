# 站点适配与验收

本文记录流光影院当前的三层站点适配架构、最新验证基线、分级验收标准与回归探测命令。逐站实测明细见 [站点矩阵](site-matrix.csv) 与 [仓库调试矩阵](repository-debug-matrix.csv)；深度调试证据见 [七仓深度调试](../复验/repository-adaptation-deep-debug.md) 与 [2.2.2-beta.3 审计台账](../../releases/release-2.2.2-beta3-audit.md)。

---

## 1. 三层适配优先级架构

新增适配按 **原生 > 通用 > 单独适配包** 选择。处理器命中顺序、专属覆盖条件和包格式见 [仓库与站点适配规范](repository-site-adaptation.md)，本地仓库导入与扩展能力见 [适配扩展与能力协商](../复验/repository-adaptation-2026-12-03.md)。

| 优先级 | 适配层 | 核心能力 |
| --- | --- | --- |
| **Tier 1 · 原生** | 23 个 C# 原生站点适配器（含 `Wogg` / `FishCloud`、`Bili`、`ChangZhang`、`Jpys/WenCai`、`Guazi`（含 `csp_Gz360`）、`Douban/PianDan`、`ShortDrama/DJHub`、`Kanqiu/Sir88`、`Rebo`、`Seedhub`、`Libvio`、`AndroidApp` 等） | 零外部进程、最高解析速度与最完整元数据/网盘线路支持 |
| **Tier 2 · 通用** | `UniversalProtocolVodProvider`（AppYs/AList/360Kan/网盘合集）→ `JsSpiderClient`（`drpy2 js:` + `CryptoJS.AES` + T3）→ `PySpiderClient` → `UniversalAutoHtmlVodProvider`（3 段式自动探测）→ Java 17/21 内置爬虫与 `ExternalJarLoader` DEX 动态转译 | 开箱兼容绝大多数第三方 TVBox 单仓、多仓、加密配置与主流站型 |
| **Tier 3 · 资源包** | `RepoPackService` + `RepoPackVodProvider`（托管于 [Liuguang-RepoPacks](https://github.com/binchen6/Liuguang-RepoPacks)，复用 5 条国内 GitHub 镜像加速 + SHA-256 + Zip-Slip 校验） | 针对特定外部仓库的专属规则补齐；导入源自动下载热启用，亦可在设置页手动更新/卸载；扩展能力按 `requires` 协商，旧客户端只执行旧版规则；对闭源 `.so` 站点展示诚实说明卡 |

---

## 2. 当前验证基线（2.2.2-beta.3）

- **构建状态**：C# `TV.csproj` `Release x64` 0 警告、0 错误；Java `catvod-engine-1.0.0.jar` 由 JDK 17 Maven 打包（含 `JvmFrameRepair` 三项 `dex2jar` 字节码修复与扩展 Android/CatVod 宿主契约）。
- **发布回归 581 项通过**（`scripts/run-release-regressions.ps1 -VerifyDefaultService`）：
  - 覆盖本地仓库 ZIP/配置导入、七仓离线包自动匹配、扩展适配包能力协商与旧版回退、声明式 HTTP/AES 协议、跨包择优复用；
  - 覆盖多仓隔离与自定义命名、通用 HTML 与协议抽取、`drpy2 js:`（含重命名运行时与 base64-zlib 规则）+ `CryptoJS.AES`、Python、5 条国内 GitHub 镜像路由、Zip-Slip 拦截、SHA-256 校验与资源包热加载/卸载；
  - 覆盖 W2 播放与流协议、W3 播放态缩略图、W6 片头片尾、W7 六大弹幕源与中继、W8 详情自动整合、三主题 1:1 高对比度校验与安全/脱敏契约。
- **Java 引擎 15 组共 876 项通过**（`scripts/run-catvod-regressions.ps1`）：SQLite 宿主、Android 宿主契约、实例标识、IPC 生命周期、准备协议、搜索分派、资源隔离、可移植 DEX/ZIP、JVM 转换、原生加密桥接、动态资源、跨 JVM 缓存与代理端口。
- **适配包校验与导入冒烟通过**：`scripts/validate-repo-packs.py --verify-sha` 0 错 0 警；`scripts/run-pack-import-smoke.ps1` 随包全部 7 个 1.0.2 ZIP（640 条规则）全部导入并启用（14 项激活检查、饭太硬双入口）。
- **逐站状态**见 [仓库调试矩阵](repository-debug-matrix.csv)（2026-12-06 去重更新，精确 657 个唯一仓库/站点组合）：首页 426 `SAMPLE`、分类 390 `SAMPLE`、搜索 212 `SAMPLE`、详情 292 `SAMPLE`、播放 **232 项 `RESOLVED` + 13 项 `SAMPLE` 真实解码**（覆盖全部 7 仓）、50 项 `BLOCKED`、362 项 `PENDING`；结构通过、说明卡与类名映射均不计为播放通过。

---

## 3. 分级验证标准

| 环节 | 通过标准 |
| --- | --- |
| 首页 / 分类 | 核对栏目、分类、卡片 ID、标题、封面与末页终止，不以 HTTP 200 代替 |
| 搜索 | 核对多组关键词、空结果、单站重试、取消与并发聚合 |
| 详情 / 播放 | 对照多线路、选集、解码时钟、视频帧/音频缓冲、拖拽与停播释放 |
| 直播 / 网盘 | 核对分组、EPG、多线路切台；区分扫码成功、目录可读与实际播放 |

状态标记：`SAMPLE`（局部样本通过）、`FAIL`（明确差异）、`BLOCKED`（账号/上游/反爬/闭源限制）、`PENDING`（待采样）、`N/A`（协议不提供）。

---

## 4. 探测与回归命令

```powershell
# 发布回归（含适配扩展与 2.1.8 契约）；加 -VerifyDefaultService 可同步实测在线弹幕服务
pwsh -NoProfile -File ./scripts/run-release-regressions.ps1 -AppDirectory src/TV/bin/Release/net10.0-windows10.0.19041.0/win-x64

# Java 引擎回归（需要参考仓库目录、嗷呜动态资源与 JDK 17）
pwsh -NoProfile -File ./scripts/run-catvod-regressions.ps1 -OutputDirectory artifacts/qa-java `
    -ReferenceRoot '<参考仓库目录>' -JavaHome "$env:USERPROFILE\.jdks\jdk-17" -AowuResource <嗷呜资源 JAR>

# 适配包导入冒烟
pwsh -NoProfile -File ./scripts/run-pack-import-smoke.ps1 -AppDirectory <客户端目录> -PackDirectory src/TV/Assets/RepoPacks -OutputDirectory <隔离输出目录>

# 后台全量 / 指定仓库 / 单站抽样探测（不抢焦点，可加 -DecodeSample 实播解码）
pwsh -NoProfile -File ./scripts/run-site-probe.ps1 -OutputDirectory 'artifacts/probe-current' -ImportUrl https://repo.example.org/config/sources.json -SiteKey example_archive
pwsh -NoProfile -File ./scripts/run-site-probe.ps1 -OutputDirectory 'artifacts/probe-local' -LocalRepository <本地包.zip> -AllowExternal -SearchTerm 三体

# 将探测结果回写站点矩阵
py scripts/update-site-matrix.py artifacts/probe-current/probe.jsonl

# 桌面 UIA 回归（须使用独立 TV_DATA_ROOT 并在空闲桌面串行运行）
& .\scripts\run-site-regressions.ps1 -Python (Get-Command py).Source -OutputDirectory 'artifacts/qa-current'
```

---

## 5. 验收边界

- 第三方站点、CDN、反爬、验证码与账号权益随时变化，历史样本通过不代表永久可用；
- 后台解码抽样通过不等同于所有显卡驱动、HDR 显示器与远程桌面均无差异；
- 弱网缓存与分块预读可显著降低卡顿，但不能保证极端网络下绝对零中断；
- 依赖闭源 Android ARM `.so` 的站点不承诺桌面可用，客户端如实展示说明卡而不破解闭源 DRM。
