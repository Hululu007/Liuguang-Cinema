# 仓库与站点

1. 先定位仓库、站点键、来源实例、接口类型和适配包版本。导入 ZIP 检查路径、展开数量与体积。缺关联仓库时提示先导入。
2. 通用 C# 映射优先。检查 VodClientRouter、UniversalProtocolVodProvider、XbpqVodProvider、RepoPackProtocolProvider，再考虑独立原生站点。目录兼容与播放能力分开判断。
3. 播放地址、协议解密和代理使用 C#。受信任 Java、Python 和 JS 目录逻辑不能接管播放。网页验证保留界面，地址提取由 CSharpPagePlayback 处理。不得复用外部设备身份或把认证头交给跨域目标。
4. 调试依次记录首页、分类分页、搜索、详情、线路、选集、有效地址、解码和主窗口音视频。保留原始线路名称。单个场次或单条线路故障不能代表整站。
5. 分清需要登录、接口限流、域名失效、验证未完成、缺少原生映射和媒体本身失效。站点不可用时通过统一页面写出可验证原因，并提供重试、切换或管理仓库入口。

协议细节见 [适配规范](项目经验/专题/repository-site-adaptation.md)、[作者指南](项目经验/专题/repo-author-guide.md) 和 [验收矩阵](项目经验/专题/site-verification.md)。当前已知八站边界见 [原生复核](项目经验/复验/native-eight-2026-12-12.md)。旧资料中的 Java 播放回退和网页媒体嗅探不适用于当前版本。
