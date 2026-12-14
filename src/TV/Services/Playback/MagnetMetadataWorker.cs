using System.Buffers.Binary;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using MonoTorrent;
using MonoTorrent.Client;

namespace TV.Services.Playback;

internal static class MagnetMetadataWorker
{
    internal const string Argument = "--torrent-metadata";
    private const int MaxMetadataBytes = 4 * 1024 * 1024;

    // Never give untrusted BEP 9 metadata to the GUI process before the torrent engine
    // has checked the info hash. Bound the worker's lifetime and its committed memory.
    internal static async Task<Torrent> ReadAsync(string address, string directory, CancellationToken token)
    {
        using var job = WorkerJob.CreateLimitedJob();
        var exePath = Environment.ProcessPath;
        // Hosts such as `dotnet exec` (regression harness) must not receive the worker argument.
        if (string.IsNullOrWhiteSpace(exePath) || !File.Exists(exePath) ||
            !string.Equals(Path.GetFileName(exePath), "TV.exe", StringComparison.OrdinalIgnoreCase))
            exePath = Path.Combine(AppContext.BaseDirectory, "TV.exe");
        var start = new ProcessStartInfo(exePath)
        {
            WorkingDirectory = directory,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        start.ArgumentList.Add(Argument);
        using var process = Process.Start(start) ?? throw new IOException("无法启动磁力元数据进程。");
        if (!WorkerJob.AssignProcessToJobObject(job, process.SafeHandle))
        {
            var error = Marshal.GetLastPInvokeError();
            if (!process.HasExited) process.Kill();
            throw new Win32Exception(error, "无法限制磁力元数据进程资源。");
        }
        var stderr = process.StandardError.BaseStream.CopyToAsync(Stream.Null, token);
        try
        {
            await process.StandardInput.WriteLineAsync(address.AsMemory(), token).ConfigureAwait(false);
            await process.StandardInput.FlushAsync(token).ConfigureAwait(false);
            process.StandardInput.Close();

            var output = process.StandardOutput.BaseStream;
            var length = new byte[sizeof(int)];
            await output.ReadExactlyAsync(length, token).ConfigureAwait(false);
            var count = BinaryPrimitives.ReadInt32LittleEndian(length);
            if (count is <= 0 or > MaxMetadataBytes) throw new InvalidDataException("磁力元数据大小超出限制。");
            var data = new byte[count];
            await output.ReadExactlyAsync(data, token).ConfigureAwait(false);
            await process.WaitForExitAsync(token).ConfigureAwait(false);
            if (process.ExitCode != 0 || !Torrent.TryLoad(data, out var torrent))
                throw new InvalidDataException("磁力元数据未通过验证。");
            return torrent;
        }
        catch (EndOfStreamException ex)
        {
            throw new IOException("没有收到有效的磁力元数据，请检查资源的可用节点。", ex);
        }
        finally
        {
            job.Dispose();
            try { await stderr.ConfigureAwait(false); }
            catch (Exception ex) when (ex is IOException or OperationCanceledException) { }
        }
    }

    internal static async Task<int> RunAsync()
    {
        try
        {
            var address = await Console.In.ReadLineAsync().ConfigureAwait(false);
            if (!MagnetPlayback.TryParse(address, out var magnet)) return 2;
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(40));
            magnet = await MagnetPlayback.ResolveUdpTrackersAsync(magnet, deadline.Token).ConfigureAwait(false);
            using var engine = new ClientEngine(MagnetPlayback.Settings(Environment.CurrentDirectory), MagnetPlayback.CreateFactories());
            var data = await engine.DownloadMetadataAsync(magnet, deadline.Token).ConfigureAwait(false);
            if (data.Length is <= 0 or > MaxMetadataBytes) return 3;
            var length = new byte[sizeof(int)];
            BinaryPrimitives.WriteInt32LittleEndian(length, data.Length);
            await using var output = Console.OpenStandardOutput();
            await output.WriteAsync(length, deadline.Token).ConfigureAwait(false);
            await output.WriteAsync(data, deadline.Token).ConfigureAwait(false);
            return 0;
        }
        catch (Exception)
        {
            return 1;
        }
    }
}
