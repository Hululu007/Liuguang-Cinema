[CmdletBinding()]
param(
    [ValidateSet("Release", "Debug")]
    [string]$Configuration = "Release",
    [switch]$MavenOffline,
    [switch]$NoRestore,
    [switch]$SkipPortableZip,
    [switch]$ForceFullUpdate,
    [switch]$KeepPublish,
    [string]$IncrementalBaseZip,
    [string]$IncrementalBaseDir,
    [string]$IncrementalBaseVersion,
    [string]$ReleaseDirectory,
    [string]$CertThumbprint = $env:TV_SIGN_THUMBPRINT,
    [string]$PfxPath = $env:TV_SIGN_PFX,
    [string]$SignToolPath = $env:TV_SIGNTOOL_PATH,
    [string]$TimestampUrl = "https://timestamp.digicert.com"
)

$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $PSScriptRoot
$artifacts = Join-Path $root 'artifacts'
$defaultRelease = Join-Path $artifacts 'installers'
$release = if ($ReleaseDirectory) {
    $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($ReleaseDirectory)
} else { $defaultRelease }
$release = [IO.Path]::GetFullPath($release).TrimEnd('\')
$artifactsRoot = [IO.Path]::GetFullPath($artifacts).TrimEnd('\') + '\'
if (-not ($release + '\').StartsWith($artifactsRoot, [StringComparison]::OrdinalIgnoreCase)) {
    throw "ReleaseDirectory must be a child of $artifacts; refusing to write or clean an arbitrary output directory."
}
$candidate = [IO.DirectoryInfo]::new($release)
while ($candidate -and ($candidate.FullName.TrimEnd('\') + '\').StartsWith($artifactsRoot, [StringComparison]::OrdinalIgnoreCase)) {
    if ($candidate.Exists -and ($candidate.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
        throw "ReleaseDirectory must not cross a reparse point: $($candidate.FullName)"
    }
    $candidate = $candidate.Parent
}
$release = (New-Item -ItemType Directory -Force -Path $release).FullName
if (-not ('TV.InstallerBuild.InstallerOutputIntegrity' -as [type])) {
    Add-Type -Path (Join-Path $root 'installer/InstallerOutputIntegrity.cs')
}

function Assert-ReleaseIntegrity([string]$Path) {
    if ([TV.InstallerBuild.InstallerOutputIntegrity]::IsBelowMedium($Path)) {
        throw "Windows 低完整性标记会限制安装。请在普通 Windows 会话中使用 -ReleaseDirectory 发布。当前路径为 $Path"
    }
}

function Resolve-SignTool([string]$ExplicitPath) {
    if ($ExplicitPath -and (Test-Path -LiteralPath $ExplicitPath)) { return (Resolve-Path -LiteralPath $ExplicitPath).Path }
    $cmd = Get-Command signtool.exe -ErrorAction SilentlyContinue
    if ($cmd) { return $cmd.Source }
    $kits = "${env:ProgramFiles(x86)}\Windows Kits\10\bin"
    if (Test-Path -LiteralPath $kits) {
        $found = Get-ChildItem -LiteralPath $kits -Recurse -Filter signtool.exe -ErrorAction SilentlyContinue |
            Where-Object { $_.FullName -match '\\x64\\signtool\.exe$' } |
            Sort-Object FullName -Descending | Select-Object -First 1
        if ($found) { return $found.FullName }
    }
    return $null
}

# Structural non-regression guard: installer must keep instant-launch configuration
$issPath = Join-Path $root "installer/TV.iss"
$issRaw = Get-Content -LiteralPath $issPath -Raw
if ($issRaw -notmatch '(?m)^InternalCompressLevel=none\s*$' -or $issRaw -notmatch '(?m)^SolidCompression=no\s*$') {
    throw "Installer fast-launch guard failed: installer/TV.iss must define InternalCompressLevel=none and SolidCompression=no."
}

Assert-ReleaseIntegrity $release
$dotnet = Join-Path $root ".dotnet/dotnet.exe"
if (-not (Test-Path $dotnet)) { $dotnet = (Get-Command dotnet -ErrorAction Stop).Source }
$publishId = [Guid]::NewGuid().ToString('N').Substring(0, 8)
$publish = Join-Path $root "artifacts/publish-$publishId"
$version = ([xml](Get-Content (Join-Path $root 'Directory.Build.props') -Raw)).Project.PropertyGroup.Version
if ($version -notmatch '^\d+\.\d+\.\d+$') { throw "Invalid application version: $version" }
$installerName = "TV-Setup-$version-x64"
$installer = Join-Path $release "$installerName.exe"
$portableName = "TV-$version-win-x64-portable"
$portableZip = Join-Path $release "$portableName.zip"
New-Item -ItemType Directory -Force -Path $publish | Out-Null
if (-not $env:ProgramFiles) { $env:ProgramFiles = "C:\Program Files" }
if (-not ${env:ProgramFiles(x86)}) { ${env:ProgramFiles(x86)} = "C:\Program Files (x86)" }
if (-not $env:ProgramData) { $env:ProgramData = "C:\ProgramData" }
if (-not $env:LOCALAPPDATA -or -not (Test-Path $env:LOCALAPPDATA)) {
    $env:LOCALAPPDATA = [Environment]::GetFolderPath("LocalApplicationData")
}

# Prefer Microsoft Build of OpenJDK (binaries are Microsoft-signed, improving Windows Smart App Control compatibility)
$jdkCandidates = @()
if ($env:JAVA_HOME -and (Test-Path -LiteralPath $env:JAVA_HOME)) {
    $jdkCandidates += Get-Item -LiteralPath $env:JAVA_HOME
}
if (Test-Path "$env:ProgramFiles\Microsoft") {
    $jdkCandidates += Get-ChildItem "$env:ProgramFiles\Microsoft\jdk-17*" -Directory -ErrorAction SilentlyContinue
}
if ($env:USERPROFILE) {
    $jdk17 = Join-Path $env:USERPROFILE ".jdks/jdk-17"
    if (Test-Path $jdk17) { $jdkCandidates += Get-Item $jdk17 }
}
if (Test-Path "$env:ProgramFiles\Microsoft") {
    $jdkCandidates += Get-ChildItem "$env:ProgramFiles\Microsoft\jdk-*" -Directory -ErrorAction SilentlyContinue
}
$javaHome = $jdkCandidates |
    Where-Object { Test-Path (Join-Path $_.FullName "bin/jlink.exe") } |
    Select-Object -First 1
if (-not $javaHome) { throw "A JDK with jlink is required to build the Java engine and runtime." }
$env:JAVA_HOME = $javaHome.FullName
$env:Path = "$env:JAVA_HOME\bin;$env:Path"
$mvn = (Get-Command mvn -ErrorAction Stop).Source
$mavenArgs = @('-q', '-DskipTests', '-f', (Join-Path $root "engine/catvod/pom.xml"), 'package')
if ($MavenOffline) { $mavenArgs = @('-o') + $mavenArgs }
& $mvn @mavenArgs
if ($LASTEXITCODE -ne 0) { throw "Maven build failed with exit code $LASTEXITCODE" }

$restoreOptions = @()
if ($NoRestore) { $restoreOptions += '--no-restore' }
& $dotnet build (Join-Path $root "src/TV/TV.csproj") --configuration $Configuration @restoreOptions
if ($LASTEXITCODE -ne 0) { throw "Current build failed with exit code $LASTEXITCODE" }

& $dotnet publish (Join-Path $root "src/TV/TV.csproj") `
    --configuration $Configuration --runtime win-x64 --self-contained true --output $publish @restoreOptions `
    -p:WindowsPackageType=None -p:WindowsAppSDKSelfContained=true -p:PublishSingleFile=false -p:PublishTrimmed=false
if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed with exit code $LASTEXITCODE" }
$currentOutput = Join-Path $root "src/TV/bin/$Configuration/net10.0-windows10.0.19041.0/win-x64"
Get-ChildItem $currentOutput -Recurse -File | Where-Object { $_.Extension -in @(".xbf", ".pri") } | ForEach-Object {
    $relative = $_.FullName.Substring($currentOutput.Length + 1)
    $target = Join-Path $publish $relative
    New-Item -ItemType Directory -Force -Path (Split-Path $target -Parent) | Out-Null
    Copy-Item $_.FullName $target -Force
}

$runtime = Join-Path $publish "runtime"
New-Item -ItemType Directory -Force -Path $runtime | Out-Null
$jar = Join-Path $root "engine/catvod/target/catvod-engine-1.0.0.jar"
if (-not (Test-Path $jar)) { throw "CatVod JAR is missing: $jar" }
Copy-Item $jar (Join-Path $runtime "catvod-engine.jar") -Force

$prerequisites = (New-Item -ItemType Directory -Path (Join-Path $artifacts 'prerequisites') -Force).FullName
function Get-RuntimePrerequisite([string]$Name, [uri]$Source) {
    $destination = Join-Path $prerequisites $Name
    if (-not (Test-Path -LiteralPath $destination -PathType Leaf)) {
        $temporary = "$destination.$publishId.partial"
        try {
            Invoke-WebRequest -Uri $Source -OutFile $temporary -TimeoutSec 120
            Move-Item -LiteralPath $temporary -Destination $destination
        } finally {
            if (Test-Path -LiteralPath $temporary) { Remove-Item -LiteralPath $temporary -Force }
        }
    }
    return $destination
}

$pythonZip = Get-RuntimePrerequisite 'python-3.14.10-embed-amd64.zip' 'https://www.python.org/ftp/python/3.14.10/python-3.14.10-embed-amd64.zip'
$pythonDigest = '90905e64a840557d8c1bc4f5b74db3d7ee85e3ffb217611cac1c7813acea4159'
if ((Get-FileHash -LiteralPath $pythonZip -Algorithm SHA256).Hash -ne $pythonDigest) {
    throw "The Python.org archive failed SHA-256 verification: $pythonZip"
}
[IO.Compression.ZipFile]::ExtractToDirectory($pythonZip, (Join-Path $runtime 'python'))

$webViewBootstrapper = Get-RuntimePrerequisite 'MicrosoftEdgeWebView2Setup.exe' 'https://go.microsoft.com/fwlink/p/?LinkId=2124703'
$webViewSignature = Get-AuthenticodeSignature -LiteralPath $webViewBootstrapper
if ($webViewSignature.Status -ne 'Valid' -or $webViewSignature.SignerCertificate.Subject -notmatch '(?:^|,\s*)O=Microsoft Corporation(?:,|$)') {
    throw "The WebView2 bootstrapper does not have a valid Microsoft signature: $webViewBootstrapper"
}
Copy-Item -LiteralPath $webViewBootstrapper -Destination (Join-Path $runtime 'MicrosoftEdgeWebView2Setup.exe') -Force

$javaOutput = Join-Path $runtime "java"
$modules = "java.base,java.datatransfer,java.xml,java.prefs,java.desktop,java.logging,java.security.sasl,java.naming,java.net.http,java.scripting,java.transaction.xa,java.sql,jdk.charsets,jdk.crypto.ec,jdk.crypto.mscapi,jdk.httpserver,jdk.localedata,jdk.unsupported,jdk.zipfs"
& "$env:JAVA_HOME\bin\jlink.exe" --add-modules $modules --compress=2 --no-header-files --no-man-pages --strip-debug --output $javaOutput
if ($LASTEXITCODE -ne 0) { throw "jlink failed with exit code $LASTEXITCODE" }

# Remove unused JDK CLI utilities that are never invoked by the app
foreach ($unusedTool in "jrunscript.exe", "keytool.exe") {
    $toolPath = Join-Path $javaOutput "bin\$unusedTool"
    if (Test-Path -LiteralPath $toolPath) { Remove-Item -LiteralPath $toolPath -Force }
}

# Restore original Microsoft-signed binaries from JAVA_HOME\bin onto jlink output
# (jlink extracts unsigned PE files from .jmod archives, which triggers Windows Smart App Control!)
$javaBinSrc = Join-Path $env:JAVA_HOME "bin"
$javaBinDst = Join-Path $javaOutput "bin"
$restoredSignedJava = 0
Get-ChildItem -LiteralPath $javaBinDst -Recurse -File -Include *.exe,*.dll | ForEach-Object {
    $rel = $_.FullName.Substring($javaBinDst.Length + 1)
    $srcFile = Join-Path $javaBinSrc $rel
    if (Test-Path -LiteralPath $srcFile) {
        $sig = Get-AuthenticodeSignature -LiteralPath $srcFile
        if ($sig.Status -eq 'Valid' -and $sig.SignerCertificate.Subject -match '(?:^|,\s*)O=Microsoft Corporation(?:,|$)') {
            Copy-Item -LiteralPath $srcFile -Destination $_.FullName -Force
            $restoredSignedJava++
        } elseif ($sig.Status -eq 'Valid') {
            throw "Java runtime binary has an unexpected Authenticode signer: $srcFile ($($sig.SignerCertificate.Subject))"
        }
    }
}
Write-Host "Restored $restoredSignedJava Authenticode-signed Java runtime binaries from $($env:JAVA_HOME)" -ForegroundColor Cyan

# App-local Visual C++ x64 Runtime DLLs (Microsoft-signed, ~1.5 MB total):
# Replaces the 24.45 MB nested vc_redist.x64.exe — enables instant installer launch, zero UAC prompt,
# and universal compatibility on clean Windows 10/11 PCs.
$crtDlls = @("vcruntime140.dll", "vcruntime140_1.dll", "msvcp140.dll", "msvcp140_1.dll", "msvcp140_2.dll", "concrt140.dll")
$system32 = Join-Path $env:SystemRoot "System32"
$copiedCrt = 0
foreach ($crt in $crtDlls) {
    $src = Join-Path $system32 $crt
    if (-not (Test-Path -LiteralPath $src)) {
        throw "Required Microsoft VC++ Runtime DLL missing on build host: $src"
    }
    $sig = Get-AuthenticodeSignature -LiteralPath $src
    if ($sig.Status -ne 'Valid' -or $sig.SignerCertificate.Subject -notmatch '(?:^|,\s*)O=Microsoft Corporation(?:,|$)') {
        throw "VC++ Runtime DLL failed Microsoft Authenticode verification: $src ($($sig.Status); $($sig.SignerCertificate.Subject))"
    }
    Copy-Item -LiteralPath $src -Destination (Join-Path $publish $crt) -Force
    $copiedCrt++
}
Write-Host "Bundled $copiedCrt Microsoft-signed app-local VC++ CRT DLLs." -ForegroundColor Cyan

$publishPath = (Resolve-Path -LiteralPath $publish).Path.TrimEnd('\') + '\'
function Remove-PublishDirectory([string]$path) {
    if (-not (Test-Path -LiteralPath $path)) { return }
    $item = Get-Item -LiteralPath $path
    if (-not $item.FullName.StartsWith($publishPath, [StringComparison]::OrdinalIgnoreCase) -or
        ($item.Attributes -band [IO.FileAttributes]::ReparsePoint)) { throw "Invalid publish cleanup path: $path" }
    Remove-Item -LiteralPath $item.FullName -Recurse -Force
}

$prunePatterns = @(
    "DirectML.dll", "onnxruntime*.dll", "Microsoft.ML.OnnxRuntime.dll", "Microsoft.Windows.AI*",
    "Microsoft.Windows.Vision*", "Microsoft.Windows.Internal.Vision*", "Microsoft.Windows.Workloads*",
    "Microsoft.Windows.Private.Workloads*", "Microsoft.Windows.SemanticSearch*", "Microsoft.Graphics.Imaging*",
    "Microsoft.Windows.Media.Capture*", "Microsoft.Windows.Widgets*", "Microsoft.Windows.AppNotifications*",
    "Microsoft.Windows.PushNotifications*", "Microsoft.Security.Authentication.OAuth*",
    "PushNotificationsLongRunningTask.ProxyStub.dll", "createdump.exe", "mscordbi.dll", "mscordaccore*",
    "Microsoft.DiaSymReader.Native.amd64.dll",
    # Unused ANGLE OpenGL ES native libs (app uses CPU SkiaSharp only)
    "libGLESv2.dll", "libEGL.dll"
)
Get-ChildItem $publish -Recurse -File -Filter "*.pdb" -ErrorAction SilentlyContinue | Remove-Item -Force
foreach ($pattern in $prunePatterns) {
    Get-ChildItem $publish -File -Filter $pattern -ErrorAction SilentlyContinue | Remove-Item -Force
}
Get-ChildItem $publish -Directory | Where-Object { $_.Name -match "^[a-z]{2,3}(-[A-Za-z]{2,8}){1,2}$" -and $_.Name -notin @("zh-CN", "en-us") } |
    ForEach-Object { Remove-PublishDirectory $_.FullName }
$npu = Join-Path $publish "NpuDetect"
Remove-PublishDirectory $npu

$vlc = Join-Path $publish "libvlc/win-x64"
foreach ($architecture in "win-x86", "win-arm64") {
    $path = Join-Path $publish "libvlc/$architecture"
    Remove-PublishDirectory $path
}
foreach ($name in "services_discovery", "lua", "visualization", "logger", "meta_engine", "stream_extractor", "video_splitter") {
    $path = Join-Path $vlc "plugins/$name"
    Remove-PublishDirectory $path
}
# Prune unused disc/capture/broadcast/encoder LibVLC plugins while retaining 100% of HTTP/HLS/DASH/RTSP/file playback,
# GPU hardware decoding (d3d11va/dxva2/qsv), AV1 (dav1d), all subtitle renderers, and AI audio extraction plugins.
$pruneVlcAccess = @(
    "libaccess_srt_plugin.dll", "librist_plugin.dll", "libdcp_plugin.dll",
    "liblibbluray_plugin.dll", "libbluray-j2se-*.jar", "libsftp_plugin.dll",
    "libcdda_plugin.dll", "libdtv_plugin.dll", "libvcd_plugin.dll", "libvdr_plugin.dll",
    "libnfs_plugin.dll", "libdvdnav_plugin.dll", "libdvdread_plugin.dll",
    "libdshow_plugin.dll", "libvnc_plugin.dll", "libsatip_plugin.dll", "libscreen_plugin.dll"
)
foreach ($pattern in $pruneVlcAccess) {
    Get-ChildItem (Join-Path $vlc "plugins/access") -File -Filter $pattern -ErrorAction SilentlyContinue | Remove-Item -Force
}
$pruneVlcCodec = @(
    "libx264_plugin.dll", "libx26410b_plugin.dll", "libx265_plugin.dll",
    "libaom_plugin.dll", "libzvbi_plugin.dll", "libfluidsynth_plugin.dll",
    "libtwolame_plugin.dll", "libschroedinger_plugin.dll", "libtheora_plugin.dll"
)
foreach ($pattern in $pruneVlcCodec) {
    Get-ChildItem (Join-Path $vlc "plugins/codec") -File -Filter $pattern -ErrorAction SilentlyContinue | Remove-Item -Force
}
# Keep only the 6 minimal LibVLC plugins (~380 KB) required for fast headless AI subtitle audio extraction
$keepVlcPlugins = @{
    "stream_out"    = @("libstream_out_transcode_plugin.dll", "libstream_out_standard_plugin.dll")
    "mux"           = @("libmux_ogg_plugin.dll", "libmux_wav_plugin.dll", "libmux_dummy_plugin.dll")
    "access_output" = @("libaccess_output_file_plugin.dll")
}
foreach ($folder in $keepVlcPlugins.Keys) {
    $dir = Join-Path $vlc "plugins/$folder"
    if (Test-Path -LiteralPath $dir) {
        Get-ChildItem -LiteralPath $dir -File | Where-Object { $_.Name -notin $keepVlcPlugins[$folder] } | Remove-Item -Force
    }
}
$lua = Join-Path $vlc "lua"
Remove-PublishDirectory $lua
Get-ChildItem $vlc -File -Filter "*.lib" -ErrorAction SilentlyContinue | Remove-Item -Force
foreach ($native in "libvlc.dll", "libvlccore.dll", "plugins", "TV.exe", "vcruntime140.dll", "msvcp140.dll", "runtime/catvod-engine.jar", "runtime/java/bin/java.exe", "runtime/python/python.exe", "runtime/python/LICENSE.txt", "runtime/MicrosoftEdgeWebView2Setup.exe") {
    if ($native -in @("TV.exe", "vcruntime140.dll", "msvcp140.dll")) { $path = Join-Path $publish $native }
    elseif ($native.StartsWith("runtime/")) { $path = Join-Path $publish $native }
    else { $path = Join-Path $vlc $native }
    if (-not (Test-Path $path)) { throw "Publish asset is missing: $path" }
}

# Index exactly the modules that will ship, after pruning and before hashing.
& pwsh -NoProfile -NonInteractive -File (Join-Path $PSScriptRoot 'New-LibVlcPluginCache.ps1') -AppDirectory $publish
if ($LASTEXITCODE -ne 0) { throw 'LibVLC plugin indexing failed.' }
& (Join-Path $PSScriptRoot 'Test-PublishedAssets.ps1') -AppDirectory $publish -RequireVlcCache

$builtXbf = Join-Path $currentOutput "Views/VodPage.xbf"
$publishedXbf = Join-Path $publish "Views/VodPage.xbf"
if (-not (Test-Path $builtXbf)) { throw "Current XAML output is missing: $builtXbf" }
if (-not (Test-Path $publishedXbf)) { throw "Published XAML output is missing: $publishedXbf" }
if ((Get-FileHash $builtXbf).Hash -ne (Get-FileHash $publishedXbf).Hash) { throw "Published XAML is stale; clean rebuild required." }
$builtPri = Join-Path $currentOutput "TV.pri"
$publishedPri = Join-Path $publish "TV.pri"
if ((Get-FileHash $builtPri).Hash -ne (Get-FileHash $publishedPri).Hash) { throw "Published resource index is stale; clean rebuild required." }
$sourceIco = Join-Path $root "src/TV/Assets/App.ico"
$publishedIco = Join-Path $publish "Assets/App.ico"
if (-not (Test-Path -LiteralPath $publishedIco)) {
    New-Item -ItemType Directory -Force -Path (Split-Path $publishedIco -Parent) | Out-Null
    Copy-Item -LiteralPath $sourceIco -Destination $publishedIco -Force
}
if ((Get-FileHash -LiteralPath $sourceIco).Hash -ne (Get-FileHash -LiteralPath $publishedIco).Hash) { throw "Published Assets/App.ico is stale; clean rebuild required." }

# Optional Dual-Layer Authenticode Signing (signs all unsigned inner EXEs/DLLs + Inno uninstaller + final Setup EXE).
# PFX passwords stay inside this PowerShell process; signtool and ISCC receive only a certificate thumbprint.
$importedCertPath = $null
$securePfxPassword = $null
try {
    $shouldSign = -not [string]::IsNullOrWhiteSpace($CertThumbprint) -or -not [string]::IsNullOrWhiteSpace($PfxPath)
    $resolvedSignTool = $null
    $isccSignArgs = @()
    if ($shouldSign) {
        $resolvedSignTool = Resolve-SignTool $SignToolPath
        if (-not $resolvedSignTool) { throw "Code signing requested, but signtool.exe was not found. Install Windows SDK Signing Tools or pass -SignToolPath." }
        $effectiveThumbprint = $CertThumbprint
        if ([string]::IsNullOrWhiteSpace($effectiveThumbprint)) {
            if (-not (Test-Path -LiteralPath $PfxPath -PathType Leaf)) { throw "Signing PFX file not found: $PfxPath" }
            $resolvedPfx = (Resolve-Path -LiteralPath $PfxPath).Path
            $publicCertificate = [Security.Cryptography.X509Certificates.X509Certificate2]::new($resolvedPfx)
            try { $effectiveThumbprint = $publicCertificate.Thumbprint } finally { $publicCertificate.Dispose() }
            $candidateCertPath = "Cert:\CurrentUser\My\$effectiveThumbprint"
            if (Test-Path -LiteralPath $candidateCertPath) {
                throw "Certificate $effectiveThumbprint already exists in CurrentUser\My; use -CertThumbprint instead of replacing an existing certificate."
            }
            $importedCertPath = $candidateCertPath
            $importArgs = @{ FilePath = $resolvedPfx; CertStoreLocation = 'Cert:\CurrentUser\My' }
            if (-not [string]::IsNullOrWhiteSpace($env:TV_SIGN_PASSWORD)) {
                $securePfxPassword = ConvertTo-SecureString $env:TV_SIGN_PASSWORD -AsPlainText -Force
                $importArgs.Password = $securePfxPassword
            }
            [void](Import-PfxCertificate @importArgs)
        }
        if ($effectiveThumbprint -notmatch '^[0-9A-Fa-f]{40,64}$') { throw 'A valid signing certificate thumbprint is required.' }
        $baseSignArgs = @('sign', '/fd', 'SHA256', '/tr', $TimestampUrl, '/td', 'SHA256', '/sha1', $effectiveThumbprint)

        $unsignedInner = @(Get-ChildItem -LiteralPath $publish -Recurse -File -Include *.exe,*.dll |
            Where-Object { (Get-AuthenticodeSignature -LiteralPath $_.FullName).Status -ne 'Valid' })
        if ($unsignedInner.Count -gt 0) {
            Write-Host "Signing $($unsignedInner.Count) unsigned payload binaries in bounded batches..." -ForegroundColor Cyan
            for ($offset = 0; $offset -lt $unsignedInner.Count; $offset += 16) {
                $last = [Math]::Min($offset + 15, $unsignedInner.Count - 1)
                $paths = @($unsignedInner[$offset..$last] | ForEach-Object FullName)
                & $resolvedSignTool @baseSignArgs @paths
                if ($LASTEXITCODE -ne 0) { throw "signtool batch failed with exit code $LASTEXITCODE" }
            }
        }
        $signCmdParts = @("`"$resolvedSignTool`"") + ($baseSignArgs | ForEach-Object {
            $escaped = $_.Replace('$', '$$').Replace('"', '\"')
            if ($escaped -match '\s') { "`"$escaped`"" } else { $escaped }
        }) + @('$f')
        $isccSignArgs = @('/DEnableSignTool=1', "/Ssigntool=$($signCmdParts -join ' ')")
    }

$isccCandidates = @(
    "${env:ProgramFiles(x86)}\Inno Setup 6\ISCC.exe",
    "$env:ProgramFiles\Inno Setup 6\ISCC.exe",
    "$env:LOCALAPPDATA\Programs\Inno Setup 6\ISCC.exe"
)
$iscc = $isccCandidates | Where-Object { Test-Path $_ } | Select-Object -First 1
if (-not $iscc) { $iscc = (Get-Command ISCC.exe -ErrorAction SilentlyContinue).Source }
if (-not $iscc) { throw "Inno Setup 6 is required. Install JRSoftware.InnoSetup with winget." }

$notice = Join-Path $publish "licenses"
New-Item -ItemType Directory -Force -Path $notice | Out-Null
Copy-Item (Join-Path $root "LICENSE") (Join-Path $notice "LiuguangCinema.txt")
Copy-Item (Join-Path $root "THIRD_PARTY.md") (Join-Path $notice "THIRD_PARTY.md")
Copy-Item (Join-Path $root "third_party/VideoLAN/COPYING.LIB") (Join-Path $notice "TagLibSharp-LGPL-2.1.txt")
Copy-Item (Join-Path $root "installer/Languages/LICENSE-ChineseSimplified.txt") (Join-Path $notice "InnoSetup-ChineseSimplified-LICENSE.txt")
Copy-Item (Join-Path $root "third_party/bizhangjie/CatVodSpider-main/LICENSE") (Join-Path $notice "CatVodSpider.txt")
Copy-Item (Join-Path $root "third_party/VideoLAN") $notice -Recurse
Copy-Item (Join-Path $root "third_party/SQLite-JDBC") $notice -Recurse
Copy-Item (Join-Path $root "third_party/SLF4J") $notice -Recurse

$assets = Get-Content (Join-Path $root "src/TV/obj/project.assets.json") -Raw | ConvertFrom-Json
$packagePaths = @($assets.libraries.PSObject.Properties |
    Where-Object { $_.Value.type -eq 'package' } |
    ForEach-Object { $_.Value.path })
$packagePaths += @($assets.project.frameworks.PSObject.Properties.Value.downloadDependencies |
    Where-Object { $_.name -like '*.Runtime.win-x64' } |
    ForEach-Object { '{0}/{1}' -f $_.name.ToLowerInvariant(), ($_.version.Trim('[', ']') -split ',')[0].Trim() })
foreach ($packagePath in ($packagePaths | Sort-Object -Unique)) {
    foreach ($folder in $assets.packageFolders.PSObject.Properties.Name) {
        $package = Join-Path $folder $packagePath
        if (-not (Test-Path -LiteralPath $package)) { continue }
        $documents = Get-ChildItem -LiteralPath $package -File |
            Where-Object { $_.Name -match '^(LICENSE|LICENCE|NOTICE|COPYING|THIRD[-_. ]?PARTY[-_. ]?NOTICES?)(\.(txt|md|html))?$' }
        if ($documents) {
            $destination = Join-Path $notice $packagePath
            New-Item -ItemType Directory -Force -Path $destination | Out-Null
            $documents | Copy-Item -Destination $destination
        }
        break
    }
}

$manifestPath = Join-Path $publish "install-manifest.txt"
$manifestLines = [Collections.Generic.List[string]]::new()
$manifestLines.Add("# version=$version")
Get-ChildItem -LiteralPath $publish -Recurse -File |
    Where-Object { $_.FullName -ne $manifestPath } |
    Sort-Object { $_.FullName.Substring($publish.Length + 1).ToLowerInvariant() } |
    ForEach-Object {
        $rel = $_.FullName.Substring($publish.Length + 1).Replace('/', '\')
        $fileSha = (Get-FileHash -LiteralPath $_.FullName -Algorithm SHA256).Hash.ToLowerInvariant()
        $manifestLines.Add("$fileSha|$($_.Length)|$rel")
    }
[IO.File]::WriteAllLines($manifestPath, $manifestLines, [Text.UTF8Encoding]::new($false))
Write-Host ("Generated install-manifest.txt ({0} tracked files)" -f ($manifestLines.Count - 1)) -ForegroundColor Cyan

# A same-volume move preserves the integrity label of the file. Generate both
# installers under the verified release root, including for -ReleaseDirectory.
$setupStage = Join-Path $release "installer-$publishId"
New-Item -ItemType Directory -Path $setupStage | Out-Null
try {
    Assert-ReleaseIntegrity $setupStage
    $setupOutput = Join-Path $setupStage "$installerName.exe"
    $isccArgs = @("/DMyAppVersion=$version", "/DPublishRoot=$publish", "/O$setupStage", "/F$installerName") + $isccSignArgs + @($issPath)
    & $iscc @isccArgs
    if ($LASTEXITCODE -ne 0) { throw "Inno Setup failed with exit code $LASTEXITCODE" }
    Assert-ReleaseIntegrity $setupOutput
    Move-Item -LiteralPath $setupOutput -Destination $installer -Force
    Assert-ReleaseIntegrity $installer
} finally {
    if (Test-Path -LiteralPath $setupStage) { Remove-Item -LiteralPath $setupStage -Recurse -Force -ErrorAction SilentlyContinue }
}
if ($shouldSign) {
    $finalSig = Get-AuthenticodeSignature -LiteralPath $installer
    if ($finalSig.Status -ne 'Valid') {
        throw "Final installer Authenticode verification failed: $($finalSig.Status)"
    }
    Write-Host "Installer Authenticode signature: VALID ($($finalSig.SignerCertificate.Subject))" -ForegroundColor Green
}

if ($release -eq $defaultRelease) {
    $legacyOutput = (New-Item -ItemType Directory -Force -Path (Join-Path $root 'installer/Output')).FullName
    Assert-ReleaseIntegrity $legacyOutput
    foreach ($alias in (Join-Path $legacyOutput 'TV-Setup-x64.exe'), (Join-Path $release 'TV-Setup-x64.exe')) {
        Copy-Item -LiteralPath $installer -Destination $alias -Force
        Assert-ReleaseIntegrity $alias
    }
}
$file = Get-Item $installer
$hash = Get-FileHash $file.FullName -Algorithm SHA256
Write-Host "Installer created: $($file.FullName)" -ForegroundColor Green
Write-Host ("Size: {0:N0} bytes ({1:N2} MB); SHA256: {2}" -f $file.Length, ($file.Length / 1MB), $hash.Hash) -ForegroundColor Green
"$($hash.Hash.ToLowerInvariant()) *$installerName.exe" | Set-Content "$installer.sha256" -Encoding ascii

if (-not $SkipPortableZip) {
    if (Test-Path -LiteralPath $portableZip) { Remove-Item -LiteralPath $portableZip -Force }
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    [System.IO.Compression.ZipFile]::CreateFromDirectory($publish, $portableZip, [System.IO.Compression.CompressionLevel]::Fastest, $false)
    Assert-ReleaseIntegrity $portableZip
    $zipFile = Get-Item $portableZip
    $zipHash = Get-FileHash $zipFile.FullName -Algorithm SHA256
    "$($zipHash.Hash.ToLowerInvariant()) *$portableName.zip" | Set-Content "$portableZip.sha256" -Encoding ascii
    Write-Host ("Portable ZIP created: {0} ({1:N2} MB); SHA256: {2}" -f $zipFile.FullName, ($zipFile.Length / 1MB), $zipHash.Hash) -ForegroundColor Green
}

if ($ForceFullUpdate) {
    Get-ChildItem -LiteralPath $release -Filter "TV-Update-$version-from-*-x64.exe*" -File -ErrorAction SilentlyContinue |
        Remove-Item -Force -ErrorAction SilentlyContinue
    Write-Host "ForceFullUpdate enabled: incremental patch skipped; clients (installed & portable) will upgrade via $installerName.exe." -ForegroundColor Yellow
} else {
    $tempBaseExtract = $null
    if (-not $IncrementalBaseDir) {
        if (-not $IncrementalBaseZip) {
            $baseDirectories = @($release, (Join-Path $root 'artifacts/prerequisites/update-base'))
            $IncrementalBaseZip = Get-ChildItem -LiteralPath $baseDirectories -Filter 'TV-*-win-x64-portable.zip' -File -ErrorAction SilentlyContinue |
                Where-Object {
                    $candidate = [regex]::Match($_.Name, '^TV-(\d+\.\d+\.\d+)-win-x64-portable\.zip$').Groups[1].Value
                    $candidate -and ([version]$candidate -lt [version]$version)
                } |
                Sort-Object { [regex]::Match($_.Name, '(?<=^TV-)\d+\.\d+\.\d+(?=-win-x64)').Value -as [version] } -Descending |
                Select-Object -First 1 -ExpandProperty FullName
        }
        if ($IncrementalBaseZip -and (Test-Path -LiteralPath $IncrementalBaseZip)) {
            $IncrementalBaseVersion = [regex]::Match((Split-Path -Leaf $IncrementalBaseZip), '^TV-(\d+\.\d+\.\d+)-win-x64-portable\.zip$').Groups[1].Value
            if (-not $IncrementalBaseVersion) { throw "Cannot infer incremental base version from $IncrementalBaseZip" }
            if ([version]$IncrementalBaseVersion -ge [version]$version) {
                throw "Incremental base $IncrementalBaseVersion must be older than target $version."
            }
            $tempBaseExtract = Join-Path $root "artifacts/update-base-$publishId"
            Add-Type -AssemblyName System.IO.Compression.FileSystem
            [IO.Compression.ZipFile]::ExtractToDirectory((Resolve-Path -LiteralPath $IncrementalBaseZip).Path, $tempBaseExtract)
            $IncrementalBaseDir = $tempBaseExtract
        }
    }

    if ($IncrementalBaseDir -and (Test-Path -LiteralPath $IncrementalBaseDir -PathType Container)) {
        if ($IncrementalBaseVersion -notmatch '^\d+\.\d+\.\d+$') {
            throw "IncrementalBaseVersion must be a valid semver (e.g. 2.0.1) when IncrementalBaseDir is specified."
        }
        if ([version]$IncrementalBaseVersion -ge [version]$version) {
            throw "Incremental base $IncrementalBaseVersion must be older than target $version."
        }
        $baseExtract = (Resolve-Path -LiteralPath $IncrementalBaseDir).Path
        $patchPublish = Join-Path $root "artifacts/update-patch-$publishId"
        $patchStage = Join-Path $release "update-installer-$publishId"
        New-Item -ItemType Directory -Path $patchStage | Out-Null
        $deleteInclude = Join-Path $root "artifacts/update-delete-$publishId.inc"
        try {
            Assert-ReleaseIntegrity $patchStage
            $changedFiles = 0
            $changedBytes = 0L
            $currentRelSet = [Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
            Get-ChildItem -LiteralPath $publish -Recurse -File | ForEach-Object {
                $relative = $_.FullName.Substring($publish.Length + 1)
                [void]$currentRelSet.Add($relative)
                $previous = Join-Path $baseExtract $relative
                $changed = -not (Test-Path -LiteralPath $previous -PathType Leaf)
                if (-not $changed) {
                    $old = Get-Item -LiteralPath $previous
                    $changed = $old.Length -ne $_.Length -or (Get-FileHash -LiteralPath $previous -Algorithm SHA256).Hash -ne (Get-FileHash -LiteralPath $_.FullName -Algorithm SHA256).Hash
                }
                if ($changed) {
                    $target = Join-Path $patchPublish $relative
                    New-Item -ItemType Directory -Force -Path (Split-Path $target -Parent) | Out-Null
                    Copy-Item -LiteralPath $_.FullName -Destination $target -Force
                    $changedFiles++
                    $changedBytes += $_.Length
                }
            }
            $removedFiles = [Collections.Generic.List[string]]::new()
            $removedDirs = [Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
            Get-ChildItem -LiteralPath $baseExtract -Recurse -File | ForEach-Object {
                $relative = $_.FullName.Substring($baseExtract.Length + 1)
                if (-not $currentRelSet.Contains($relative) -and $relative -notmatch '(^|[\\/])\.\.([\\/]|$)' -and -not [IO.Path]::IsPathRooted($relative)) {
                    $removedFiles.Add($relative)
                    $parentDir = Split-Path -Path $relative -Parent
                    while (-not [string]::IsNullOrWhiteSpace($parentDir)) {
                        [void]$removedDirs.Add($parentDir)
                        $parentDir = Split-Path -Path $parentDir -Parent
                    }
                }
            }
            if ($changedFiles -eq 0 -and $removedFiles.Count -eq 0) { throw "Incremental update has no changed or removed files." }
            $deleteArgs = @()
            if ($removedFiles.Count -gt 0) {
                $lines = [Collections.Generic.List[string]]::new()
                $lines.Add('[InstallDelete]')
                foreach ($rel in ($removedFiles | Sort-Object)) {
                    $safe = $rel.Replace('{', '{{').Replace('"', '""')
                    $lines.Add("Type: files; Name: `"{app}\$safe`"")
                }
                foreach ($dirRel in ($removedDirs | Sort-Object -Property Length -Descending)) {
                    $safeDir = $dirRel.Replace('{', '{{').Replace('"', '""')
                    $lines.Add("Type: dirifempty; Name: `"{app}\$safeDir`"")
                }
                $lines | Set-Content -LiteralPath $deleteInclude -Encoding utf8
                $deleteArgs = @("/DDeleteInclude=$deleteInclude")
            }
            $previousVersion = $IncrementalBaseVersion
            $patchName = "TV-Update-$version-from-$previousVersion-x64"
            $patchInstaller = Join-Path $release "$patchName.exe"
            $patchOutput = Join-Path $patchStage "$patchName.exe"
            $updateIss = Join-Path $root 'installer/TV-Update.iss'
            $patchIsccArgs = @("/DMyAppVersion=$version", "/DMyBaseVersion=$previousVersion", "/DPublishRoot=$patchPublish", "/O$patchStage", "/F$patchName") + $deleteArgs + $isccSignArgs + @($updateIss)
            & $iscc @patchIsccArgs
            if ($LASTEXITCODE -ne 0) { throw "Incremental Inno Setup failed with exit code $LASTEXITCODE" }
            Assert-ReleaseIntegrity $patchOutput
            Move-Item -LiteralPath $patchOutput -Destination $patchInstaller -Force
            Assert-ReleaseIntegrity $patchInstaller
            if ($shouldSign -and (Get-AuthenticodeSignature -LiteralPath $patchInstaller).Status -ne 'Valid') {
                throw "Incremental installer Authenticode verification failed."
            }
            $patchHash = Get-FileHash -LiteralPath $patchInstaller -Algorithm SHA256
            "$($patchHash.Hash.ToLowerInvariant()) *$patchName.exe" | Set-Content -LiteralPath "$patchInstaller.sha256" -Encoding ascii
            $patchSize = (Get-Item -LiteralPath $patchInstaller).Length
            Write-Host ("Incremental installer: {0}; {1} changed files, {2} removed files, {3:N2} MB payload, {4:N2} MB package" -f $patchInstaller, $changedFiles, $removedFiles.Count, ($changedBytes / 1MB), ($patchSize / 1MB)) -ForegroundColor Green
        } finally {
            foreach ($temporary in $tempBaseExtract, $patchPublish, $patchStage, $deleteInclude) {
                if ($temporary -and (Test-Path -LiteralPath $temporary) -and (Get-Item -LiteralPath $temporary).FullName.StartsWith((Join-Path $root 'artifacts') + '\', [StringComparison]::OrdinalIgnoreCase)) {
                    Remove-Item -LiteralPath $temporary -Recurse -Force
                }
            }
        }
    } else {
        Write-Host 'No previous portable package or base directory available; incremental update skipped.' -ForegroundColor Yellow
    }
}

if ($KeepPublish) {
    Write-Host "Publish directory kept: $publish"
} else {
    if (Test-Path -LiteralPath $publish) { Remove-Item -LiteralPath $publish -Recurse -Force -ErrorAction SilentlyContinue }
    Write-Host "Cleaned temporary publish staging directory." -ForegroundColor DarkGray
}
} finally {
    if ($securePfxPassword) { $securePfxPassword.Dispose() }
    if ($importedCertPath -and (Test-Path -LiteralPath $importedCertPath)) {
        Remove-Item -LiteralPath $importedCertPath -Force -ErrorAction SilentlyContinue
    }
}
