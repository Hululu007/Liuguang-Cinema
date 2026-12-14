using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.Windows.AppLifecycle;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using TV.Services;
using TV.Services.Library;
using TV.Services.Persistence;
using TV.Services.Playback;

namespace TV;

internal static class Program
{
    private static AppInstance? _activationOwner;

    [STAThread]
    private static void Main(string[] args)
    {
        if (args is [Services.Widgets.WidgetWorker.Argument])
        {
            Environment.ExitCode = Services.Widgets.WidgetWorker.Run();
            return;
        }
        if (args is [MagnetMetadataWorker.Argument])
        {
            Environment.ExitCode = MagnetMetadataWorker.RunAsync().GetAwaiter().GetResult();
            return;
        }
        WinRT.ComWrappersSupport.InitializeComWrappers();
        var startupVideos = VideoArguments(args);
        var startupVideo = startupVideos.Count > 0 ? startupVideos[0] : null;
        AppInstance? instance = null;
        try
        {
            var profile = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(AppPaths.Root.ToUpperInvariant())));
            instance = AppInstance.FindOrRegisterForKey("TV-" + profile);
            if (!instance.IsCurrent)
            {
                try
                {
                    Task.Run(async () =>
                    {
                        var activation = AppInstance.GetCurrent().GetActivatedEventArgs();
                        await instance.RedirectActivationToAsync(activation).AsTask()
                            .WaitAsync(TimeSpan.FromSeconds(6)).ConfigureAwait(false);
                    }).GetAwaiter().GetResult();
                }
                catch (Exception ex) { Diagnostics.Log($"窗口唤回失败: {ex.Message}"); }
                return;
            }
        }
        catch (Exception ex)
        {
            // Fallback gracefully on restricted/older Windows environments where AppLifecycle single-instance IPC is unavailable.
            Diagnostics.Log($"单实例注册降级继续启动: {ex.GetType().Name} {ex.Message}");
            instance = null;
        }

        App.PlayerOnly = startupVideo is not null;
        App.StartupVideoPath = startupVideo;
        App.StartupVideoPaths = startupVideos;
        _activationOwner = instance;
        try
        {
            Application.Start(parameters =>
            {
                var dispatcher = DispatcherQueue.GetForCurrentThread();
                SynchronizationContext.SetSynchronizationContext(new DispatcherQueueSynchronizationContext(dispatcher));
                if (instance is not null)
                {
                    instance.Activated += (_, activation) => dispatcher.TryEnqueue(() =>
                    {
                        if (App.Window?.IsClosing == true) return;
                        var paths = VideoArguments(activation);
                        if (paths.Count > 0) App.OpenLocal(paths);
                        else App.Window?.RestoreWindow();
                    });
                }
                _ = new App();
            });
        }
        finally
        {
            ReleaseActivationKey();
            Diagnostics.Shutdown();
        }
    }

    internal static void ReleaseActivationKey()
    {
        var instance = _activationOwner;
        if (instance is null) return;
        try
        {
            instance.UnregisterKey();
            _activationOwner = null;
            Diagnostics.Log("Activation key released");
        }
        catch (Exception ex)
        {
            Diagnostics.Log($"释放单实例注册失败 ({ex.GetType().Name} 0x{ex.HResult:X8})");
        }
    }

    private static IReadOnlyList<string> VideoArguments(AppActivationArguments activation)
    {
        if (activation.Data is not Windows.ApplicationModel.Activation.ILaunchActivatedEventArgs launch) return [];
        if (string.IsNullOrWhiteSpace(launch.Arguments)) return [];
        // 非打包应用的重定向包含完整命令行，argv[0] 是可执行文件。
        var argv = CommandLineToArgvW(launch.Arguments, out var argc);
        if (argv == 0) return [];
        try
        {
            if (argc <= 1) return [];
            var raw = new List<string>(argc - 1);
            for (var i = 1; i < argc; i++)
            {
                if (Marshal.PtrToStringUni(Marshal.ReadIntPtr(argv, i * IntPtr.Size)) is { Length: > 0 } arg)
                    raw.Add(arg);
            }
            return VideoArguments(raw);
        }
        finally { _ = LocalFree(argv); }
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern nint CommandLineToArgvW(string commandLine, out int argumentCount);

    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern nint LocalFree(nint memory);

    internal static IReadOnlyList<string> VideoArguments(IEnumerable<string> rawArgs) =>
        LocalMediaService.NormalizeLaunchArguments(rawArgs);

    internal static string? VideoArgument(string? argument) =>
        LocalMediaService.NormalizeLaunchArgument(argument);
}
