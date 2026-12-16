namespace TV.Services.Vod;

/// <summary>A confirmed adapter boundary, distinct from a temporary network or verification failure.</summary>
public sealed class SiteUnavailableException(string message, string reason = "desktop-adapter-unavailable") : NotSupportedException(message)
{
    public string Reason { get; } = reason;
    public string Cause => Reason switch
    {
        "invalid-cms-api" => "当前地址不是可用的 HTTP 或 HTTPS 目录接口。",
        "missing-site-api" => "站点的 api 为空，也没有匹配的目录规则，无法发起查询。",
        "pack-info-only" => "适配包只提供说明，当前配置没有可执行的查询规则或可用的目录接口。",
        "pack-unadaptable" => "当前适配包未提供可用的目录接口或查询规则，可在仓库更新后重试。",
        "arm-so-protected" => "检测到了当前 Windows x64 无法直接加载的 Android ARM 组件。",
        "encrypted-native-ext" => "站点配置与已知 FishGuard 二进制格式相符，尚无可用的明文目录规则。",
        "remote-dex-loader" => "站点在运行时从远端下载并加载 DEX/原生代码，当前 Windows 桌面安全策略与运行时无法执行。",
        "catalog-init-failed" => "目录适配器初始化时拒绝了当前站点参数，无法加载片单。请核对仓库与适配包版本。",
        "catalog-read-failed" => "适配器读取目录资源时发生 I/O 错误，尚不能确认是网络故障还是仓库资源缺失。",
        "android-native-library" => "站点依赖当前 Windows 运行时无法加载的 Android/JNI 原生组件。",
        "android-link-unavailable" => "手机暂时无法提供当前站点目录。",
        "native-crypto-unverified" => NativeOperation is { } operation
            ? $"原生函数 {operation} 尚未通过当前库版本的桌面验证，当前 Windows 运行时无法直接加载 Android ARM 库。"
            : "站点调用的原生解密函数尚无经过验证的桌面实现。",
        "external-code-disabled" => "当前未启用受信任的外部适配器。",
        "runtime-missing" => "当前软件目录缺少可用的 Java 17 或更高版本运行时。",
        "external-operation-blocked" => "该适配器需要运行附加程序或加载外部原生库，已按桌面安全策略阻止。",
        "csharp-playback-unavailable" => "该播放流程尚无经过验证的 C# 映射；当前播放只使用 C# 解析、解密与代理，不调用 Java、Python 或外部适配脚本。",
        "csharp-page-playback-unavailable" => "该播放页没有提供已知格式的媒体地址，或取流依赖尚未映射的站点脚本；当前只使用 C# 读取播放器数据，不执行网页播放脚本。",
        "external-media-proxy" => "该地址依赖外部适配器的本机媒体代理，当前播放仅接受本程序创建的 C# 代理。",
        "amns-bddj-session" => "百度短剧未返回剧集。当前会话缺少已获接口认可的 BAIDUCUID，仍可浏览目录。",
        "amns-hxq-signature" => "韩剧除 awSign 外还依赖 hxqSign 的设备校验、请求签名与响应密钥派生，尚未完成 C# 验证。",
        "amns-hema-session" => "盒马依赖风控设备会话、匿名用户会话和 MyCrypto.awSign 签名；当前缺少可验证的 Windows/C# 实现。",
        "amns-tsty-signature" => "富强使用 awSign 和 AES-GCM，还动态加载 XChaCha20-Poly1305 解密组件。当前未验证完整签名和密钥流程。",
        _ => "仓库与适配包未提供可用的桌面适配规则，通用适配也未能处理该站点。"
    };
    public bool IsPermanent => Reason is "invalid-cms-api" or "missing-site-api" or "android-native-library" or "arm-so-protected" or "encrypted-native-ext" or "remote-dex-loader" or "pack-unadaptable" or "pack-info-only" or "native-crypto-unverified";
    private string? NativeOperation
    {
        get
        {
            const string prefix = "com.github.catvod.spider.MyCrypto.";
            if (Data["adapterErrorSite"] is not string value || !value.StartsWith(prefix, StringComparison.Ordinal)) return null;
            var name = value[prefix.Length..].Split(':')[0];
            return name.Length is > 0 and <= 64 && name.All(c => char.IsAsciiLetterOrDigit(c) || c == '_') ? "MyCrypto." + name : null;
        }
    }
}
