using Microsoft.Graphics.Display;
using Microsoft.UI;
using SharpDX.DXGI;
using System.Globalization;
using System.Runtime.InteropServices;

namespace TV.Services.Playback;

internal static class VideoDisplay
{
    // Use the default hardware adapter that VideoView and D3D11CreateDevice select.
    // Checking the primary monitor would misidentify hybrid-graphics machines.
    private static readonly Lazy<bool> FrameQueue = new(ProbeFrameQueue);
    internal static bool PreferFrameQueue => FrameQueue.Value;

    private static bool ProbeFrameQueue()
    {
        try
        {
            using var factory = new Factory1();
            using var adapter = factory.GetAdapter1(0);
            var gpu = adapter.Description1;
            if (adapter.IsInterfaceSupported<Device>(out long revision) &&
                SmartPlaybackOrchestrator.NeedsFrameQueue(gpu.VendorId, gpu.DeviceId, revision))
            {
                Diagnostics.Log("D3D11 命中已复测的呈现等待问题，常规点播使用独立帧队列");
                return true;
            }
        }
        catch (Exception ex) { Diagnostics.Log($"DXGI adapter query unavailable: {ex.GetType().Name}"); }
        return false;
    }

    public static bool IsHdrActive(WindowId window)
    {
        try
        {
            using var display = DisplayInformation.CreateForWindowId(window);
            return display.GetAdvancedColorInfo().CurrentAdvancedColorKind == DisplayAdvancedColorKind.HighDynamicRange;
        }
        catch (Exception ex)
        {
            Diagnostics.Log($"HDR display query unavailable: {ex.GetType().Name}");
            return false;
        }
    }

    public static nint RetainNativeReference(string[] options, string optionName)
    {
        var prefix = $"--{optionName}=0x";
        var handle = options.FirstOrDefault(option => option.StartsWith(prefix, StringComparison.Ordinal));
        if (handle is null || !nint.TryParse(handle.AsSpan(prefix.Length), NumberStyles.HexNumber,
            CultureInfo.InvariantCulture, out var pointer) || pointer == 0)
            throw new InvalidOperationException("无法连接视频渲染表面。");

        Marshal.AddRef(pointer);
        return pointer;
    }

    public static bool TryEnableHdrOutput(nint pointer)
    {
        if (pointer == 0) return false;
        try
        {
            // VideoView supplies its own composition swap chain. Give VLC 10-bit buffers
            // before it takes its first reference to the back buffer.
            Marshal.AddRef(pointer);
            using var swapChain = new SwapChain1(pointer);
            using var color = swapChain.QueryInterface<SwapChain3>();
            var description = swapChain.Description1;
            var colorSpace = ColorSpaceType.RgbFullG2084NoneP2020;
            if (description.Format != Format.R10G10B10A2_UNorm)
                swapChain.ResizeBuffers(0, description.Width, description.Height, Format.R10G10B10A2_UNorm, description.Flags);
            if (color.CheckColorSpaceSupport(colorSpace).HasFlag(SwapChainColorSpaceSupportFlags.Present))
                return true;

            swapChain.ResizeBuffers(0, description.Width, description.Height, description.Format, description.Flags);
        }
        catch (Exception ex)
        {
            Diagnostics.Log($"HDR composition surface unavailable ({ex.GetType().Name} 0x{ex.HResult:X8})");
        }
        return false;
    }
}
