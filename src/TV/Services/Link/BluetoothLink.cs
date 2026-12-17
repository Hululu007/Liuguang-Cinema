using System.Runtime.InteropServices.WindowsRuntime;
using Windows.Storage.Streams;
using Windows.Devices.Bluetooth;
using Windows.Devices.Bluetooth.Rfcomm;
using Windows.Networking.Sockets;
using Windows.Devices.Radios;

namespace TV.Services.Link;

/// <summary>One private RFCOMM service. Never changes discoverability or creates a system pairing.</summary>
internal sealed class BluetoothLink : IDisposable
{
    internal static readonly Guid Service = new("bc625d42-cef4-4bd3-911f-b2355e6eca96");
    private readonly object _gate = new();
    private readonly StreamSocketListener _listener = new();
    private RfcommServiceProvider? _provider;
    private Radio? _radio;
    private bool _closed;
    private Action<Stream>? _accepted;

    internal async Task OpenAsync(Action<Stream> accepted, CancellationToken token)
    {
        var adapter = await BluetoothAdapter.GetDefaultAsync().AsTask(token).ConfigureAwait(false);
        if (adapter is null || !adapter.IsClassicSupported) throw new NotSupportedException("此电脑没有可用的经典蓝牙");
        // Some Windows builds can advertise RFCOMM but cannot expose the radio object.
        // State monitoring is optional. We never request permission to change radio power.
        try { _radio = await adapter.GetRadioAsync().AsTask(token).ConfigureAwait(false); }
        catch (Exception ex) when (!token.IsCancellationRequested && ex is not OutOfMemoryException)
        {
            Diagnostics.Log($"无法观察蓝牙状态: {ex.GetType().Name}");
        }
        if (RadioOff) throw new IOException("蓝牙已关闭");
        var provider = await RfcommServiceProvider.CreateAsync(RfcommServiceId.FromUuid(Service))
            .AsTask(token).ConfigureAwait(false) ?? throw new NotSupportedException("蓝牙服务不可用");
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_closed, this);
            _accepted = accepted;
            _listener.ConnectionReceived += Receive;
        }
        await _listener.BindServiceNameAsync(provider.ServiceId.AsString(),
            SocketProtectionLevel.BluetoothEncryptionWithAuthentication).AsTask(token).ConfigureAwait(false);
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_closed, this);
            token.ThrowIfCancellationRequested();
            // Publish a short standard SDP ServiceName alongside the custom UUID. Some
            // Android stacks cache only named services when the first bond predates this app.
            using var name=new DataWriter();
            var title=System.Text.Encoding.UTF8.GetBytes("Liuguang Cinema");
            name.WriteByte(0x25);
            name.WriteByte((byte)title.Length);
            name.WriteBytes(title);
            provider.SdpRawAttributes[0x0100]=name.DetachBuffer();
            provider.StartAdvertising(_listener, false);
            _provider = provider;
        }
    }

    internal bool RadioOff => _radio?.State is RadioState.Off or RadioState.Disabled;

    internal async Task WaitForPowerAsync(bool on, CancellationToken token)
    {
        var radio = _radio;
        if (radio is null)
        {
            await Task.Delay(on ? TimeSpan.FromSeconds(30) : Timeout.InfiniteTimeSpan, token).ConfigureAwait(false);
            return;
        }
        var signal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void Check(Radio current, object args)
        {
            try
            {
                var state = current.State;
                if (on ? state == RadioState.On : state is RadioState.Off or RadioState.Disabled)
                    signal.TrySetResult();
            }
            catch (Exception ex) { signal.TrySetException(ex); }
        }
        radio.StateChanged += Check;
        try
        {
            Check(radio, EventArgs.Empty);
            await signal.Task.WaitAsync(on ? TimeSpan.FromSeconds(30) : Timeout.InfiniteTimeSpan, token).ConfigureAwait(false);
        }
        catch (TimeoutException) when (on) { }
        finally { radio.StateChanged -= Check; }
    }

    private void Receive(StreamSocketListener sender, StreamSocketListenerConnectionReceivedEventArgs args)
    {
        var socket = args.Socket;
        try
        {
            Action<Stream>? accept;
            lock (_gate) accept = _accepted;
            if (accept is null || socket.Information.ProtectionLevel != SocketProtectionLevel.BluetoothEncryptionWithAuthentication)
            {
                if (accept!=null) Diagnostics.Log("蓝牙连接缺少加密认证，已拒绝");
                socket.Dispose();
                return;
            }
            accept(new Duplex(socket));
        }
        catch (Exception ex)
        {
            socket.Dispose();
            Diagnostics.Log($"蓝牙接入未完成: {ex.GetType().Name}");
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_closed) return;
            _closed = true;
            _accepted = null;
            try
            {
                _listener.ConnectionReceived -= Receive;
                _provider?.StopAdvertising();
            }
            catch (Exception ex) { Diagnostics.Log($"蓝牙广播结束: {ex.GetType().Name}"); }
            finally { _provider = null; _listener.Dispose(); }
        }
    }

    // WinRT exposes two sequential streams. Avoid a second buffer around the TLS records.
    private sealed class Duplex(StreamSocket socket) : Stream
    {
        private readonly IInputStream _read = socket.InputStream;
        private readonly Stream _write = socket.OutputStream.AsStreamForWrite(0);
        private readonly byte[] _scratch = new byte[16*1024];
        private int _disposed;
        public override async ValueTask<int> ReadAsync(Memory<byte> data, CancellationToken token = default)
        {
            if (data.IsEmpty) return 0;
            // ClientHello is much shorter than the record buffer. Do not wait for a
            // full 16 KiB read before sending the server certificate.
            var size=Math.Min(_scratch.Length,data.Length);
            var buffer=_scratch.AsBuffer(0,0,size);
            var received=await _read.ReadAsync(buffer,(uint)size,InputStreamOptions.Partial)
                .AsTask(token).ConfigureAwait(false);
            var bytes=checked((int)received.Length);
            if (bytes>size) throw new InvalidDataException();
            if (!ReferenceEquals(received,buffer)) received.CopyTo(0,_scratch,0,bytes);
            _scratch.AsMemory(0,bytes).CopyTo(data);
            return bytes;
        }
        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> data, CancellationToken token = default)
        {
            while (!data.IsEmpty)
            {
                var size=Math.Min(data.Length,4096);
                await _write.WriteAsync(data[..size],token).ConfigureAwait(false);
                data=data[size..];
            }
            await _write.FlushAsync(token).ConfigureAwait(false);
        }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        protected override void Dispose(bool disposing)
        {
            if (disposing && Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                socket.Dispose();
                _read.Dispose();
                _write.Dispose();
            }
            base.Dispose(disposing);
        }
        public override bool CanRead => _disposed == 0;
        public override bool CanWrite => _disposed == 0;
        public override bool CanSeek => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() => _write.Flush();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
    }
}
