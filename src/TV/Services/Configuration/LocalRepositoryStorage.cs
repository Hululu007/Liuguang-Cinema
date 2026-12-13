using System.IO.Compression;
using System.Text;
using TV.Services.Persistence;

namespace TV.Services.Configuration;

/// <summary>Owns imported files; file reads never grant remote configurations arbitrary disk access.</summary>
internal static class LocalRepositoryStorage
{
    private const long MaxBytes = 256L * 1024 * 1024;
    private static readonly HashSet<string> Extensions = new(StringComparer.OrdinalIgnoreCase)
        { ".json", ".txt", ".conf", ".js", ".py", ".jar", ".png", ".jpg", ".jpeg", ".webp", ".gif", ".m3u", ".m3u8", ".xml", ".md", ".php" };
    // A .php suffix is also used for downloaded plain-text channel lists.
    // Imported resources are read as bytes; this storage never runs a PHP interpreter.

    internal static bool IsManagedFile(Uri uri)
    {
        if (!uri.IsFile || uri.Host.Length != 0 || uri.Query.Length != 0 || uri.Fragment.Length != 0) return false;
        var path = Path.GetFullPath(uri.LocalPath);
        foreach (var directory in new[] { AppPaths.LocalRepositories, AppPaths.RepoPacks })
        {
            var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory)) + Path.DirectorySeparatorChar;
            if (!path.StartsWith(root, StringComparison.OrdinalIgnoreCase)) continue;
            for (var current = path; current.Length >= root.Length - 1; current = Path.GetDirectoryName(current)!)
            {
                if ((File.Exists(current) || Directory.Exists(current)) &&
                    (File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0) return false;
            }
            return true;
        }
        return false;
    }

    internal static async Task<byte[]> ReadAsync(Uri uri, int limit, CancellationToken token)
    {
        if (!IsManagedFile(uri)) throw new InvalidDataException("本地资源不在已导入的仓库目录内。");
        await using var stream = new FileStream(uri.LocalPath, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, true);
        if (stream.Length > limit) throw new InvalidDataException("本地资源超过允许大小。");
        using var output = new MemoryStream();
        var buffer = new byte[65536];
        int read;
        while ((read = await stream.ReadAsync(buffer, token).ConfigureAwait(false)) > 0)
        {
            if (output.Length + read > limit) throw new InvalidDataException("本地资源超过允许大小。");
            output.Write(buffer, 0, read);
        }
        return output.ToArray();
    }

    internal static async Task<(Uri Config, string Directory)> StageAsync(string path, CancellationToken token)
    {
        var source = new FileInfo(Path.GetFullPath(path));
        if (!source.Exists || source.Length > MaxBytes) throw new InvalidDataException("请选择不超过 256 MiB 的本地仓库。");
        var directory = Path.Combine(AppPaths.LocalRepositories, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            if (source.Extension.Equals(".zip", StringComparison.OrdinalIgnoreCase))
            {
                using var archive = ZipFile.OpenRead(source.FullName);
                if (archive.Entries.Count > 4096) throw new InvalidDataException("本地仓库文件过多。");
                var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                long total = 0;
                foreach (var entry in archive.Entries)
                {
                    token.ThrowIfCancellationRequested();
                    var relative = entry.FullName.Replace('\\', '/');
                    if (relative.StartsWith('/') || relative.Contains(':') || relative.Split('/').Any(p => p is ".." or ".") ||
                        ((entry.ExternalAttributes >> 16) & 0xF000) == 0xA000)
                        throw new InvalidDataException("本地仓库包含非法路径或链接。");
                    var target = Path.GetFullPath(Path.Combine(directory, relative));
                    if (!target.StartsWith(directory + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) || !seen.Add(target))
                        throw new InvalidDataException("本地仓库包含重复或越界路径。");
                    if (relative.EndsWith('/')) { Directory.CreateDirectory(target); continue; }
                    if (!Extensions.Contains(Path.GetExtension(target))) throw new InvalidDataException("本地仓库包含不支持的文件：" + relative);
                    if (entry.Length > MaxBytes - total) throw new InvalidDataException("本地仓库解压体积超过 256 MiB。");
                    Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                    await using var input = entry.Open();
                    await using var output = new FileStream(target, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                    var buffer = new byte[65536];
                    int read;
                    while ((read = await input.ReadAsync(buffer, token).ConfigureAwait(false)) > 0)
                    {
                        total += read;
                        if (total > MaxBytes) throw new InvalidDataException("本地仓库解压体积超过 256 MiB。");
                        await output.WriteAsync(buffer.AsMemory(0, read), token).ConfigureAwait(false);
                    }
                }
            }
            else
            {
                if (!new[] { ".json", ".txt", ".conf" }.Contains(source.Extension.ToLowerInvariant()))
                    throw new InvalidDataException("请选择 ZIP、JSON、TXT 或 CONF 仓库配置。");
                // A standalone configuration can be imported without copying unrelated files beside it.
                File.Copy(source.FullName, Path.Combine(directory, "config.json"));
                await CopyReferencesAsync(source.FullName, Path.Combine(directory, "config.json"), source.DirectoryName!, directory, new HashSet<string>(StringComparer.OrdinalIgnoreCase), token).ConfigureAwait(false);
            }
            var configs = Directory.GetFiles(directory, "*", SearchOption.AllDirectories)
                .Where(f => new[] { ".json", ".txt", ".conf" }.Contains(Path.GetExtension(f).ToLowerInvariant()))
                .OrderBy(f => Path.GetRelativePath(directory, f).Count(c => c == Path.DirectorySeparatorChar)).ToArray();
            var preferred = configs.Where(f => Path.GetFileName(f).Equals("config.json", StringComparison.OrdinalIgnoreCase)).ToArray();
            foreach (var file in preferred.Concat(configs.Except(preferred)))
            {
                try
                {
                    var config = SourceConfigService.Parse(SourceConfigService.DecodeConfig(await ReadAsync(new Uri(file), 8 * 1024 * 1024, token).ConfigureAwait(false)));
                    if (config.Sites.Count + config.Lives.Count + config.Urls.Count + config.StoreHouse.Count > 0)
                        return (new Uri(file), directory);
                }
                catch (Exception ex) when (ex is System.Text.Json.JsonException or InvalidDataException or FormatException) { }
            }
            throw new InvalidDataException("本地包内未找到有效的仓库配置。");
        }
        catch { Directory.Delete(directory, true); throw; }
    }

    private static async Task CopyReferencesAsync(string source, string target, string sourceRoot, string targetRoot, HashSet<string> seen, CancellationToken token)
    {
        if (!seen.Add(source) || seen.Count > 1024) return;
        if (new FileInfo(source).Length > 8 * 1024 * 1024) return;
        if (Path.GetExtension(source).ToLowerInvariant() is not (".json" or ".txt" or ".conf")) return;
        var text = Encoding.UTF8.GetString(await File.ReadAllBytesAsync(source, token).ConfigureAwait(false));
        foreach (System.Text.RegularExpressions.Match match in System.Text.RegularExpressions.Regex.Matches(text, "\"(\\./[^\";|]+)"))
        {
            var relative = match.Groups[1].Value.Replace("\\/", "/");
            var from = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(source)!, relative));
            var to = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(target)!, relative));
            if (!from.StartsWith(Path.TrimEndingDirectorySeparator(sourceRoot) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) ||
                !to.StartsWith(Path.TrimEndingDirectorySeparator(targetRoot) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) || !File.Exists(from) ||
                (File.GetAttributes(from) & FileAttributes.ReparsePoint) != 0 || !Extensions.Contains(Path.GetExtension(from))) continue;
            var hasLinkedAncestor = false;
            for (var parent = Path.GetDirectoryName(from); parent is not null && parent.Length >= Path.TrimEndingDirectorySeparator(sourceRoot).Length; parent = Path.GetDirectoryName(parent))
            {
                if (Directory.Exists(parent) && (File.GetAttributes(parent) & FileAttributes.ReparsePoint) != 0) { hasLinkedAncestor = true; break; }
                if (string.Equals(Path.TrimEndingDirectorySeparator(parent), Path.TrimEndingDirectorySeparator(sourceRoot), StringComparison.OrdinalIgnoreCase)) break;
            }
            if (hasLinkedAncestor) continue;
            if (new FileInfo(from).Length > 32 * 1024 * 1024 || Directory.GetFiles(targetRoot, "*", SearchOption.AllDirectories).Sum(f => new FileInfo(f).Length) + new FileInfo(from).Length > MaxBytes)
                throw new InvalidDataException("本地资源超过允许大小。");
            Directory.CreateDirectory(Path.GetDirectoryName(to)!);
            if (!File.Exists(to)) File.Copy(from, to);
            await CopyReferencesAsync(from, to, sourceRoot, targetRoot, seen, token).ConfigureAwait(false);
        }
    }
}
