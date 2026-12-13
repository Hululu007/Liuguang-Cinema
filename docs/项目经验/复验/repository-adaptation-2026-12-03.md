# 本地仓库与可扩展适配包验收

## 实现范围

设置 → 片源新增「导入本地包」，接受 ZIP、JSON、TXT、CONF。ZIP 中可以有一层或多层目录，优先寻找 config.json；配置文件沿用原有 JSON、Base64、图片附加数据及 TVBox AES-CBC 解码。导入后的配置和资源复制到 TV_DATA_ROOT/repositories，不依赖原压缩包继续存在。JAR 校验后缀、相对脚本、ext 文件及本地直播列表保留。Android 的 /file/<包名>/、clan://、assets:// 引用仅在包内确实存在相应文件时转换；缺失的 token 文件不会被伪造。

压缩包限制为 256 MiB、4096 项、累计解压 256 MiB，拒绝目录穿越、重复路径、符号链接与可执行安装程序。本地文件读取限定在应用管理的仓库或适配包目录；在线仓库导入入口不能导入 file URI。Java/Python 的既有启用开关继续生效。

配置支持嵌套 lives 数组及内嵌 channels。通用 App 地址解析拆分 ext 中的 `|` 参数。新增原生 GetApp/QiJi 适配：字符串或对象形式的 AES key/iv、远程地址文档、自定义 init 版本与 UA、表单请求、响应 AES-CBC、首页分类和推荐、分类分页、搜索、详情、分集及播放请求签名。原生实现只使用仓库显式提供的协议参数，不加载 Android 原生库。

## 适配包扩展与旧版兼容

清单仍为 schemaVersion: 1，历史 y456y、fantaitang 资源及下载地址不变。新增字段：

- 清单：repositoryFingerprints、repositorySignature、matchRepositoryUrls、autoInstall。每个仓库一个独立适配 ZIP；客户端可以匹配并安装多个仓库包。本地仓库先用缓存/随包清单，不等待联网。
- 包定义：repositoryFingerprints、repositorySignature、matchRepositoryUrls。已导入仓库持久化 AdapterIdentity，主地址转备用地址或刷新增删站点时保持绑定。新域名首次导入时，用稳定的 key/API 签名匹配仓库：至少三项、覆盖包签名 60% 且覆盖当前仓库 50%；通用 API 名相同而 key 不同不足以命中。地址只是辅助标识。
- extensions：schemaVersion: 1，sites 列表。每条规则必须声明非空 requires。未知扩展版本或未知能力自动保留 sites 中的旧版回退。
- 扩展规则：priority、matchExtContains、mergeExt（浅合并，null 删除字段）、headers，以及声明式 protocol。reuseIdentities 与 rule-reuse-v1 允许不同仓库包显式共享同一配置的适配实现。

旧客户端只读取原来的 sites，不会执行 extensions 中的能力。包内根级 sites 只允许原有五种 kind；新 protocol 必须放在扩展中。安装、重启重载时均验证有效规则，失败安装保留原包。

支持的能力：pack-extensions-v1、android-app-v1、ext-merge-v1、headers-v1、repository-fingerprint-v1、http-json-v1、rule-reuse-v1。

重复适配比较顺序：可用实现优先于 info；随后按包声明的 verification（playback、resolved、catalog、protocol、unverified）、features 功能覆盖、priority、精确匹配、仓库范围、版本及稳定 ID 排序。跨仓库复用必须显式启用且当前站点的 API、type、规范化 ext 和 header 的 SHA-256 与规则声明相同；不携带另一仓库的凭据或 ext。未声明共享能力的旧包仍遵守原有仓库范围；同源的局部规则不会因为先导入说明包而失效。卸载优选包后会重新选择下一份有效实现。

声明式 protocol 定义 requests.home/category/search/detail/play。请求支持 GET、POST JSON、FORM，模板变量有 {id}、{category}、{query}、{page}、{flag}、{ext.字段}；GET 模板参数自动转义。响应支持 responsePath 与根字段 mapping。decode 最多八步，支持 json-path、base64、hex、aes-cbc、aes-ecb、gzip-base64；AES 参数可以引用本地 ext，无需在公开适配包中分发账号参数。解压后响应限制为 4 MiB。

资源包界面新增搜索，可按名称/ID/说明查找独立仓库包，单次最多显示 60 项。条目数量展示为“规则/说明”，不作为播放可用性承诺。

## 四套参考资源

| 仓库 | 站点数 |
| --- | ---: |
| 肥猫 | 41 |
| 摸鱼 | 104 |
| 潇洒 | 116 |
| 小虎斑 | 146 |
| 合计 | 407 |

生成肥猫、摸鱼、潇洒、小虎斑四个可独立导入的仓库适配 ZIP，包内分别按 41、104、116、146 个站点分派。逐站覆盖表保存在适配包仓库 docs/reference-site-coverage.json。分类包含已有原生/通用路由、沿用规则、原仓库脚本、新增类名映射和受限说明；这些是路由能力与静态分析结果，不表示所有站点已实播。

没有将原 JAR、SO、原仓库 ext、cookie、私人密钥或本地 token 文件发布到适配包仓库。原始 JAR 与本地包只用于本机分析和测试。

## 分析证据与边界

- 摸鱼在线工具前端通过 api.php 的 fetch_content、decrypt_content、localize 等服务端操作解密配置和打包。前端不包含完整的安卓站点运行时解密算法。参考：https://www.y456y.com/helper/ 。
- FongMi TV 的 Decoder 使用图片 Base64 标记及 2423 AES-CBC 配置格式；已核对并完善图片 EOI 附加数据、Base64 与空白处理。上游：https://github.com/FongMi/TV/blob/fongmi/catvod/src/main/java/com/github/catvod/utils/Decoder.java 。
- 公开镜像解密器覆盖配置封装，不等同于站点 API 解密。参考：https://github.com/kukuqi666/Tvbox-decrypt/blob/main/mirror/decrypt.py 。
- 肥猫 JAR 的 AppGet/AppQi 与潇洒 JAR 对应类提供了 init、分类、详情、搜索和播放协议证据；Windows 原生实现独立编写，使用标准 AES。
- 摸鱼 JAR 含 FishGuard-v7.so、FishGuard-v8.so；小虎斑 JAR 的包装 DEX 及 huaban 库加载 assets/hban.fuck 和 DexClassLoader。这些资源不能证明存在一个无需站点参数即可自动解密所有站点的通用算法。闭源库、动态挑战、账号或远端停用接口仍需分别处理。

真实接口实测：肥猫「光盘」返回 10 个分类、100 条推荐，分类前两页各 30 条，详情返回 2 条线路、21 集；两条线路均解析到直链，其中主线后台解码推进 3903 ms、输出 235 视频帧及 248 个音频缓冲。搜索接口返回 404。方舟返回 403，番薯连接失败。证据：artifacts/probe-android-app-signed/probe.jsonl；该短样本不能替代长播放、拖动与全部站点验收。

## 可重复核验

```powershell
./scripts/build.cmd
$env:TV_REPO_REFERENCE_ROOT='<参考仓库目录>'
./scripts/run-release-regressions.ps1 -AppDirectory src/TV/bin/Release/net10.0-windows10.0.19041.0/win-x64 -RepositoryAdaptationOnly -OutputDirectory artifacts/qa-repo-adaptation
./scripts/run-release-regressions.ps1 -AppDirectory src/TV/bin/Release/net10.0-windows10.0.19041.0/win-x64 -OutputDirectory artifacts/qa-repo-full
./scripts/run-pack-import-smoke.ps1 -AppDirectory <客户端目录> -PackDirectory <适配包ZIP目录> -OutputDirectory <隔离输出目录>
```

新旧客户端兼容核验使用两个独立客户端构建及数据目录：四个仓库 ZIP 均可导入；针对同一 HBAppQi 扩展，旧版实际选中 info，新版实际选中 alias。回归还覆盖摘要、版本冲突、失败回滚、未知能力回退、离线包安装、跨包择优复用、不同配置隔离、备用地址切换及未知新域名识别。

最终构建：0 警告、0 错误。专项检查含四套真实本地包共 45 项通过，完整发布回归 453 项通过。四个发布 ZIP 的结构、字节数、SHA-256 与索引一致；旧客户端与新客户端分别导入四包，并检查 HBAppQi 的两条规则在旧版为 info、新版为 alias。测试记录分别在 artifacts/qa-repo-release-final、artifacts/qa-warehouse-final-full、artifacts/qa-warehouse-packs-legacy、artifacts/qa-warehouse-packs-current。

四个仓库包已发布：https://github.com/binchen6/Liuguang-RepoPacks/releases/tag/reference-repositories-v1.0.0 。发布前已核对 GitHub 实际附件摘要、附件大小、本地 ZIP 与清单的一致性。

2026-12-04 的 beta.1 修订与验证范围见 [beta.1 验证](repository-adaptation-beta-verification.md)：摸鱼活动条目去重，在线/本地升级来源区分，四仓实际样本与未通过项，以及可移植 DEX 和大小写转换修复。2026-12-05 的引擎与宿主扩展见 [七仓深度验证](repository-adaptation-deep-debug.md)。
