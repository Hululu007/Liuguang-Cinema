using System.Net;
using System.Net.Sockets;

namespace TV.Services.Link;

internal sealed partial class SiteLink
{
    private CancellationTokenSource? _cable;
    private TcpListener? _cableListener;
    private bool _cableReady;
    private string _cableInfo="";
    private Task _cableWorker=Task.CompletedTask;
    // The regression assembly supplies an isolated transport instead of touching a real device.
    internal Func<CancellationToken,Task<Stream>>? TestUsbTransport { private get; set; }
    // Regression builds can share a machine with an installed running copy.
    // Only the host listener is ephemeral. The device contract and no-rebind
    // check remain identical, including when exercising an actual ADB transport.
    internal bool TestIsolatedCable { private get; set; }
    internal Task CableStopped { get { lock (_gate) return _cableWorker; } }
    internal bool CableReady { get { lock (_gate) return _cableReady; } }
    internal string CableStatus { get { lock (_gate) return _cableInfo.Length>0 ? _cableInfo : "USB 通道未开启"; } }

    private void StartUsb()
    {
        if (_cable!=null) return;
        EnsureCertificate();
        var listener=new TcpListener(IPAddress.Loopback,TestIsolatedCable ? 0 : LinkWire.CablePort) { ExclusiveAddressUse=true };
        try { listener.Start(4); }
        catch (SocketException)
        {
            listener.Stop();
            _cableReady=false;
            _cableInfo="本机 USB 端口 41767 已占用，请关闭冲突程序后重试";
            return;
        }
        var cable=new CancellationTokenSource();
        _cable=cable;
        _cableListener=listener;
        _cableInfo="正在查找 USB 设备…";
        _cableReady=false;
        var token=cable.Token;
        var previous=_cableWorker;
        var bridge=new UsbBridge(TestUsbTransport, ((IPEndPoint)listener.LocalEndpoint).Port);
        _cableWorker=Task.Run(async () =>
        {
            await previous.ConfigureAwait(false);
            await MonitorCableAsync(bridge,token).ConfigureAwait(false);
        });
        _ = _cableWorker.ContinueWith(_ => cable.Dispose(), TaskScheduler.Default);
        _=AcceptAsync(listener,null,_certificate!,token);
    }

    private void CableChanged(string text, bool ready, CancellationToken token)
    {
        lock (_gate)
        {
            if (token.IsCancellationRequested || _cableInfo==text && _cableReady==ready) return;
            _cableInfo=text;
            _cableReady=ready;
        }
        Changed?.Invoke();
    }

    private async Task MonitorCableAsync(UsbBridge bridge,CancellationToken token)
    {
        var nextStart=DateTimeOffset.MinValue;
        try
        {
            while (!token.IsCancellationRequested)
            {
                using var attempt=CancellationTokenSource.CreateLinkedTokenSource(token);
                attempt.CancelAfter(TimeSpan.FromSeconds(5));
                var ready=false;
                try
                {
                    await bridge.EnsureAsync(attempt.Token).ConfigureAwait(false);
                    CableChanged("USB 已就绪 · 仅本机回环",true,token);
                    ready=true;
                }
                catch (UsbBridge.NotReady ex) { CableChanged(ex.Message,false,token); }
                catch (SocketException ex) when (ex.SocketErrorCode==SocketError.ConnectionRefused)
                {
                    if (!UsbTools.Configured)
                        CableChanged("未启动 ADB，请先选择官方平台工具",false,token);
                    else if (nextStart<=DateTimeOffset.UtcNow && TestUsbTransport==null)
                    {
                        nextStart=DateTimeOffset.UtcNow.AddSeconds(30);
                        CableChanged("正在启动已选择的 ADB…",false,token);
                        try
                        {
                            await UsbTools.StartAsync(attempt.Token).ConfigureAwait(false);
                            continue;
                        }
                        catch (Exception error) when (error is not OutOfMemoryException)
                        {
                            CableChanged("平台工具不可用或已变化，请重新选择 adb.exe",false,token);
                        }
                    }
                }
                catch (Exception ex) when (ex is OperationCanceledException or IOException or SocketException or InvalidDataException)
                {
                    CableChanged("正在重新连接 USB，请核对调试授权",false,token);
                }
                await Task.Delay(ready ? 5000 : 1800,token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            CableChanged("USB 服务中断，请重新开启数据线连接",false,token);
            Diagnostics.Log($"USB 联动中止: {ex.GetType().Name}");
        }
        finally
        {
            try
            {
                using var deadline=new CancellationTokenSource(TimeSpan.FromMilliseconds(1300));
                await bridge.RemoveAsync(deadline.Token).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                Diagnostics.Log($"USB 连接已关闭，映射未能复核: {ex.GetType().Name}");
            }
        }
    }

    private void StopUsb()
    {
        _cableReady=false;
        _cableInfo="";
        if (_cable==null) return;
        var cable=_cable;
        var listener=_cableListener;
        _cable=null;
        _cableListener=null;
        cable.Cancel();
        listener?.Stop();
        if (_session is { Usb:true } session)
        {
            session.Dispose();
            _session=null;
        }
    }
}
