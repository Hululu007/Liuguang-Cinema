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
        if (args is [MagnetMetadataWorker.Argument])
        {
            Environment.ExitCode = MagnetMetadataWorker.RunAsync().GetAwaiter().GetResult();
            return;
        }
        WinRT.ComWrappersSupport.InitializeComWrappers();
        var startupVideo = VideoArgument(args.FirstOrDefault(value => !string.IsNullOrWhiteSpace(value)));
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
                        if (VideoArgument(activation) is { } path) App.OpenLocal(path);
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

    private static string? VideoArgument(AppActivationArguments activation)
    {
        if (activation.Data is not Windows.ApplicationModel.Activation.ILaunchActivatedEventArgs launch) return null;
        if (string.IsNullOrWhiteSpace(launch.Arguments)) return null;
        // 非打包应用的重定向包含完整命令行，argv[0] 是可执行文件。
        var argv = CommandLineToArgvW(launch.Arguments, out var argc);
        if (argv == 0) return null;
        try { return argc > 1 ? VideoArgument(Marshal.PtrToStringUni(Marshal.ReadIntPtr(argv, IntPtr.Size))) : null; }
        finally { _ = LocalFree(argv); }
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern nint CommandLineToArgvW(string commandLine, out int argumentCount);

    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern nint LocalFree(nint memory);

    private static string? VideoArgument(string? argument)
    {
        var path = argument?.Trim().Trim('"');
        if (string.IsNullOrWhiteSpace(path)) return null;
        try
        {
            var fullPath = Path.GetFullPath(path);
            return File.Exists(fullPath) && LocalMediaService.IsSupportedMedia(fullPath) ? fullPath : null;
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }
    }
}
