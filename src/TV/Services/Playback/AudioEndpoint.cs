using System.Runtime.InteropServices;

namespace TV.Services.Playback;

// Shared MMDevice activation only. No microphone, loopback, mixer or system settings access
// is needed to prepare a render endpoint. All COM objects stay on the creating thread.
internal static class AudioEndpoint
{
    internal static IAudioClient? OpenDefaultRenderClient()
    {
        var enumeratorType = Type.GetTypeFromCLSID(new Guid("BCDE0395-E52F-467C-8E3D-C4579291692E"));
        if (enumeratorType is null) return null;
        var enumerator = (IMMDeviceEnumerator)Activator.CreateInstance(enumeratorType)!;
        try
        {
            Marshal.ThrowExceptionForHR(enumerator.GetDefaultAudioEndpoint(0 /* eRender */, 1 /* eMultimedia */, out var device));
            try
            {
                var iid = typeof(IAudioClient).GUID;
                Marshal.ThrowExceptionForHR(device.Activate(ref iid, 23 /* CLSCTX_ALL */, 0, out var obj));
                return (IAudioClient)obj;
            }
            finally { Marshal.ReleaseComObject(device); }
        }
        finally { Marshal.ReleaseComObject(enumerator); }
    }

    [ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDeviceEnumerator
    {
        int EnumAudioEndpoints(int dataFlow, uint dwStateMask, out nint ppDevices);
        [PreserveSig]
        int GetDefaultAudioEndpoint(int dataFlow, int role, out IMMDevice ppEndpoint);
    }

    [ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDevice
    {
        [PreserveSig]
        int Activate(ref Guid iid, uint dwClsCtx, nint pActivationParams, [MarshalAs(UnmanagedType.IUnknown)] out object ppInterface);
    }

    [ComImport, Guid("1CB9AD4C-DBFA-4c32-B178-C2F568A703B2"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IAudioClient
    {
        [PreserveSig] int Initialize(int shareMode, uint streamFlags, long hnsBufferDuration, long hnsPeriodicity, nint pFormat, nint audioSessionGuid);
        [PreserveSig] int GetBufferSize(out uint numBufferFrames);
        [PreserveSig] int GetStreamLatency(out long latency);
        [PreserveSig] int GetCurrentPadding(out uint numPaddingFrames);
        [PreserveSig] int IsFormatSupported(int shareMode, nint pFormat, out nint closestMatch);
        [PreserveSig] int GetMixFormat(out nint ppDeviceFormat);
        [PreserveSig] int GetDevicePeriod(out long defaultPeriod, out long minimumPeriod);
        [PreserveSig] int Start();
        [PreserveSig] int Stop();
        [PreserveSig] int Reset();
        [PreserveSig] int SetEventHandle(nint eventHandle);
        [PreserveSig] int GetService(ref Guid riid, [MarshalAs(UnmanagedType.IUnknown)] out object ppv);
    }

    [ComImport, Guid("F294ACFC-3146-4483-A7BF-ADDCA7C260E2"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioRenderClient
    {
        [PreserveSig] int GetBuffer(uint frames, out nint samples);
        [PreserveSig] int ReleaseBuffer(uint frames, uint flags);
    }

    internal enum Readiness { Ready, Unavailable, Unknown, Timeout }

    internal static bool RequiresFallback(Readiness result, int mode) =>
        mode == 0 && result is Readiness.Unavailable or Readiness.Timeout;

    internal static async Task<Readiness> WaitAsync(Task<Readiness> pending, TimeSpan timeout, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        try { return await pending.WaitAsync(timeout, token).ConfigureAwait(false); }
        catch (TimeoutException) { return Readiness.Timeout; }
    }

    internal static Task<Readiness> PrepareForDirectSound()
    {
        var ready = new TaskCompletionSource<Readiness>(TaskCreationOptions.RunContinuationsAsynchronously);
        _ = Task.Run(() => ready.TrySetResult(Prepare(ready)));
        return ready.Task;
    }

    internal static Readiness Prepare(TaskCompletionSource<Readiness>? handoff = null)
    {
        const uint noPersist = 0x00080000, silent = 2;
        var start = Environment.TickCount64;
        var phase = "打开默认输出";
        try
        {
            var client = OpenDefaultRenderClient();
            if (client is null) return Readiness.Unknown;
            try
            {
                phase = "读取混音格式";
                Marshal.ThrowExceptionForHR(client.GetMixFormat(out var format));
                try
                {
                    // Initialize a separate nonpersistent render session in the endpoint's own
                    // format. Invalidating this session must never change the player's volume.
                    var session = Guid.NewGuid();
                    phase = "初始化共享输出";
                    var sessionPointer = Marshal.AllocCoTaskMem(16);
                    try
                    {
                        Marshal.StructureToPtr(session, sessionPointer, false);
                        Marshal.ThrowExceptionForHR(client.Initialize(0, noPersist, 800_000, 0, format, sessionPointer));
                    }
                    finally { Marshal.FreeCoTaskMem(sessionPointer); }
                }
                finally { Marshal.FreeCoTaskMem(format); }
                phase = "提交静音帧";
                Marshal.ThrowExceptionForHR(client.GetBufferSize(out var frames));
                var guid = typeof(IAudioRenderClient).GUID;
                Marshal.ThrowExceptionForHR(client.GetService(ref guid, out var renderObject));
                var renderer = (IAudioRenderClient)renderObject;
                try
                {
                    Marshal.ThrowExceptionForHR(renderer.GetBuffer(frames, out _));
                    Marshal.ThrowExceptionForHR(renderer.ReleaseBuffer(frames, silent));
                    Marshal.ThrowExceptionForHR(client.Start());
                    Thread.Sleep(65);
                    // Keep the silent session alive through DirectSound's first buffer.
                    // A bounded handoff avoids a second cold activation of the device.
                    if (handoff?.TrySetResult(Readiness.Ready) == true) Thread.Sleep(950);
                    Marshal.ThrowExceptionForHR(client.Stop());
                }
                finally { Marshal.ReleaseComObject(renderer); }
            }
            finally { Marshal.ReleaseComObject(client); }
            Diagnostics.Log($"冷启动音频预热: WASAPI ready, elapsed={Environment.TickCount64 - start}ms");
            return Readiness.Ready;
        }
        catch (Exception ex)
        {
            Diagnostics.Log($"音频预热在{phase}失败: 0x{ex.HResult:X8}, elapsed={Environment.TickCount64 - start}ms");
            return ClassifyError(ex.HResult);
        }
    }

    // Missing default device, device removed/in use, audio service stopped or RPC unavailable.
    // A format or warm-up-specific error alone does not prove that VLC cannot render audio.
    internal static Readiness ClassifyError(int hr) => (uint)hr is 0x80070490 or 0x88890004 or 0x8889000A or
        0x88890010 or 0x80070426 or 0x800706BA or 0x800706CC ? Readiness.Unavailable : Readiness.Unknown;
}
