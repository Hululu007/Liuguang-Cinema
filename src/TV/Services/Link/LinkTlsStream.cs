using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Org.BouncyCastle.Security;
using Org.BouncyCastle.Tls;
using Org.BouncyCastle.Tls.Crypto;
using Org.BouncyCastle.Tls.Crypto.Impl.BC;
using HashAlgorithm = Org.BouncyCastle.Tls.HashAlgorithm;

namespace TV.Services.Link;

/// <summary>
/// TLS with a DPAPI-protected identity and an in-memory private key. No key container, certificate
/// store or machine permission is required. TLS records are serialized, socket reads stay cancellable.
/// </summary>
internal sealed class LinkTlsStream(Stream network) : Stream
{
    private sealed class Server(BcTlsCrypto crypto, X509Certificate2 identity) : DefaultTlsServer(crypto)
    {
        protected override ProtocolVersion[] GetSupportedVersions() => [ProtocolVersion.TLSv13, ProtocolVersion.TLSv12];

        protected override int[] GetSupportedCipherSuites() =>
        [
            CipherSuite.TLS_AES_128_GCM_SHA256,
            CipherSuite.TLS_AES_256_GCM_SHA384,
            CipherSuite.TLS_ECDHE_ECDSA_WITH_AES_128_GCM_SHA256,
            CipherSuite.TLS_ECDHE_ECDSA_WITH_AES_256_GCM_SHA384
        ];

        public override TlsCredentials GetCredentials()
        {
            var leaf = crypto.CreateCertificate(identity.RawData);
            var chain = TlsUtilities.IsTlsV13(m_context)
                ? new Certificate([], [new CertificateEntry(leaf, null)]) : new Certificate([leaf]);
            using var privateKey = identity.GetECDsaPrivateKey() ?? throw new CryptographicException();
            var key = privateKey.ExportPkcs8PrivateKey();
            try
            {
                return new BcDefaultTlsCredentialedSigner(new TlsCryptoParameters(m_context), crypto,
                    PrivateKeyFactory.CreateKey(key), chain, SignatureAndHashAlgorithm.GetInstance(HashAlgorithm.sha256, SignatureAlgorithm.ecdsa));
            }
            finally { CryptographicOperations.ZeroMemory(key); }
        }
    }

    private readonly TlsServerProtocol _tls = new();
    private readonly SemaphoreSlim _protocol = new(1);
    private readonly byte[] _input = new byte[16 * 1024];
    private readonly byte[] _output = new byte[16 * 1024];

    internal async Task AuthenticateAsync(X509Certificate2 certificate, CancellationToken token)
    {
        _tls.Accept(new Server(new BcTlsCrypto(), certificate));
        while (!_tls.IsConnected)
        {
            if (_tls.IsClosed || !await ReceiveAsync(token).ConfigureAwait(false))
                throw new EndOfStreamException();
        }
    }

    private async Task DrainAsync(CancellationToken token)
    {
        while (_tls.GetAvailableOutputBytes() > 0)
        {
            var size = _tls.ReadOutput(_output, 0, _output.Length);
            await network.WriteAsync(_output.AsMemory(0, size), token).ConfigureAwait(false);
        }
    }

    private async Task<bool> ReceiveAsync(CancellationToken token)
    {
        var count = await network.ReadAsync(_input, token).ConfigureAwait(false);
        if (count == 0) return false;
        await _protocol.WaitAsync(token).ConfigureAwait(false);
        try
        {
            _tls.OfferInput(_input, 0, count);
            await DrainAsync(token).ConfigureAwait(false);
            return true;
        }
        finally { _protocol.Release(); }
    }

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        if (buffer.IsEmpty) return 0;
        while (true)
        {
            await _protocol.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                var available = _tls.GetAvailableInputBytes();
                if (available > 0)
                {
                    var count = _tls.ReadInput(_input, 0, Math.Min(buffer.Length, _input.Length));
                    _input.AsMemory(0, count).CopyTo(buffer);
                    return count;
                }
                if (_tls.IsClosed) return 0;
            }
            finally { _protocol.Release(); }
            if (!await ReceiveAsync(cancellationToken).ConfigureAwait(false)) return 0;
        }
    }

    public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
    {
        await _protocol.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            _tls.WriteApplicationData(buffer.Span);
            await DrainAsync(cancellationToken).ConfigureAwait(false);
        }
        finally { _protocol.Release(); }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) network.Dispose();
        base.Dispose(disposing);
    }

    public override bool CanRead => true;
    public override bool CanWrite => true;
    public override bool CanSeek => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override void Flush() => network.Flush();
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
}
