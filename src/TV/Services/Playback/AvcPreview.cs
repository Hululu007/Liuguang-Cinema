using System.Runtime.InteropServices;

namespace TV.Services.Playback;

// One synchronous, video-only Media Foundation transform per bounded TS preview.
// It receives complete Annex B access units, never URLs, audio or the main player.
// A missing media feature pack, codec mismatch or invalid timing falls back to VLC.
internal sealed partial class AvcPreview : IDisposable
{
    private const int StreamChange = unchecked((int)0xc00d6d61);
    private const int NeedInput = unchecked((int)0xc00d6d72);
    private ITransform? _decoder;
    private ISample? _output;
    private nint _samplePtr;
    private readonly HashSet<long> _pending = [];
    internal List<SeekThumbnail> Neighbors { get; } = [];
    private int _width, _height, _displayWidth, _displayHeight, _changes;
    private bool _bt709, _fullRange, _disposed;

    internal AvcPreview(int threads)
    {
        MFStartup(0x20070, 1); // MF_VERSION, MFSTARTUP_LITE
        try
        {
            _decoder = (ITransform)Activator.CreateInstance(Type.GetTypeFromCLSID(DecoderId, true)!)!;
            _decoder.GetAttributes(out var config);
            try
            {
                config.SetUINT32(Threads, Math.Clamp(threads, 1, 2));
                config.SetUINT32(MaxWidth, 1920);
                config.SetUINT32(MaxHeight, 1088);
            }
            finally { Marshal.ReleaseComObject(config); }

            MFCreateMediaType(out var input);
            try
            {
                var attributes = (IAttributes)input;
                attributes.SetGUID(Major, Video);
                attributes.SetGUID(Subtype, Avc);
                _decoder.SetInputType(0, input, 0);
            }
            finally { Marshal.ReleaseComObject(input); }
            ConfigureOutput();
            // MFT_MESSAGE_NOTIFY_BEGIN_STREAMING, MFT_MESSAGE_NOTIFY_START_OF_STREAM
            _decoder.ProcessMessage(0x10000000, 0);
            _decoder.ProcessMessage(0x10000003, 0);
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    private void ConfigureOutput()
    {
        ReleaseOutput();
        if (++_changes > 3) throw new InvalidDataException();
        for (var i = 0; i < 8; i++)
        {
            _decoder!.GetOutputAvailableType(0, i, out var type);
            try
            {
                var attributes = (IAttributes)type;
                attributes.GetGUID(Subtype, out var format);
                if (format != Nv12) continue;
                attributes.GetUINT64(Size, out var size);
                _width = (int)(size >> 32);
                _height = (int)size;
                if (_width is < 16 or > 1920 || _height is < 16 or > 1088 || ((_width | _height) & 1) != 0)
                    throw new InvalidDataException();
                _decoder.SetOutputType(0, type, 0);
                _decoder.GetOutputStreamInfo(0, out var info);
                ReadAperture(attributes);
                // The system software decoder uses a caller-provided sample.
                if ((info.Flags & 0x100) != 0 || info.Alignment > 1 || info.Size < _width * _height * 3 / 2 ||
                    info.Size > 4_194_304)
                    throw new InvalidDataException();
                _output = NewSample(info.Size, default);
                _samplePtr = Marshal.GetComInterfaceForObject<ISample, ISample>(_output);
                return;
            }
            finally { Marshal.ReleaseComObject(type); }
        }
        throw new InvalidDataException();
    }

    private static unsafe ISample NewSample(int length, ReadOnlySpan<byte> data)
    {
        MFCreateMemoryBuffer(length, out var buffer);
        try
        {
            if (!data.IsEmpty)
            {
                buffer.Lock(out var address, out var capacity, out _);
                try { data.CopyTo(new Span<byte>((void*)address, capacity)); }
                finally { buffer.Unlock(); }
                buffer.SetCurrentLength(data.Length);
            }
            MFCreateSample(out var sample);
            try
            {
                sample.AddBuffer(buffer);
                return sample;
            }
            catch
            {
                Marshal.ReleaseComObject(sample);
                throw;
            }
        }
        finally { Marshal.ReleaseComObject(buffer); }
    }

    internal SeekThumbnail? Feed(ReadOnlySpan<byte> data, long time, long target, long startMs, CancellationToken token)
    {
        if (data.Length != 0)
        {
            if (!_pending.Add(time) || _pending.Count > 64) throw new InvalidDataException();
            var sample = NewSample(data.Length, data);
            try
            {
                sample.SetSampleTime(time);
                _decoder!.ProcessInput(0, sample, 0);
            }
            finally { Marshal.ReleaseComObject(sample); }
        }
        else _decoder!.ProcessMessage(1, 0); // MFT_MESSAGE_COMMAND_DRAIN
        for (var i = 0; i < 64; i++)
        {
            token.ThrowIfCancellationRequested();
            var output = new OutputBuffer { Sample = _samplePtr };
            var hr = _decoder.ProcessOutput(0, 1, ref output, out _);
            if (output.Events != 0) Marshal.Release(output.Events);
            if (hr == NeedInput) return null;
            if (hr == StreamChange) { ConfigureOutput(); continue; }
            Marshal.ThrowExceptionForHR(hr);
            if (output.Sample != _samplePtr || (output.Status & 0x300) != 0) throw new InvalidDataException();
            _output!.GetSampleTime(out var decoded);
            // The transform may reorder B pictures. Only trust returned PTS values
            // that really occurred in this transport stream.
            if (!_pending.Remove(decoded)) throw new InvalidDataException();
            var timestamp = startMs + (decoded + 5000) / 10_000;
            _output.ConvertToContiguousBuffer(out var buffer);
            try
            {
                if (decoded >= target) return ReadFrame(buffer, timestamp);
                // Carry at most one verified picture per preceding second back
                // to the caller. No extra decoding or requests for neighbors.
                if (target - decoded <= 50_000_000 && Neighbors.Count < 5 &&
                    (Neighbors.Count == 0 || Neighbors[^1].TimestampMs / 1000 < timestamp / 1000))
                    Neighbors.Add(ReadFrame(buffer, timestamp));
                // Reusing a nonempty output sample causes E_FAIL on the next frame.
                buffer.SetCurrentLength(0);
                _output.DeleteAllItems();
            }
            finally { Marshal.ReleaseComObject(buffer); }
        }
        throw new InvalidDataException();
    }

    private SeekThumbnail ReadFrame(IBuffer buffer, long timestamp)
    {
        buffer.Lock(out var ptr, out var capacity, out var length);
        try
        {
            if (ptr == 0 || length != _width * _height * 3 / 2 || length > capacity)
                throw new InvalidDataException();
            return CopyPreview(ptr, length, timestamp);
        }
        finally { buffer.Unlock(); }
    }

    private void ReadAperture(IAttributes format)
    {
        _displayWidth = _width;
        _displayHeight = _height;
        if (format.GetUINT32(Stride, out var stride) >= 0 && stride != _width)
            throw new InvalidDataException();
        var size = Marshal.SizeOf<VideoArea>();
        if (format.GetBlob(GeometricAperture, out var area, size, out var used) >= 0 ||
            format.GetBlob(DisplayAperture, out area, size, out used) >= 0)
        {
            if (used != size || area.OffsetX != 0 || area.OffsetY != 0 || area.Width <= 0 || area.Height <= 0 ||
                area.Width > _width || area.Height > _height) throw new InvalidDataException();
            _displayWidth = area.Width;
            _displayHeight = area.Height;
        }
        _bt709 = format.GetUINT32(Matrix, out var matrix) >= 0 && matrix != 0 ? matrix == 1 : _height > 576;
        _fullRange = format.GetUINT32(Range, out var range) >= 0 && range == 1;
    }

    private unsafe SeekThumbnail CopyPreview(nint data, int length, long timestampMs)
    {
        const int width = SeekThumbnailService.ThumbnailWidth, height = SeekThumbnailService.ThumbnailHeight;
        var nv12 = new ReadOnlySpan<byte>((void*)data, length);
        var pixels = new byte[width * height * 4];
        var dst = 0;
        var yScale = _fullRange ? 256 : 298;
        var bias = _fullRange ? 0 : 16;
        var (rV, gU, gV, bU) = (_bt709, _fullRange) switch
        {
            (true, false) => (459, 55, 136, 541),
            (true, true) => (403, 48, 120, 475),
            (false, true) => (359, 88, 183, 454),
            _ => (409, 100, 208, 516)
        };
        for (int y = 0; y < height; ++y)
        {
            var row = (2 * y + 1) * _displayHeight / (2 * height);
            var uv = (_height + (row >> 1)) * _width;
            for (int x = 0; x < width; ++x)
            {
                var col = (2 * x + 1) * _displayWidth / (2 * width);
                var index = uv + (col & ~1);
                var luma = (nv12[row * _width + col] - bias) * yScale + 128;
                var u = nv12[index] - 128;
                var v = nv12[index + 1] - 128;
                pixels[dst++] = (byte)Math.Clamp((luma + bU * u) >> 8, 0, 255);
                pixels[dst++] = (byte)Math.Clamp((luma - gU * u - gV * v) >> 8, 0, 255);
                pixels[dst++] = (byte)Math.Clamp((luma + rV * v) >> 8, 0, 255);
                pixels[dst++] = 255;
            }
        }
        return new SeekThumbnail(width, height, pixels, timestampMs);
    }

    private void ReleaseOutput()
    {
        if (_samplePtr != 0) { Marshal.Release(_samplePtr); _samplePtr = 0; }
        if (_output != null) { Marshal.ReleaseComObject(_output); _output = null; }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        ReleaseOutput();
        if (_decoder is not null) Marshal.ReleaseComObject(_decoder);
        _decoder = null;
        var status = MFShutdown();
        if (status < 0) Diagnostics.Log($"预览解码器关闭失败: {status:x}");
    }
}
