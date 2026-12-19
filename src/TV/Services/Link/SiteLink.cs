using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Net.NetworkInformation;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using TV.Models;
using TV.Services.Casting;
using TV.Services.Persistence;
using TV.Services.Vod;

namespace TV.Services.Link;

/// <summary>Separate LAN, USB loopback and Bluetooth listeners. Android always initiates pinned TLS.</summary>
internal sealed partial class SiteLink : IDisposable
{
    private sealed record State(bool Enabled = false, string Network = "", string Certificate = "",
        string Key = "", string Peer = "", LinkScope Scopes = LinkScope.None, bool Bluetooth = false, bool Usb = false);

    private readonly string _path = Path.Combine(AppPaths.Root, "site-link.bin");
    private readonly object _gate = new();
    private readonly SemaphoreSlim _handshakes = new(4, 4);
    private readonly SemaphoreSlim _syncWorker = new(1, 1);
    private State _state = new();
    private X509Certificate2? _certificate;
    private CastInterface? _network;
    private TcpListener? _listener;
    private CancellationTokenSource? _lifetime;
    private BluetoothLink? _bluetooth;
    private CancellationTokenSource? _radio;
    private string _radioProblem = "";
    private volatile LinkSession? _session;
    private string _code = "";
    private DateTimeOffset _expires;
    private bool _disposed;
    private string _problem = "";
    private readonly LinkSync _sync;
    private readonly DatabaseService _database;
    private int _networkChange;
    internal event Action<bool>? Synced;
    internal string SyncStatus => _session?.SyncStatus ?? (Paired ? "连接后自动同步" : "绑定后，两端均已开启的类别才会同步");
    internal LinkScope Scopes { get { lock (_gate) return _state.Scopes; } }
    internal void SyncNow() => _session?.RequestSync();
    internal void SetScopes(LinkScope scopes)
    {
        lock (_gate)
        {
            if (_disposed || _state.Scopes == scopes) return;
            Save(_state with { Scopes = scopes & LinkScope.All });
            // Re-negotiate the intersection. In-flight work cannot keep a revoked grant.
            _session?.Dispose();
            _session = null;
        }
        Changed?.Invoke();
    }

    internal event Action? Changed;
    internal bool Enabled { get { lock (_gate) return _state.Enabled; } }
    internal bool Paired { get { lock (_gate) return _state.Key.Length > 0; } }
    internal bool Connected => _session is { Ready: true };
    internal string Address { get { lock (_gate) return _network?.Address.ToString() ?? ""; } }
    internal string SavedNetwork { get { lock (_gate) return _state.Network; } }
    internal bool Bluetooth { get { lock (_gate) return _state.Bluetooth; } }
    internal bool BluetoothStarting { get { lock (_gate) return _radio != null && _bluetooth == null && _radioProblem.Length == 0; } }
    internal bool BluetoothReady { get { lock (_gate) return _bluetooth != null; } }
    internal string BluetoothStatus { get { lock (_gate) return _bluetooth != null ? "蓝牙已就绪" :
        _radioProblem.Length > 0 ? _radioProblem : _radio != null ? "正在准备蓝牙…" : "蓝牙未开启"; } }
    internal bool Usb { get { lock (_gate) return _state.Usb; } }
    internal bool BluetoothOnly { get { lock (_gate) return _state.Bluetooth && !_state.Usb && _state.Network.Length == 0; } }
    internal string CertificateId { get { lock (_gate) return _certificate is null ? "" : Fingerprint(); } }
    internal string Status
    {
        get
        {
            lock (_gate)
            {
                if (_session is { Ready: true } session) return $"已连接 {_state.Peer} · {(session.Bluetooth ? "蓝牙" : session.Usb ? "数据线" : "局域网")} · {session.Count} 个站点";
                if (_problem.Length > 0 && _bluetooth == null) return _problem;
                if (!_state.Enabled) return "已关闭";
                if (_listener is null && _bluetooth is null && !_cableReady)
                {
                    if (_state.Usb && _state.Bluetooth) return $"{CableStatus} · {BluetoothStatus}";
                    if (_state.Usb) return CableStatus;
                    if (_state.Bluetooth) return BluetoothStatus;
                    return "请选择连接方式";
                }
                if (_state.Key.Length > 0) return $"等待 {_state.Peer} 自动重连";
                return _expires > DateTimeOffset.UtcNow && _code.Length != 0
                    ? $"等待扫码 · 剩余 {(int)(_expires - DateTimeOffset.UtcNow).TotalSeconds + 1} 秒" : "尚未绑定手机";
            }
        }
    }

    internal SiteLink(DatabaseService database, Func<Configuration.SourceConfigService> config)
    {
        _database = database;
        _sync = new LinkSync(database, config);
        _sync.Applied += preferences => Synced?.Invoke(preferences);
        _database.LinkChanged += SyncNow;
        NetworkChange.NetworkAddressChanged += NetworkChanged;
        if (!File.Exists(_path)) return;
        try
        {
            var raw = SecretStore.Unprotect(File.ReadAllText(_path));
            _state = JsonSerializer.Deserialize<State>(raw) ?? throw new InvalidDataException();
            // Older versions labelled a tethered LAN adapter as USB. Preserve that address as LAN.
            if (_state.Usb && _state.Network.Length>0) _state=_state with { Usb=false };
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException or InvalidDataException)
        {
            _problem = "联动身份不可用，请重新开启并配对。";
        }
    }

    private void Save(State next)
    {
        var encrypted = SecretStore.Protect(JsonSerializer.Serialize(next));
        var stage = _path + ".tmp";
        File.WriteAllText(stage, encrypted);
        File.Move(stage, _path, overwrite: true);
        _state = next;
    }

    private async void NetworkChanged(object? sender, EventArgs args)
    {
        var revision = Interlocked.Increment(ref _networkChange);
        if (!Enabled) return;
        try
        {
            await Task.Delay(1100).ConfigureAwait(false);
            if (revision != Volatile.Read(ref _networkChange)) return;
            lock (_gate)
            {
                if (_disposed || !_state.Enabled || _state.Network.Length == 0 ||
                    _network?.Address.Equals(IPAddress.Loopback) == true) return;
                var selected = CastInterface.ReadAvailable().FirstOrDefault(n => n.Name == _state.Network);
                if (selected?.Address.Equals(_network?.Address) == true && _listener != null) return;
                StopNetwork();
                _problem = "";
                if (selected != null) Start(selected);
            }
            Changed?.Invoke();
        }
        catch (Exception ex) { ReportFailure(ex); }
    }

    internal void Resume()
    {
        try
        {
            lock (_gate)
            {
                if (_disposed || !_state.Enabled) return;
                if (_state.Bluetooth) StartBluetooth();
                if (_state.Usb) { StartUsb(); return; }
                if (_listener is not null || _state.Network.Length==0) return;
                var selected = CastInterface.ReadAvailable().FirstOrDefault(item => item.Name == _state.Network);
                if (selected is not null) Start(selected);
            }
        }
        catch (Exception ex) { ReportFailure(ex); }
        Changed?.Invoke();
    }

    internal void Toggle(bool enabled)
    {
        if (!enabled) { Configure(false, null); return; }
        State saved;
        lock (_gate) saved = _state;
        var choices = CastInterface.ReadAvailable();
        var selected = choices.FirstOrDefault(item => item.Name == saved.Network);
        if (saved.Network.Length == 0 && !saved.Bluetooth && !saved.Usb) selected = choices.FirstOrDefault();
        Configure(true, selected, saved.Bluetooth, saved.Usb, saved.Network);
    }

    internal void Configure(bool enabled, CastInterface? network, bool bluetooth = false, bool usb = false, string? savedNetwork = null)
    {
        try
        {
            lock (_gate)
            {
                if (_disposed) return;
                // Keep the remembered LAN adapter while USB is selected; the cable
                // listener is independent and must not erase the LAN preference.
                var name = network?.Name ?? savedNetwork ?? (usb ? _state.Network : "");
                if (usb) network = null;
                if (enabled && _state.Enabled && name == _state.Network && _state.Usb == usb && bluetooth == _state.Bluetooth &&
                    Equals(network?.Address, _network?.Address) && (!bluetooth || BluetoothReady) &&
                    (!usb || _cable!=null && !_cableWorker.IsCompleted)) return;
                _problem = "";
                if (!enabled)
                {
                    Stop();
                    Save(_state with { Enabled = false });
                }
                else
                {
                    _code = "";
                    Save(_state with { Enabled = true, Network = name, Bluetooth = bluetooth, Usb = usb });
                    if (!usb || _cableWorker.IsCompleted) StopUsb();
                    if (!bluetooth) StopBluetooth();
                    else StartBluetooth();
                    if (!Equals(_network?.Address, network?.Address))
                    {
                        StopNetwork();
                        if (network != null) Start(network);
                    }
                    if (usb) StartUsb();
                }
            }
        }
        catch (Exception ex) { ReportFailure(ex); }
        Changed?.Invoke();
    }

    private void ReportFailure(Exception ex)
    {
        lock (_gate)
        {
            if (ex is SocketException) StopNetwork();
            else Stop();
            _problem = ex is SocketException ? "该地址无法监听，请检查端口 41765 或选择其他网络。" : "联动未启动，请检查本机身份存储后重试。";
        }
        Diagnostics.Log($"站点联动启动失败: {ex.GetType().Name} (0x{ex.HResult:X8}, {ex.TargetSite?.Name})");
    }

    private void EnsureCertificate()
    {
        if (_certificate is null)
        {
            if (_state.Certificate.Length == 0)
            {
                using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
                var request = new CertificateRequest("CN=Liuguang Site Link", key, HashAlgorithmName.SHA256);
                request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
                request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, true));
                request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(
                    new OidCollection { new("1.3.6.1.5.5.7.3.1") }, true));
                using var certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-10), DateTimeOffset.UtcNow.AddYears(10));
                Save(_state with { Certificate = Convert.ToBase64String(certificate.Export(X509ContentType.Pfx)) });
            }
            _certificate = X509CertificateLoader.LoadPkcs12(Convert.FromBase64String(_state.Certificate), null,
                X509KeyStorageFlags.EphemeralKeySet | X509KeyStorageFlags.Exportable);
        }
    }

    private void Start(CastInterface network)
    {
        EnsureCertificate();
        _network = network;
        _lifetime = new CancellationTokenSource();
        _listener = new TcpListener(network.Address, LinkWire.Port) { ExclusiveAddressUse = true };
        _listener.Start(6);
        _ = AcceptAsync(_listener, network, _certificate!, _lifetime.Token);
        _ = AnnounceAsync(network, Fingerprint(), _lifetime.Token);
    }

    private void StartBluetooth()
    {
        if (_radio is not null && _radioProblem.Length == 0) return;
        StopBluetooth();
        EnsureCertificate();
        _radio = new CancellationTokenSource();
        var certificate = _certificate!;
        var token = _radio.Token;
        _ = Task.Run(() => MaintainBluetoothAsync(certificate, token));
    }

    private async Task MaintainBluetoothAsync(X509Certificate2 certificate, CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            BluetoothLink? listener = null;
            try
            {
                listener = new BluetoothLink();
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
                deadline.CancelAfter(TimeSpan.FromSeconds(12));
                await listener.OpenAsync(stream =>
                {
                    if (token.IsCancellationRequested || !_handshakes.Wait(0, CancellationToken.None))
                    {
                        stream.Dispose();
                        return;
                    }
                    _ = HandleAsync(stream, certificate, LinkMedium.Bluetooth, token);
                }, deadline.Token).ConfigureAwait(false);
                lock (_gate)
                {
                    token.ThrowIfCancellationRequested();
                    _bluetooth = listener;
                    _radioProblem = "";
                }
                Changed?.Invoke();
                await listener.WaitForPowerAsync(on: false, token).ConfigureAwait(false);
                throw new IOException("蓝牙已关闭");
            }
            catch (Exception ex)
            {
                lock (_gate)
                {
                    if (token.IsCancellationRequested) return;
                    _bluetooth = null;
                    if (_network == null && !_cableReady) _code = "";
                    if (_session is { Bluetooth: true } bluetoothSession)
                    {
                        bluetoothSession.Dispose();
                        _session = null;
                    }
                    _radioProblem = ex is NotSupportedException ? "未检测到经典蓝牙，请使用局域网或数据线" :
                        "蓝牙未就绪，请在系统中打开蓝牙，将自动重试";
                }
                Diagnostics.Log($"蓝牙服务暂不可用: {ex.GetType().Name} (0x{ex.HResult:X8})");
                Changed?.Invoke();
            }
            finally { listener?.Dispose(); }
            try
            {
                if (listener?.RadioOff == true) await listener.WaitForPowerAsync(on: true, token).ConfigureAwait(false);
                else await Task.Delay(TimeSpan.FromSeconds(30), token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { return; }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                Diagnostics.Log($"观察蓝牙状态失败: {ex.GetType().Name}");
                try { await Task.Delay(TimeSpan.FromSeconds(30), token).ConfigureAwait(false); }
                catch (OperationCanceledException) { return; }
            }
        }
    }

    private string Fingerprint() => _certificate!.GetCertHashString(HashAlgorithmName.SHA256).ToLowerInvariant();

    internal string NewPairing()
    {
        lock (_gate)
        {
            if ((_listener is null && _bluetooth is null && !_cableReady) || _state.Key.Length > 0) return "";
            _code = LinkWire.RandomKey();
            _expires = DateTimeOffset.UtcNow.AddMinutes(2);
            var routes = (_bluetooth != null ? "&bt=1" : "") + (_state.Usb && _cableReady ? "&cable=1" : "");
            return $"liuguang://site/v1?host={_network?.Address}&pin={Fingerprint()}&code={_code}&name={Uri.EscapeDataString(Environment.MachineName)}{routes}";
        }
    }

    internal bool PairingValid { get { lock (_gate) return _code.Length > 0 && _expires > DateTimeOffset.UtcNow; } }
    internal void CancelPairing() { lock (_gate) _code = ""; }

    internal void Forget()
    {
        lock (_gate)
        {
            var network = _network;
            Stop();
            Save(_state with { Key = "", Peer = "", Certificate = "", Scopes = LinkScope.None });
            _certificate?.Dispose();
            _certificate = null;
            if (_state.Enabled && _state.Bluetooth) StartBluetooth();
            if (_state.Enabled && _state.Usb) StartUsb();
            else if (_state.Enabled && network != null) Start(network);
        }
        Changed?.Invoke();
    }

    private async Task AnnounceAsync(CastInterface network, string fingerprint, CancellationToken token)
    {
        // A public discovery hint only. A changed address is never trusted without the pinned TLS key.
        if (network.PrefixLength is < 8 or > 30 || IPAddress.IsLoopback(network.Address)) return;
        var bytes = network.Address.GetAddressBytes();
        var local = BinaryPrimitives.ReadUInt32BigEndian(bytes);
        BinaryPrimitives.WriteUInt32BigEndian(bytes, local | (uint.MaxValue >> network.PrefixLength));
        var target = new IPEndPoint(new IPAddress(bytes), LinkWire.Port + 1);
        var data = Encoding.ASCII.GetBytes("LGC1:" + fingerprint[..16]);
        try
        {
            using var socket = new UdpClient(new IPEndPoint(network.Address, 0)) { EnableBroadcast = true };
            while (!token.IsCancellationRequested)
            {
                if (Paired && (!Connected || _session is { Bluetooth: true }))
                {
                    try { await socket.SendAsync(data, target, token).ConfigureAwait(false); }
                    catch (SocketException) { /* The saved address still works without broadcasts. */ }
                }
                await Task.Delay(TimeSpan.FromSeconds(5), token).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or SocketException or ObjectDisposedException) { }
    }

    private async Task AcceptAsync(TcpListener listener, CastInterface? network, X509Certificate2 certificate, CancellationToken token)
    {
        try
        {
            while (!token.IsCancellationRequested)
            {
                var client = await listener.AcceptTcpClientAsync(token).ConfigureAwait(false);
                var address=(client.Client.RemoteEndPoint as IPEndPoint)?.Address;
                var allowed=network==null ? IPAddress.Loopback.Equals(address) && CableReady : network.Contains(address);
                if (!allowed || !_handshakes.Wait(0, CancellationToken.None))
                {
                    client.Dispose();
                    continue;
                }
                Stream stream;
                try
                {
                    client.NoDelay = true;
                    stream = client.GetStream();
                }
                catch (Exception ex) when (ex is InvalidOperationException or SocketException)
                {
                    client.Dispose();
                    _handshakes.Release();
                    continue;
                }
                _ = HandleAsync(stream, certificate, network==null ? LinkMedium.Usb : LinkMedium.Lan, token);
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or SocketException or ObjectDisposedException)
        {
            if (!token.IsCancellationRequested)
            {
                lock (_gate)
                {
                    if (_listener==listener) ReportFailure(ex);
                    if (_cableListener==listener) { StopUsb(); _cableInfo="USB 监听已中断，请重试"; }
                }
                Changed?.Invoke();
            }
        }
    }

    // A replacement channel can authenticate while the previous sync is
    // unwinding. Keep the cursor and pending counters under a single owner.
    private async Task SynchronizeAsync(LinkSession session, LinkScope scopes, string binding)
    {
        var token = session.Lifetime;
        await _syncWorker.WaitAsync(token).ConfigureAwait(false);
        try
        {
            token.ThrowIfCancellationRequested();
            _sync.Bind(binding, scopes & session.RemoteScopes);
            await session.SynchronizeAsync(_sync, scopes, binding).ConfigureAwait(false);
        }
        finally { _syncWorker.Release(); }
    }

    private async Task HandleAsync(Stream transport, X509Certificate2 certificate, LinkMedium medium, CancellationToken token)
    {
        LinkSession? session = null;
        var held = true;
        try
        {
            using var stream = new LinkTlsStream(transport);
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            deadline.CancelAfter(TimeSpan.FromSeconds(medium==LinkMedium.Bluetooth ? 35 : 12));
            await stream.AuthenticateAsync(certificate, deadline.Token).ConfigureAwait(false);
            var challenge = LinkWire.RandomKey();
            await LinkWire.WriteAsync(stream, new { kind = "hello", version = 1, nonce = challenge }, deadline.Token).ConfigureAwait(false);
            var auth = await LinkWire.ReadAsync(stream, deadline.Token, 512 * 1024).ConfigureAwait(false);
            if (auth.String("kind") != "auth" || auth.GetProperty("version").GetInt32() != 1) return;
            session = new LinkSession(stream, token, medium);
            session.SetSites(auth);
            if (auth.TryGetProperty("scopes", out var value) && value.TryGetInt32(out var remote))
                session.RemoteScopes = (LinkScope)remote & LinkScope.All;
            LinkScope grant;
            lock (_gate)
            {
                token.ThrowIfCancellationRequested();
                var pairing = _state.Key.Length == 0;
                if (pairing && (_code.Length == 0 || _expires <= DateTimeOffset.UtcNow)) return;
                var secret = pairing ? _code : _state.Key;
                if (!LinkWire.Matches(LinkWire.Proof(secret, challenge), auth.String("proof"))) return;
                if (pairing)
                {
                    var key = auth.String("key");
                    if (!LinkWire.IsKey(key)) return;
                    var peer = new string(auth.String("name").Where(c => char.IsLetterOrDigit(c) || c is ' ' or '-' or '_').Take(40).ToArray()).Trim();
                    Save(_state with { Key = key, Peer = peer.Length > 0 ? peer : "Android" });
                    _code = "";
                }
                _session?.Dispose();
                _session = session;
                grant = _state.Scopes;
            }
            await LinkWire.WriteAsync(stream, new { kind = "ready", scopes = (int)(session.RemoteScopes & grant) }, deadline.Token).ConfigureAwait(false);
            session.Ready = true;
            _handshakes.Release();
            held = false;
            Changed?.Invoke();
            var worker = SynchronizeAsync(session, grant, certificate.GetCertHashString(HashAlgorithmName.SHA256));
            try { await session.RunAsync().ConfigureAwait(false); }
            finally
            {
                session.Dispose();
                try { await worker.ConfigureAwait(false); }
                catch (OperationCanceledException) { }
                catch (Exception ex) { Diagnostics.Log($"联动同步中止: {ex.GetType().Name}"); }
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            if (!token.IsCancellationRequested && ex is not EndOfStreamException)
                Diagnostics.Log($"站点联动会话结束: {ex.GetType().Name}");
        }
        finally
        {
            if (held) _handshakes.Release();
            var current = false;
            lock (_gate)
            {
                if (session != null && _session == session) { _session = null; current = true; }
            }
            session?.Dispose();
            if (current) Changed?.Invoke();
        }
    }

    internal LinkSession? CurrentSession => _session;

    internal bool Supports(SourceSite site, bool search = false) =>
        _session is { } session && session.Supports(LinkIdentity.Digest(site), search);

    internal bool CurrentSearch(SourceSite site, VodItem item) =>
        _session is { } session && ReferenceEquals(session.CatalogStamp,item.LinkedCatalogSession) &&
        session.Supports(LinkIdentity.Digest(site),search: true);

    internal async Task<CmsResponse> ReadAsync(SourceSite site, string operation, string value, int page,
        IReadOnlyDictionary<string, string>? filters, CancellationToken token)
    {
        var session = _session ?? throw LinkSession.Unavailable();
        var hash = LinkIdentity.Digest(site);
        var reply = await session.QueryAsync(hash, operation, value, page, filters, token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        if (_session != session || hash != LinkIdentity.Digest(site)) throw LinkSession.Unavailable();
        var result = LinkCatalog.Parse(reply, site, operation, value);
        if (operation == "search")
            foreach (var entry in result.List) entry.LinkedCatalogSession = session.CatalogStamp;
        token.ThrowIfCancellationRequested();
        if (_session != session) throw LinkSession.Unavailable();
        return result;
    }

    private void Stop()
    {
        StopUsb();
        StopBluetooth();
        StopNetwork();
    }

    private void StopBluetooth()
    {
        if (_radio == null) return;
        _code = "";
        _radio.Cancel();
        _radio.Dispose();
        _radio = null;
        _radioProblem = "";
        _bluetooth?.Dispose();
        _bluetooth = null;
        if (_session is { Bluetooth: true } session)
        {
            session.Dispose();
            _session = null;
        }
    }

    private void StopNetwork()
    {
        _code = "";
        _lifetime?.Cancel();
        _listener?.Stop();
        _listener = null;
        _network = null;
        if (_session is { Medium: LinkMedium.Lan } session)
        {
            session.Dispose();
            _session = null;
        }
        _lifetime?.Dispose();
        _lifetime = null;
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _disposed = true;
            NetworkChange.NetworkAddressChanged -= NetworkChanged;
            _database.LinkChanged -= SyncNow;
            Stop();
            _certificate?.Dispose();
        }
        // Let a pending, bounded reverse removal finish before process exit. No waits inside _gate.
        if (!_cableWorker.IsCompleted) _cableWorker.Wait(TimeSpan.FromMilliseconds(1500));
    }
}
