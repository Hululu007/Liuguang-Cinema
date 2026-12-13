using System.ComponentModel;
using System.Runtime.InteropServices;
using TV.Models;

namespace TV.Services.Library;

/// <summary>
/// Windows SMB / UNC / Mapped NAS share helper with bounded non-blocking connection validation
/// and clean Win32 WNetAddConnection2W authentication support.
/// </summary>
internal static partial class NasShareConnector
{
    private const int ResourceTypeDisk = 1;
    private const int ErrorAlreadyAssigned = 85;
    private const int ErrorSessionCredentialConflict = 1219;
    private const int ErrorAccessDenied = 5;
    private const int ErrorLogonFailure = 1326;
    private const int ErrorInvalidPassword = 86;
    private const int ErrorBadNetPath = 53;
    private const int ErrorBadNetName = 67;
    private const int ErrorNetworkUnreachable = 1231;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NetResource
    {
        public int Scope;
        public int Type;
        public int DisplayType;
        public int Usage;
        public string? LocalName;
        public string? RemoteName;
        public string? Comment;
        public string? Provider;
    }

    [DllImport("mpr.dll", EntryPoint = "WNetAddConnection2W", CharSet = CharSet.Unicode)]
    private static extern int WNetAddConnection2(ref NetResource netResource, string? password, string? username, int flags);

    internal static string NormalizePath(string? rawPath)
    {
        if (string.IsNullOrWhiteSpace(rawPath)) return string.Empty;
        var trimmed = rawPath.Trim();
        if (trimmed.StartsWith("smb://", StringComparison.OrdinalIgnoreCase))
        {
            var body = trimmed["smb://".Length..].TrimStart('/');
            trimmed = @"\\" + body.Replace('/', '\\');
        }
        else if (trimmed.StartsWith("//", StringComparison.Ordinal))
        {
            trimmed = @"\\" + trimmed[2..].Replace('/', '\\');
        }
        else if (trimmed.StartsWith(@"\\", StringComparison.Ordinal))
        {
            trimmed = @"\\" + trimmed[2..].Replace('/', '\\');
        }
        else
        {
            trimmed = trimmed.Replace('/', '\\');
        }

        // Trim trailing slashes while keeping drive root "Z:\" intact.
        if (trimmed.Length > 3 && trimmed.EndsWith('\\'))
            trimmed = trimmed.TrimEnd('\\');
        return trimmed;
    }

    internal static bool IsUncPath(string? path) =>
        !string.IsNullOrWhiteSpace(path) && NormalizePath(path).StartsWith(@"\\", StringComparison.Ordinal);

    internal static string? ExtractShareRoot(string normalizedPath)
    {
        if (!normalizedPath.StartsWith(@"\\", StringComparison.Ordinal)) return null;
        var parts = normalizedPath[2..].Split('\\', StringSplitOptions.RemoveEmptyEntries);
        return parts.Length >= 2 ? $@"\\{parts[0]}\{parts[1]}" : null;
    }

    internal static bool IsPathWithinRoot(string candidatePath, string rootPath)
    {
        var normCandidate = NormalizePath(candidatePath);
        var normRoot = NormalizePath(rootPath);
        if (string.IsNullOrEmpty(normCandidate) || string.IsNullOrEmpty(normRoot)) return false;
        try
        {
            normCandidate = Path.GetFullPath(normCandidate).TrimEnd('\\');
            normRoot = Path.GetFullPath(normRoot).TrimEnd('\\');
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }
        if (normCandidate.Equals(normRoot, StringComparison.OrdinalIgnoreCase)) return true;
        var prefix = normRoot + '\\';
        return normCandidate.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
    }

    internal static async Task EnsureConnectedAsync(
        string serverId,
        string rawPath,
        string? username,
        string? password,
        CancellationToken cancellationToken)
    {
        var path = NormalizePath(rawPath);
        if (string.IsNullOrWhiteSpace(path))
            throw new InvalidDataException("请输入有效的 NAS 共享路径（如 \\\\192.168.1.10\\Movies 或 Z:\\Movies）。");

        var shareRoot = ExtractShareRoot(path);
        var task = Task.Run(() =>
        {
            if (shareRoot is not null && !string.IsNullOrWhiteSpace(username))
            {
                var nr = new NetResource
                {
                    Type = ResourceTypeDisk,
                    RemoteName = shareRoot
                };
                var code = WNetAddConnection2(ref nr, password ?? string.Empty, username.Trim(), 0);
                if (code == ErrorSessionCredentialConflict)
                    throw new MediaServerAuthException(serverId, "Windows 已使用另一组凭据连接该 NAS，请先断开现有共享会话后再切换账号。");
                if (code is ErrorLogonFailure or ErrorInvalidPassword or ErrorAccessDenied)
                    throw new MediaServerAuthException(serverId, "NAS 共享账号或密码验证失败，请核对凭据后重试。");
                if (code is ErrorBadNetPath or ErrorBadNetName or ErrorNetworkUnreachable)
                    throw new IOException($"无法连接到 NAS 共享路径（{shareRoot}），请确认设备在线且共享名称正确。");
                if (code != 0 && code != ErrorAlreadyAssigned && code != ErrorSessionCredentialConflict)
                {
                    var detail = new Win32Exception(code).Message;
                    if (!Directory.Exists(path))
                        throw new IOException($"连接 NAS 共享失败（错误码 {code}）：{detail}");
                }
            }

            if (!Directory.Exists(path))
            {
                if (shareRoot is not null && !string.IsNullOrWhiteSpace(username))
                    throw new IOException($"已认证 NAS 共享，但子目录不存在或无权限访问：{path}");
                throw new DirectoryNotFoundException($"无法访问路径：{path}。若该共享需要登录，请填写 NAS 用户名与密码。");
            }
        }, CancellationToken.None);

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(8));
        try
        {
            await task.WaitAsync(timeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException("连接 NAS 共享超时（8 秒），请检查局域网连通性或防火墙 SMB 端口。");
        }
    }
}
