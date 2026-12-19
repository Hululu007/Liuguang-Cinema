using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Text.Json;
using TV.Models;
using TV.Services.Persistence;
using TV.Services.Playback;

namespace TV.Services.Library;

public sealed class LocalMediaService : IDisposable
{
    private readonly DatabaseService database;
    private static readonly HashSet<string> VideoExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".mp4", ".m4v", ".mkv", ".webm", ".avi", ".mov", ".ts", ".m2ts", ".mts", ".flv", ".f4v",
        ".wmv", ".asf", ".mpg", ".mpeg", ".vob", ".iso", ".3gp", ".3g2", ".rm", ".rmvb", ".ogv"
    };
    private static readonly HashSet<string> SupportedExtensions = new(VideoExtensions.Concat(AudioMedia.Extensions), StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, FileSystemWatcher> _watchers = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, byte> _pending = new(StringComparer.OrdinalIgnoreCase);
    private readonly SemaphoreSlim _refreshGate = new(1, 1);
    private readonly SemaphoreSlim _initializeGate = new(1, 1);
    private readonly CancellationTokenSource _lifetime = new();
    private readonly CancellationToken _lifetimeToken;
    private readonly Timer _timer;
    private bool _started;
    private int _disposed;

    public event EventHandler? Changed;
    public static IReadOnlySet<string> Extensions => SupportedExtensions;

    public LocalMediaService(DatabaseService database)
    {
        this.database = database;
        _lifetimeToken = _lifetime.Token;
        _timer = new Timer(_ => { if (_started && !_lifetimeToken.IsCancellationRequested) _ = RefreshInBackgroundAsync(); },
            null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        _refreshTimer = new Timer(_ => _ = DrainPendingAsync(), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
    }

    public async Task InitializeAsync(CancellationToken token = default)
    {
        if (_started) return;
        await _initializeGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if (_started) return;
            await _refreshGate.WaitAsync(token).ConfigureAwait(false);
            try
            {
                foreach (var folder in await ReadFoldersAsync(token).ConfigureAwait(false)) Watch(folder);
            }
            finally { _refreshGate.Release(); }
            _started = true;
            _timer.Change(TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(5));
        }
        finally { _initializeGate.Release(); }
    }

    private readonly Timer _refreshTimer;

    public async Task<IReadOnlyList<string>> GetFoldersAsync(CancellationToken token = default) => await ReadFoldersAsync(token).ConfigureAwait(false);

    public async Task<int> ImportFilesAsync(IEnumerable<string> paths, CancellationToken token = default)
    {
        var files = paths.Where(IsSupportedMedia).Distinct(StringComparer.OrdinalIgnoreCase).Select(path => Read(path, string.Empty)).OfType<LocalMediaEntry>().ToArray();
        if (files.Length > 0) await database.SaveLocalFilesAsync(files, null, token).ConfigureAwait(false);
        Changed?.Invoke(this, EventArgs.Empty);
        return files.Length;
    }

    public async Task<int> AddFolderAsync(string path, CancellationToken token = default)
    {
        var folder = ValidateFolder(path);
        await _refreshGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var folders = (await ReadFoldersAsync(token).ConfigureAwait(false)).Append(folder).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            await database.SetSettingAsync("local.folders", JsonSerializer.Serialize(folders), token).ConfigureAwait(false);
            Watch(folder);
        }
        finally { _refreshGate.Release(); }
        var count = await RefreshFolderAsync(folder, token).ConfigureAwait(false);
        Changed?.Invoke(this, EventArgs.Empty);
        return count;
    }

    public async Task RemoveFolderAsync(string path, CancellationToken token = default)
    {
        path = Path.GetFullPath(NasShareConnector.NormalizePath(path));
        await _refreshGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            _pending.TryRemove(path, out _);
            if (_watchers.TryRemove(path, out var watcher)) watcher.Dispose();
            var folders = (await ReadFoldersAsync(token).ConfigureAwait(false)).Where(folder => !folder.Equals(path, StringComparison.OrdinalIgnoreCase)).ToArray();
            await database.SetSettingAsync("local.folders", JsonSerializer.Serialize(folders), token).ConfigureAwait(false);
            await database.RemoveLocalFileAsync(path, path, token).ConfigureAwait(false);
        }
        finally { _refreshGate.Release(); }
        Changed?.Invoke(this, EventArgs.Empty);
    }

    public Task<List<LocalMediaEntry>> GetFilesAsync(CancellationToken token = default) => database.GetLocalFilesAsync(token);

    public async Task RemoveFileAsync(string path, CancellationToken token = default)
    {
        path = Path.GetFullPath(path);
        await database.RemoveLocalFileAsync(path, token: token).ConfigureAwait(false);
        Changed?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>
    /// Clears all watched folder registrations and indexed local file entries without deleting any media files on disk.
    /// </summary>
    public async Task ClearIndexAsync(CancellationToken token = default)
    {
        await _refreshGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            _pending.Clear();
            foreach (var (_, watcher) in _watchers) watcher.Dispose();
            _watchers.Clear();
            await database.DeleteSettingAsync("local.folders", token).ConfigureAwait(false);
            await database.ClearTableAsync("local_files", token).ConfigureAwait(false);
        }
        finally { _refreshGate.Release(); }
        Changed?.Invoke(this, EventArgs.Empty);
    }

    public async Task RefreshAsync(CancellationToken token = default)
    {
        foreach (var folder in await ReadFoldersAsync(token).ConfigureAwait(false))
        {
            if (Directory.Exists(folder)) await RefreshFolderAsync(folder, token).ConfigureAwait(false);
        }
        Changed?.Invoke(this, EventArgs.Empty);
    }

    private async Task<int> RefreshFolderAsync(string folder, CancellationToken token)
    {
        await _refreshGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var scan = await Task.Run(() => ScanFolder(folder, token), token).ConfigureAwait(false);
            var registered = await ReadFoldersAsync(token).ConfigureAwait(false);
            if (!registered.Contains(folder, StringComparer.OrdinalIgnoreCase)) return 0;
            token.ThrowIfCancellationRequested();
            await database.SaveLocalFilesAsync(scan.Files, scan.Complete ? folder : null, token).ConfigureAwait(false);
            Watch(folder);
            return scan.Files.Count;
        }
        finally { _refreshGate.Release(); }
    }

    internal static (List<LocalMediaEntry> Files, bool Complete) ScanFolder(string folder, CancellationToken token, int maximumFiles = 5000)
    {
        var files = new List<LocalMediaEntry>();
        var directories = new Stack<string>();
        directories.Push(folder);
        var complete = true;
        var options = new EnumerationOptions { IgnoreInaccessible = false,
            AttributesToSkip = FileAttributes.ReparsePoint | FileAttributes.System, ReturnSpecialDirectories = false };
        while (directories.TryPop(out var directory))
        {
            token.ThrowIfCancellationRequested();
            try
            {
                foreach (var path in Directory.EnumerateFiles(directory, "*", options))
                {
                    token.ThrowIfCancellationRequested();
                    if (!IsSupportedMedia(path)) continue;
                    if (files.Count >= maximumFiles) return (files, false);
                    if (Read(path, folder) is { } file) files.Add(file);
                    else complete = false;
                }
                foreach (var child in Directory.EnumerateDirectories(directory, "*", options)) directories.Push(child);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                complete = false;
                Diagnostics.Log($"本地媒体目录读取失败: {ex.GetType().Name}");
            }
        }
        return (files, complete);
    }

    private async Task RefreshInBackgroundAsync()
    {
        try { await RefreshAsync(_lifetimeToken).ConfigureAwait(false); }
        catch (OperationCanceledException) when (_lifetimeToken.IsCancellationRequested) { }
        catch (Exception ex) { Diagnostics.Log($"本地媒体定时刷新失败: {ex.GetType().Name}"); }
    }

    private async Task<string[]> ReadFoldersAsync(CancellationToken token)
    {
        try
        {
            var json = await database.GetSettingAsync("local.folders", token).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(json)) return [];
            return (JsonSerializer.Deserialize<string[]>(json) ?? []).Where(folder => !string.IsNullOrWhiteSpace(folder))
                .Select(folder => folder.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        }
        catch (Exception ex) when (ex is JsonException or IOException)
        {
            Diagnostics.Log($"本地媒体目录设置读取失败: {ex.GetType().Name}");
            return [];
        }
    }

    private void Watch(string folder)
    {
        if (_lifetimeToken.IsCancellationRequested || !Directory.Exists(folder) || _watchers.ContainsKey(folder)) return;
        try
        {
            var watcher = new FileSystemWatcher(folder) { IncludeSubdirectories = true, InternalBufferSize = 64 * 1024, NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite | NotifyFilters.Size };
            FileSystemEventHandler changed = (_, args) => Schedule(args.FullPath, null, folder);
            RenamedEventHandler renamed = (_, args) => Schedule(args.FullPath, args.OldFullPath, folder);
            watcher.Created += changed;
            watcher.Changed += changed;
            watcher.Deleted += changed;
            watcher.Renamed += renamed;
            watcher.Error += (_, _) =>
            {
                if (_watchers.TryRemove(folder, out var failed)) failed.Dispose();
                Watch(folder);
                Schedule(folder, null, folder);
            };
            watcher.EnableRaisingEvents = true;
            if (!_watchers.TryAdd(folder, watcher)) watcher.Dispose();
            else if (_lifetimeToken.IsCancellationRequested && _watchers.TryRemove(new KeyValuePair<string, FileSystemWatcher>(folder, watcher)))
                watcher.Dispose();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Diagnostics.Log($"本地媒体目录监视不可用: {ex.GetType().Name}");
        }
    }

    private void Schedule(string path, string? oldPath, string folder)
    {
        var isRelevant = IsSupportedMedia(path) ||
            (!string.IsNullOrEmpty(oldPath) && IsSupportedMedia(oldPath)) ||
            string.IsNullOrEmpty(Path.GetExtension(path)) ||
            (!string.IsNullOrEmpty(oldPath) && string.IsNullOrEmpty(Path.GetExtension(oldPath)));
        if (!isRelevant) return;
        try
        {
            if (_lifetimeToken.IsCancellationRequested) return;
            _pending.TryAdd(folder, 0);
            _refreshTimer.Change(TimeSpan.FromMilliseconds(900), Timeout.InfiniteTimeSpan);
        }
        catch (ObjectDisposedException) { }
    }

    private async Task DrainPendingAsync()
    {
        foreach (var folder in _pending.Keys)
        {
            _pending.TryRemove(folder, out _);
            try { await RefreshFolderAsync(folder, _lifetimeToken).ConfigureAwait(false); }
            catch (OperationCanceledException) when (_lifetimeToken.IsCancellationRequested) { return; }
            catch (Exception ex) when (ex is not OperationCanceledException) { Diagnostics.Log($"本地媒体刷新失败: {ex.GetType().Name}"); }
        }
        if (_pending.IsEmpty) Changed?.Invoke(this, EventArgs.Empty);
    }

    private static string ValidateFolder(string path)
    {
        var folder = Path.GetFullPath(NasShareConnector.NormalizePath(path));
        if (!Directory.Exists(folder)) throw new DirectoryNotFoundException("选择的文件夹不存在。");
        var isUncShare = folder.StartsWith(@"\\", StringComparison.Ordinal);
        if (!isUncShare && folder.TrimEnd(Path.DirectorySeparatorChar).Equals(Path.GetPathRoot(folder)?.TrimEnd(Path.DirectorySeparatorChar), StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("不能直接监视整个磁盘，请选择视频所在的文件夹。");
        return folder;
    }

    private static LocalMediaEntry? Read(string path, string folder)
    {
        try
        {
            var file = new FileInfo(path);
            return file.Exists ? new LocalMediaEntry(file.FullName, Path.GetFileNameWithoutExtension(file.Name), folder, file.Length, file.LastWriteTimeUtc) : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    public static bool IsSupportedMedia(string path) => SupportedExtensions.Contains(Path.GetExtension(path));

    public static bool IsLocalLaunchMedia(string path)
    {
        var ext = Path.GetExtension(path);
        return SupportedExtensions.Contains(ext) ||
               ext.Equals(".m3u8", StringComparison.OrdinalIgnoreCase) ||
               ext.Equals(".m3u", StringComparison.OrdinalIgnoreCase);
    }

    internal static string? NormalizeLaunchArgument(string? argument)
    {
        var path = argument?.Trim().Trim('"');
        if (string.IsNullOrWhiteSpace(path)) return null;
        if (Uri.TryCreate(path, UriKind.Absolute, out var uri) && uri.IsFile)
            path = uri.LocalPath;
        try
        {
            var fullPath = Path.GetFullPath(path);
            return File.Exists(fullPath) && IsLocalLaunchMedia(fullPath) ? fullPath : null;
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }
    }

    internal static IReadOnlyList<string> NormalizeLaunchArguments(IEnumerable<string> rawArgs)
    {
        var results = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var arg in rawArgs)
        {
            if (NormalizeLaunchArgument(arg) is { } full && seen.Add(full))
                results.Add(full);
        }
        return results;
    }

    private static bool IsExtension(string path, params string[] extensions) =>
        extensions.Contains(Path.GetExtension(path), StringComparer.OrdinalIgnoreCase);

    public static PlaybackRequest CreateRequest(string path, IReadOnlyList<string>? extraPaths = null)
    {
        var file = Path.GetFullPath(path);
        if (!File.Exists(file) || !IsLocalLaunchMedia(file)) throw new FileNotFoundException("本地媒体不存在或格式不受支持。", file);

        var isAudio = AudioMedia.IsAudio(file);
        var request = new PlaybackRequest
        {
            Kind = PlaybackKind.Vod,
            Url = new Uri(file).AbsoluteUri,
            Title = Path.GetFileNameWithoutExtension(file),
            SiteKey = "local",
            VodId = file,
            IsMusic = isAudio,
            Subtitle = Path.GetFileName(Path.GetDirectoryName(file) ?? string.Empty)
        };
        AttachSidecars(request, file);
        AttachLocalPlaylist(request, file, isAudio, extraPaths);
        return request;
    }

    private static void AttachLocalPlaylist(
        PlaybackRequest request,
        string activeFile,
        bool isAudio,
        IReadOnlyList<string>? explicitPaths)
    {
        var candidates = new List<string>();
        if (explicitPaths is { Count: > 1 })
        {
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var raw in explicitPaths)
            {
                try
                {
                    var full = Path.GetFullPath(raw);
                    if (File.Exists(full) && IsLocalLaunchMedia(full) && seen.Add(full))
                        candidates.Add(full);
                }
                catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { }
            }
        }
        else
        {
            var dir = Path.GetDirectoryName(activeFile);
            if (!string.IsNullOrWhiteSpace(dir) && Directory.Exists(dir))
            {
                try
                {
                    foreach (var sibling in Directory.EnumerateFiles(dir))
                    {
                        var full = Path.GetFullPath(sibling);
                        if (!IsLocalLaunchMedia(full)) continue;
                        if (AudioMedia.IsAudio(full) != isAudio) continue;
                        candidates.Add(full);
                        if (candidates.Count >= 500) break;
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
        }

        if (candidates.Count <= 1) return;
        candidates.Sort(static (a, b) => StrCmpLogicalW(Path.GetFileName(a), Path.GetFileName(b)));

        var activeIndex = candidates.FindIndex(p => string.Equals(p, activeFile, StringComparison.OrdinalIgnoreCase));
        if (activeIndex < 0)
        {
            candidates.Insert(0, activeFile);
            activeIndex = 0;
        }

        var episodes = new List<Episode>(candidates.Count);
        foreach (var item in candidates)
            episodes.Add(new Episode { Name = Path.GetFileNameWithoutExtension(item), Url = new Uri(item).AbsoluteUri });

        request.Lines = [new PlaybackLine { Name = explicitPaths is { Count: > 1 } ? "已选文件" : "同目录文件", Episodes = episodes }];
        request.LineIndex = 0;
        request.EpisodeIndex = activeIndex;
    }

    internal static void RefreshLocalRequestSidecars(PlaybackRequest request, string filePath)
    {
        request.Subtitles.Clear();
        request.Danmaku = null;
        request.MusicLyrics = null;
        request.MusicTranslatedLyrics = null;
        request.MusicCover = null;
        AttachSidecars(request, filePath);
    }

    [DllImport("shlwapi.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int StrCmpLogicalW(string psz1, string psz2);

    private static void AttachSidecars(PlaybackRequest request, string file)
    {
        try
        {
            var directory = Path.GetDirectoryName(file);
            if (directory is null) return;
            var basename = Path.GetFileNameWithoutExtension(file);
            var files = Directory.EnumerateFiles(directory, basename + ".*").Take(32).ToArray();
            if (request.IsMusic)
            {
                request.MusicLyrics = files.FirstOrDefault(path => Path.GetFileNameWithoutExtension(path).Equals(basename, StringComparison.OrdinalIgnoreCase) &&
                    IsExtension(path, ".lrc", ".txt"));
                request.MusicTranslatedLyrics = files.FirstOrDefault(path =>
                    Path.GetFileNameWithoutExtension(path).Equals(basename + ".translated", StringComparison.OrdinalIgnoreCase) &&
                    IsExtension(path, ".lrc", ".txt"));
                request.MusicCover = files.FirstOrDefault(path => IsExtension(path, ".jpg", ".jpeg", ".png", ".webp"));
                return;
            }
            request.Subtitles = files.Where(path => Cloud.CloudSubtitleFiles.IsSubtitle(path) &&
                    Cloud.CloudSubtitleFiles.Matches(basename,Path.GetFileName(path)))
                .OrderBy(path => Path.GetFileNameWithoutExtension(path).Length)
                .ThenBy(path => path,StringComparer.OrdinalIgnoreCase).Take(12).Select(path => new Uri(path)).ToList();
            var danmaku = files.Where(path => IsExtension(path, ".xml", ".json"))
                .OrderBy(path => Path.GetFileNameWithoutExtension(path).Equals(basename + ".danmaku", StringComparison.OrdinalIgnoreCase) ? 0
                    : Path.GetFileNameWithoutExtension(path).Equals(basename, StringComparison.OrdinalIgnoreCase) ? 1 : 2)
                .FirstOrDefault();
            if (danmaku is not null) request.Danmaku = new Uri(danmaku);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _lifetime.Cancel();
        foreach (var watcher in _watchers.Values) watcher.Dispose();
        _watchers.Clear();
        _refreshTimer.Dispose();
        _timer.Dispose();
        _lifetime.Dispose();
    }
}
