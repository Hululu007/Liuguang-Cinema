# 流光影院 Windows 端仓库接口制作与安卓源移植指南

> 面向片源仓库作者与维护者的实用手册：教你如何**从零制作高性能的流光影院 Windows 原生仓库**，以及如何将**已有 Android TVBox 仓库以最低成本完美移植到 Windows 桌面端**。
>
> 如需查阅底层协议字段与能力协商细节，可搭配阅读 [仓库与站点适配规范](repository-site-adaptation.md) 与 [适配扩展规范](../复验/repository-adaptation-2026-12-03.md)。

---

## 一、30 秒选型：Windows 端应该怎么写接口？

流光影院是原生 Windows（C# / WinUI 3 / .NET 10 / LibVLC）应用，**不是安卓模拟器**。客户端按以下优先级自动路由站点（越靠前速度越快、资源占用越低、搜索换源越优先）：

| 优先级 | 接入方式 | 是否需要 Java / `.jar` | 适用场景 | 推荐度 |
| --- | --- | --- | --- | --- |
| **1（最快）** | **标准 MacCMS v10 JSON（`type: 1`）** | 不需要 | 拥有标准 `/api.php/provide/vod/` 的采集站或自建片库 | ⭐⭐⭐⭐⭐ 首选 |
| **2（最快）** | **内置 C# 原生适配器**（含原生 `XBPQ` / 网盘站 / 瓜子 / 热播 / B 站 / GetApp / QiJi） | 不需要 | HTML 规则站（XBPQ）、网盘资源站、AppGet/AppQi 加密接口、B 站合集 | ⭐⭐⭐⭐⭐ 强烈推荐 |
| **3（快）** | **drpy2 / CatVod JS 脚本（`Jint`）** | 不需要 | 需要少量自定义 JS 解析逻辑的站点（支持 `CryptoJS` / `jsp` / `$js`） | ⭐⭐⭐⭐ 推荐 |
| **4（中）** | **RepoPack 声明式 `protocol` 规则** | 不需要 | 非标 REST/JSON/AES-CBC/Base64/Gzip 接口，零代码配置即可接入 | ⭐⭐⭐⭐ 推荐 |
| **5（兼容）** | **纯 Java / 可移植 DEX Spider（`.jar`）** | 需要（随包 Java 17） | 已有安卓开源/纯 Java 爬虫（内置标准 BouncyCastle JCA，支持 `AES/CBC/PKCS7Padding`） | ⭐⭐⭐ 兼容回退 |
| **不可用** | **依赖闭源 Android ARM `.so`（如 `FishGuard.so`、`awenc-v8.so` 等）或 Linux ELF 守护进程** | — | Windows 无法运行 ARM `.so`；请改用上方第 1–4 项标准接口或原生替代 | ❌ 禁止依赖 |

> **效率秘诀**：新做仓库时，只要尽量使用 **标准 CMS (`type: 1`) + 原生 `csp_XBPQ` + 原生适配器 + JS**，就可以实现 **0 `.jar` 依赖、毫秒级搜索、自动优先参与多站聚合换源**。

---

## 二、从零制作流光影院原生仓库（可直接套用模板）

### 1. 仓库文件基本结构

流光影院同时支持**单仓 JSON**、**多仓 `urls` 索引**、**注释 JSON（`//` / `/* */`）**、**Base64 / 图片附加 / TVBox AES-CBC 加密配置**以及**本地 ZIP 仓库包**。

推荐直接发布清晰的 UTF-8 JSON（优先 HTTPS）：

```json
{
  "sites": [
    // 点播站点列表（详见下文 6 类模板）
  ],
  "parses": [
    {
      "name": "官解示例",
      "type": 1,
      "url": "https://parse.example.org/api/?url=",
      "ext": { "flag": ["qq", "qiyi", "youku", "mgtv"] }
    }
  ],
  "lives": [
    {
      "name": "默认直播",
      "type": 0,
      "url": "https://repo.example.org/live.m3u",
      "epg": "https://epg.example.org/?ch={name}&date={date}"
    }
  ]
}
```

多仓入口格式（支持用户按仓切换、自动识别备用地址）：

```json
{
  "urls": [
    { "name": "主线路 · 精选源", "url": "https://repo.example.org/main.json" },
    { "name": "备用线路", "url": "https://mirror.example.org/main.json" }
  ]
}
```

> **站点字段命名规范**：
> - `key`：同一仓库内必须唯一；建议使用仓库前缀（如 `myrepo_dy`），防止跨仓冲突。
> - `searchable`：`1` 表示参与全站搜索与详情页自动换源，`0` 表示不参与（工具站/纯合集站务必设为 `0`）。
> - `quickSearch`：`1` 表示支持快速聚合搜索。
> - `filterable`：`1` 表示分类支持筛选条件。
> - `timeout`：单站超时秒数（建议 `8`–`15`，不填默认 `10`）。

---

### 2. 六类开箱即用站点模板（零 `.jar` 依赖）

#### 模板 A：标准 MacCMS v10 JSON（最稳最快）

```json
{
  "key": "myrepo_cms",
  "name": "示例直连片库",
  "type": 1,
  "api": "https://vod.example.org/api.php/provide/vod/",
  "searchable": 1,
  "quickSearch": 1,
  "filterable": 1,
  "categories": ["电影", "连续剧", "动漫", "综艺"]
}
```

> 若接口需要静态请求头，可直接在站点对象中增加 `"header": { "User-Agent": "...", "Referer": "..." }`。

#### 模板 B：原生 C# XBPQ 规则站（`2.2.2-beta.4` 内置引擎，无需 Java）

直接写标准 XBPQ JSON（内联对象或外链 `.json` URL 均可），客户端原生 C# 解析器直接跑，不启动 JVM：

```json
{
  "key": "myrepo_xbpq",
  "name": "示例影视站",
  "type": 3,
  "api": "csp_XBPQ",
  "searchable": 1,
  "quickSearch": 1,
  "filterable": 1,
  "ext": {
    "主页url": "https://site.example.org",
    "分类": "电影$1#剧集$2#动漫$3#综艺$4",
    "分类url": "https://site.example.org/vodshow/{cateId}--------{catePg}---.html",
    "数组": "<div class=\"module-item\">&&</a>",
    "标题": "title=\"&&\"",
    "副标题": "module-item-note\">&&</div>",
    "图片": "data-original=\"&&\"||src=\"&&\"",
    "链接": "href=\"&&\"",
    "搜索url": "https://site.example.org/vodsearch/{wd}----------{pg}---.html",
    "线路数组": "module-tab-item&&</div>",
    "线路标题": "<span>&&</span>",
    "播放数组": "module-play-list-content&&</div>",
    "播放列表": "<a&&</a>",
    "播放标题": "<span>&&</span>",
    "播放链接": "href=\"&&\"",
    "跳转播放链接": "var player_aaaa=&&</script>",
    "免嗅": "0"
  }
}
```

**XBPQ 规则语法速查**：
- `左边界&&右边界`：截取两者之间内容；边界中可用 `*` 做非贪婪通配。
- `规则A||规则B`：前者提取为空时自动回退到后者。
- `前缀+规则`：拼接固定前缀（如域名补全）。
- `免嗅: "1"`：当播放页直接返回 `.m3u8`/`.mp4` 直链时开启；默认 `"0"` 会自动识别 `player_aaaa` 并在需要时走内置嗅探。
- 详情页含网盘分享链接（阿里/夸克/UC/百度）时，原生引擎会自动调用用户已登录的网盘会话展开选集。

#### 模板 C：内置原生适配器（直接复用，免写代码）

流光影院内置 24 个 C# 原生适配器，直接填对应 `api` 即可获得原生速度与完整网盘/画质/WBI 签名支持：

| 站点类型 | 推荐 `api` | `ext` 格式说明 |
| --- | --- | --- |
| 玩偶 / 网盘影视站 | `csp_Wogg` / `csp_PanWebShare` | 站点域名 URL（如 `"https://www.wogg.net"`） |
| 瓜子影视 | `csp_Guazi` / `csp_Gz360` | 可留空或填备用域名 |
| 热播影视（AppRJ） | `csp_Rebo` / `csp_AppRJ` | `{"url": "https://..."}` |
| B 站合集 / 专题 | `csp_Bili` / `csp_BiliYS` | 分类配置 JSON（支持 `.json` / `.gz` 外链；外链失效时自动回退默认分类；内置 `buvid3` + WBI 签名防 412） |
| 豆瓣片单推荐 | `csp_Douban` | 可留空（首页推荐用，`searchable: 0`） |
| 盘搜 / 网盘聚合搜索 | `csp_PanSou` | `{"siteUrl": "https://pansou.example.org", "siteUrls": [...], "includeMagnet": true}` |
| AppGet / AppQi 标准协议 | `csp_AppGet` / `csp_AppQi` | `{"url": "https://...", "dataKey": "16位密钥", "dataIv": "16位IV", "version": "..."}` |
| 通用自动 HTML 站 | `csp_Html` | `{"site": ["https://主域名", "https://备用域名"]}` |

#### 模板 D：drpy2 / CatVod JS 源（内置 Jint 引擎）

```json
{
  "key": "myrepo_js",
  "name": "示例 JS 站",
  "type": 3,
  "api": "https://repo.example.org/libs/drpy2.min.js",
  "searchable": 1,
  "quickSearch": 1,
  "filterable": 1,
  "ext": "https://repo.example.org/js/example.js"
}
```

- 已原生兼容：`CryptoJS`（AES/MD5/SHA 等，自动规整 16 字节 IV）、`$js.toString`、`jsp.{pdfa,pdfh,pd}`、`MOBILE_UA`/`PC_UA`/`UC_UA`/`IOS_UA`/`RKEY`、`getHome`、`urljoin`、`post`、`base64-zlib` 压缩规则。
- **注意**：远程在线仓库严禁引用本机 `file://` 脚本（安全策略会拒绝）；所有脚本与依赖请使用 HTTPS 或打包进本地 ZIP / RepoPack。

#### 模板 E：通用特殊工具站点（自动渲染桌面原生功能跳转页）

在流光影院中，不要为设置、网盘、本地文件或推送单独写安卓 UI 爬虫。只需保留以下标准 `api`（设 `searchable: 0`），桌面端会自动呈现统一的原生功能跳转页，点击直达对应模块：

| 功能入口 | 推荐 `api`（含各仓常见变体均已自动识别） | 点击后跳转的桌面原生页面 |
| --- | --- | --- |
| 仓库/应用设置中心 | `csp_Config` / `csp_ConfigCenter` / `csp_*Config*` | 应用设置页 / 网盘账号管理 |
| 个人网盘（阿里/夸克/UC/百度） | `csp_MyDrive` / `csp_MyCloud` / `csp_PanQuark` / `csp_PanAli` | 内置「网盘」页面 |
| 本地文件 / AList / WebDAV / Emby | `csp_Local` / `csp_AList` / `csp_WebDAV` / `csp_Emby` | 内置「媒体库」页面 |
| 推送 / 投屏接收 | `csp_Push` / `csp_PushAgent` | 内置「投屏与链接推送」弹窗 |
| 网盘市场 / 扩展中心 | `csp_Market` / `csp_PanMarket` | 应用设置 → 适配包管理 |

---

## 三、已有安卓 TVBox 仓库 5 步完美移植到 Windows

如果你已经有一套运行在影视仓 / OK 影视 / FongMi TV 上的安卓仓库，按以下 5 步即可快速完成桌面端完美适配：

### 第 1 步：直接导入本地包或在线地址做首次体检

- 本地测试可直接打包成 ZIP（包含 `config.json`、相对路径脚本、`ext/` 资源、`lives/`）通过流光影院「设置 → 片源 → 导入本地包」导入；
- 客户端会自动保留相对路径、解码 `8位**` Base64 / 图片 EOI 附加 / AES-128-CBC 加密配置，并映射包内实际存在的 `clan://`、`assets://`、`/file/<包名>/` 引用。

### 第 2 步：排查并替换 Android ARM `.so` 保护站点（最关键）

安卓源在 Windows 端最常见的问题是站点依赖闭源 Android ARM `.so`（如 `FishGuard.so`、`wexguard_v8.so`、`awenc-v8.so`、`ftyguard_v8.so`）或 Linux 二进制进程。客户端在日志或搜索状态中会明确提示 **「需 Android 原生库」**。

**高效移植替换对照表**：

| 原安卓站形态 | 为什么在 Windows 失败 | 推荐移植改法 |
| --- | --- | --- |
| `csp_XBPQ` / `csp_HBPQCAT` / `csp_XYQ*` | 旧版依赖 JAR 内 XBPQ 类或壳保护 | **保留规则 JSON**，直接把 `api` 指向 `csp_XBPQ`（或适配包 `alias -> csp_XBPQ`），立即走原生 C# XBPQ 引擎 |
| `csp_HBcms10CAT` / 壳封装采集站 | 实际后端就是标准 MacCMS v10 接口，仅被安卓壳包了一层 | 直接改成 `type: 1` 标准 CMS URL，或在适配包中写 `kind: "cms"` |
| `csp_AppGet` / `csp_AppQi` / `csp_AppRJ` 加密站 | 原先放在加壳 JAR 中 | 直接暴露明文协议参数 `{"url", "dataKey", "dataIv"}` 给原生适配器，或用适配包 `extensions.protocol` 声明式描述 |
| 壳封装的玩偶 / 瓜子 / 热播 / B 站 / 豆瓣 | 实际后端仍是公开站点，只是类名被重命名加壳 | 在适配包中用 `kind: "alias"` 映射到 `csp_Wogg` / `csp_Guazi` / `csp_Rebo` / `csp_Bili` / `csp_Douban` |
| 自定义 JSON/HTML 网站（原先写在 `.so` 中） | 签名逻辑藏在闭源 ARM `.so` 中 | 若后端有公开接口，用 **XBPQ**、**drpy2 JS** 或 **RepoPack `protocol`** 几分钟重写一份跨平台规则；若站点强绑定闭源私密 `.so` 算法，则在适配包中标注 `kind: "info"` 说明，避免拖慢用户全站搜索 |

### 第 3 步：Java 爬虫可移植性自检（如仍需保留 `.jar`）

如果你的仓库仍保留部分纯 Java Spider JAR，请遵守以下规范即可在流光影院内置 Java 17 引擎中直接运行：
1. **不要依赖 `System.loadLibrary(...)` 加载 Android `.so`**（Windows 无法加载 ARM ELF）；
2. **加密算法使用标准 JCA 名称**：桌面引擎已预注册 `BouncyCastleProvider`，`Cipher.getInstance("AES/CBC/PKCS7Padding")` 等安卓常见写法已开箱兼容；
3. **不要依赖 Android Activity / Toast / View 弹窗**：UI 交互类站点（如扫码登录、设置中心）应改用上文模板 E 的桌面原生入口；
4. **外链图片头**：图片 URL 后附带 `@Referer=...` / `@User-Agent=...` / `@Headers=...` 已自动兼容剥离，无需额外改动。

### 第 4 步：打包独立桌面适配包（RepoPack ZIP）

如果你希望**不改动原安卓仓库地址**，同时让流光影院用户在导入你的仓库时**自动匹配、自动下载并随版本自动在线更新**桌面适配规则，只需创建一个独立的 RepoPack ZIP：

```text
myrepo-desktop-v1.0.0.zip
├── pack.json           # 必填，位于 ZIP 根目录
├── scripts/            # 可选，仅 kind="js" 需要（UTF-8 JS）
│   └── custom.js
└── README.md           # 可选，说明适配站点与验证记录
```

**最小可用 `pack.json` 模板**：

```json
{
  "id": "myrepo-desktop",
  "name": "我的仓库桌面适配包",
  "version": "1.0.0",
  "description": "为我的仓库提供 Windows 原生与 JS 桌面适配",
  "matchHosts": ["repo.example.org"],
  "restrictToRepository": false,
  "sites": [
    {
      "key": "myrepo_xbpq_guard",
      "api": "csp_MyXbpqGuard",
      "kind": "alias",
      "aliasApi": "csp_XBPQ"
    },
    {
      "key": "myrepo_cms_guard",
      "api": "csp_MyCmsGuard",
      "kind": "cms",
      "endpoint": "https://vod.example.org/api.php/provide/vod/",
      "preferredFlag": ["蓝光", "4K", "高清"]
    },
    {
      "key": "myrepo_custom_js",
      "api": "csp_MyCustomGuard",
      "kind": "js",
      "scriptFile": "scripts/custom.js"
    },
    {
      "key": "myrepo_so_only",
      "api": "csp_ClosedSoGuard",
      "kind": "info",
      "title": "需 Android 原生库",
      "message": "该站点依赖 Android ARM 原生库，建议切换至仓库内其他桌面原生站点。"
    }
  ],
  "lives": [
    {
      "name": "桌面补充直播",
      "type": 0,
      "url": "https://repo.example.org/desktop-live.m3u"
    }
  ]
}
```

**进阶：零代码接入自定义 AES/JSON API（`extensions` 声明式协议）**：

当接口是自定义 HTTP + Base64/Hex/AES-CBC/Gzip JSON 时，可在 `pack.json` 中增加 `extensions` 字段（旧客户端自动安全回退到根级 `sites`，新客户端自动启用）：

```json
"extensions": {
  "schemaVersion": 1,
  "sites": [
    {
      "key": "myrepo_api",
      "api": "csp_MyApiGuard",
      "requires": ["pack-extensions-v1", "http-json-v1"],
      "priority": 100,
      "kind": "protocol",
      "protocol": {
        "requests": {
          "home": { "method": "GET", "url": "{ext.url}/api/home" },
          "category": { "method": "GET", "url": "{ext.url}/api/list?t={category}&pg={page}" },
          "search": { "method": "GET", "url": "{ext.url}/api/search?wd={query}&pg={page}" },
          "detail": { "method": "GET", "url": "{ext.url}/api/detail?id={id}" },
          "play": { "method": "GET", "url": "{ext.url}/api/play?flag={flag}&id={id}" }
        },
        "decode": [
          { "type": "json-path", "path": "data" },
          { "type": "aes-cbc", "key": "{ext.dataKey}", "iv": "{ext.dataIv}", "input": "base64" }
        ]
      }
    }
  ]
}
```

> **安全与打包红线**：
> - ZIP 内**禁止**包含 `.jar`、`.dex`、`.so`、`.dll`、`.exe`、`.py`、私人 Cookie / Token / 密钥。
> - `id` 仅使用小写字母、数字、`-`、`_`（1–64 字符）且发布后保持不变；每次更新递增语义化版本号（如 `1.0.0` → `1.0.1`），客户端即可自动检查并提示/静默升级。
> - 清单总大小 ≤ 2 MiB，单个 ZIP ≤ 32 MiB，解压总大小 ≤ 64 MiB，拒绝任何 `..` 路径穿越。

---

## 四、一键本地自动化验收（提高十倍调试效率）

改完仓库或适配包后，无需人工逐个站点点开测试，直接用仓库自带脚本在隔离环境中一键验证：

```powershell
# 1. 校验适配包结构、规范与 SHA-256（0 警告即合格）
py -3 scripts/validate-repo-packs.py --pack path\to\myrepo-desktop-v1.0.0.zip --verify-sha

# 2. 验证适配包能否干净导入并被客户端启用
pwsh -NoProfile -File scripts/run-pack-import-smoke.ps1 `
  -AppDirectory src/TV/bin/x64/Release/net10.0-windows10.0.19041.0/win-x64 `
  -PackDirectory path\to\packs `
  -OutputDirectory artifacts/tmp/my-smoke

# 3. 对指定站点执行端到端实网探针（自动测首页 → 分类 → 搜索 → 选集详情 → 播放地址解析）
& scripts/run-site-probe.ps1 `
  -OutputDirectory artifacts/tmp/my-probe `
  -LocalRepository path\to\本地包.zip `
  -RepoPack path\to\myrepo-desktop-v1.0.0.zip `
  -SiteKey @('站点key1','站点key2') `
  -SearchTerm '三体' `
  -RequestTimeoutSeconds 12
```

探针结果会输出到 `artifacts/tmp/my-probe/probe.jsonl`，每行清晰给出该站点的：
- `Implementation`（实际命中的适配器，确认是否已走原生 C# / XBPQ / JS）
- `Home` / `Category` / `Search` / `Detail` / `Play` 五阶段状态（`SAMPLE` / `RESOLVED` / `BLOCKED` / `EMPTY`）与具体报错原因。

---

## 五、常见问题与快速排查表

| 现象 | 常见原因 | 解决方案 |
| --- | --- | --- |
| 站点在列表里显示「无公开实现」 | `api` 不在内置原生列表中且未提供有效 `jar` / 适配包规则 | 改为标准 CMS / `csp_XBPQ` / 原生 `api`，或在适配包 `pack.json` 中补齐对应 `key` 规则 |
| 提示「需 Android 原生库」 | 站点 Java 类调用了 Android ARM `.so`（`UnsatisfiedLinkError`） | 按本文第三节第 2 步改用原生 `csp_XBPQ` / CMS / JS / `protocol` 替换，或用 `kind: "info"` 明确提示 |
| B 站合集站点返回 `HTTP 412` 或外链分类 403 | 站点绕过了内置 B 站适配器 | 将 `api` 映射至 `csp_Bili` / `csp_BiliYS`，客户端自动附带 `buvid3` + WBI 签名并在外链 403 时回退默认分类 |
| 海报图全部加载失败 | 图片链接带 `@Referer=` 或需要指定 Referer | 客户端已自动解析并剥离 `@Referer`/`@User-Agent`/`@Headers`；如仍失败请确认图床域名可达且支持 HTTPS |
| 全站搜索里该站排在很后面或被跳过 | 通用 Java 爬虫优先级低于原生/XBPQ/CMS；曾抛 `.so` 异常的站点会在本会话自动跳过 | 优先迁移为 `type: 1` CMS、原生 `csp_XBPQ` 或原生适配器，即可排在搜索与跨站换源最前列 |
| 推送/设置/网盘站被当成普通片源搜索报错 | 未设 `searchable: 0` 或 `api` 命名不规范 | 按模板 E 命名 `api` 并设置 `searchable: 0`，自动展示桌面原生功能跳转页并退出全站搜索 |
| 发布新版适配包后老用户没收到更新 | `pack.json` 与 `manifest.json` 版本号未递增，或 `sha256` 不一致 | 递增版本号并用 `validate-repo-packs.py --verify-sha` 核对清单 SHA-256；客户端升级或点击「检查更新」即可自动更新 |

---

## 六、提交到官方适配包仓库的检查清单

如需将你的适配包合入官方仓库 [Liuguang-RepoPacks](https://github.com/binchen6/Liuguang-RepoPacks) 让所有流光影院用户自动匹配使用：

- [ ] `pack.json` 位于 ZIP 根目录，与 `manifest.json` 的 `id`、`version`、`sha256`、`sizeBytes` 完全一致；
- [ ] 不含任何 `.jar`/`.dex`/`.so`/`.exe`/私人 Cookie/密钥；
- [ ] `matchHosts` 或 `matchUrlKeywords` / `repositoryFingerprints` 与其他仓库互斥，不误伤无关仓库；
- [ ] `validate-repo-packs.py --verify-sha` **0 错误、0 警告**；
- [ ] 至少附带 2 个以上站点的 `run-site-probe.ps1` 端到端实测摘要（首页/搜索/详情/播放）。
