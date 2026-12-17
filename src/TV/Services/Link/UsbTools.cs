using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using TV.Services.Persistence;

namespace TV.Services.Link;

/// <summary>User-selected SDK Platform-Tools. Never run a program from PATH, a repository or
/// a QR code. An existing local ADB server works without selecting any program at all.</summary>
internal static class UsbTools
{
    private sealed record Selection(string Program, string Fingerprint);
    private static readonly string Record = Path.Combine(AppPaths.Root,"site-usb.bin");
    internal static bool Configured => File.Exists(Record);

    private static string Digest(string path)
    {
        var file=new FileInfo(path);
        if (!file.Name.Equals("adb.exe",StringComparison.OrdinalIgnoreCase) ||
            !Path.IsPathFullyQualified(path) || !Path.IsPathRooted(path) || path.StartsWith('\\') ||
            new DriveInfo(Path.GetPathRoot(path)!).DriveType!=DriveType.Fixed)
            throw new InvalidDataException("请在本机选择官方平台工具目录中的 adb.exe");
        using var hash=IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        // Verify the executable together with its companion USB libraries before each start.
        foreach (var name in new[] { "adb.exe","AdbWinApi.dll","AdbWinUsbApi.dll" })
        {
            var part=new FileInfo(Path.Combine(file.DirectoryName!,name));
            if (!part.Exists || part.Length is <=0 or > 64*1024*1024 || part.LinkTarget is not null)
                throw new InvalidDataException("请选择完整解压的官方平台工具目录中的 adb.exe");
            using var input=part.OpenRead();
            hash.AppendData(SHA256.HashData(input));
        }
        return Convert.ToHexStringLower(hash.GetHashAndReset());
    }

    internal static void Remember(string path)
    {
        var selection=new Selection(path,Digest(path));
        var tmp=Record+".tmp";
        File.WriteAllText(tmp,SecretStore.Protect(JsonSerializer.Serialize(selection)));
        File.Move(tmp,Record,overwrite:true);
    }

    internal static void Forget() => File.Delete(Record);

    internal static async Task StartAsync(CancellationToken token)
    {
        var selection=JsonSerializer.Deserialize<Selection>(SecretStore.Unprotect(File.ReadAllText(Record)));
        if (selection==null || Digest(selection.Program)!=selection.Fingerprint)
            throw new InvalidDataException("平台工具已变化，请重新选择受信任的 adb.exe");
        var start=new ProcessStartInfo(selection.Program)
        {
            WorkingDirectory=Path.GetDirectoryName(selection.Program)!,
            UseShellExecute=false, CreateNoWindow=true, WindowStyle=ProcessWindowStyle.Hidden,
            ArgumentList={ "-L","tcp:localhost:5037","start-server" }
        };
        foreach (var variable in new[] { "ADB_SERVER_SOCKET","ANDROID_ADB_SERVER_ADDRESS","ANDROID_ADB_SERVER_PORT","ADB_TRACE" })
            start.Environment.Remove(variable);
        token.ThrowIfCancellationRequested();
        using var process=Process.Start(start) ?? throw new IOException("无法启动平台工具");
        await process.WaitForExitAsync(token).ConfigureAwait(false);
        if (process.ExitCode!=0) throw new IOException("请检查平台工具能否正常启动");
    }
}
