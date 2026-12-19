using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net.Http;
using System.Reflection;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using NovaSonics.Models;

namespace NovaSonics.Services
{
    public class UpdateService : IUpdateService
    {
        private const string GitHubApiLatestReleaseUrl = "https://api.github.com/repos/brazaoo4/novasonics/releases/latest";
        private const string UserAgent = "NovaSonics-Updater";
        private const int BufferSize = 81920;

        private static readonly HttpClient ApiHttpClient = CreateClient(TimeSpan.FromSeconds(10));
        private static readonly HttpClient DownloadHttpClient = CreateClient(TimeSpan.FromMinutes(10));

        private static HttpClient CreateClient(TimeSpan timeout)
        {
            var client = new HttpClient { Timeout = timeout };
            client.DefaultRequestHeaders.Add("User-Agent", UserAgent);
            return client;
        }

        private static Version NormalizeVersion(Version v) =>
            new(v.Major, v.Minor, Math.Max(0, v.Build), Math.Max(0, v.Revision));

        public Version CurrentVersion { get; } = Assembly.GetExecutingAssembly().GetName().Version ?? new Version(1, 0, 0);

        public bool IsInstalledVersion => File.Exists(Path.Combine(AppContext.BaseDirectory, "unins000.exe"));

        public string CurrentVersionDisplay => $"v{CurrentVersion.ToString(3)} ({(IsInstalledVersion ? "Installed" : "Portable")})";

        public async Task<UpdateInfoModel?> CheckForUpdateAsync(CancellationToken cancellationToken = default)
        {
            try
            {
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                cts.CancelAfter(TimeSpan.FromSeconds(10));

                using var response = await ApiHttpClient.GetAsync(GitHubApiLatestReleaseUrl, cts.Token);
                if (!response.IsSuccessStatusCode)
                {
                    return null;
                }

                var json = await response.Content.ReadAsStringAsync(cts.Token);
                using var doc = JsonDocument.Parse(json);
                var root = doc.RootElement;

                string tagName = root.TryGetProperty("tag_name", out var tagElem) ? tagElem.GetString() ?? string.Empty : string.Empty;
                string htmlUrl = root.TryGetProperty("html_url", out var htmlElem) ? htmlElem.GetString() ?? string.Empty : string.Empty;
                string body = root.TryGetProperty("body", out var bodyElem) ? bodyElem.GetString() ?? string.Empty : string.Empty;

                string versionStr = tagName.TrimStart('v', 'V').Trim();
                if (!Version.TryParse(versionStr, out var remoteVersion))
                {
                    return null;
                }

                bool isNewer = NormalizeVersion(remoteVersion) > NormalizeVersion(CurrentVersion);

                string? selectedDownloadUrl = null;
                string? selectedAssetName = null;

                if (root.TryGetProperty("assets", out var assetsElem) && assetsElem.ValueKind == JsonValueKind.Array)
                {
                    var assets = new List<(string Name, string Url)>();
                    foreach (var asset in assetsElem.EnumerateArray())
                    {
                        string name = asset.TryGetProperty("name", out var n) ? n.GetString() ?? string.Empty : string.Empty;
                        string url = asset.TryGetProperty("browser_download_url", out var u) ? u.GetString() ?? string.Empty : string.Empty;
                        if (!string.IsNullOrEmpty(name) && !string.IsNullOrEmpty(url))
                        {
                            assets.Add((name, url));
                        }
                    }

                    if (IsInstalledVersion)
                    {
                        var match = assets.FirstOrDefault(a => a.Name.Contains("Setup", StringComparison.OrdinalIgnoreCase) && a.Name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase));
                        if (string.IsNullOrEmpty(match.Name))
                        {
                            match = assets.FirstOrDefault(a => a.Name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase));
                        }
                        selectedDownloadUrl = match.Url;
                        selectedAssetName = match.Name;
                    }
                    else
                    {
                        var match = assets.FirstOrDefault(a => a.Name.Contains("Portable", StringComparison.OrdinalIgnoreCase) && a.Name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase));
                        if (string.IsNullOrEmpty(match.Name))
                        {
                            match = assets.FirstOrDefault(a => a.Name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase));
                        }
                        selectedDownloadUrl = match.Url;
                        selectedAssetName = match.Name;
                    }
                }

                return new UpdateInfoModel
                {
                    IsUpdateAvailable = isNewer && !string.IsNullOrEmpty(selectedDownloadUrl),
                    LatestVersion = remoteVersion.ToString(3),
                    ReleaseUrl = htmlUrl,
                    DownloadUrl = selectedDownloadUrl ?? string.Empty,
                    AssetName = selectedAssetName ?? string.Empty,
                    ReleaseNotes = body
                };
            }
            catch (Exception ex)
            {
                App.LogCrash("CheckForUpdateAsync", ex);
                return null;
            }
        }

        public async Task DownloadAndApplyUpdateAsync(UpdateInfoModel updateInfo, IProgress<double>? progress = null, CancellationToken cancellationToken = default)
        {
            if (string.IsNullOrWhiteSpace(updateInfo.DownloadUrl))
            {
                throw new InvalidOperationException("Download URL is not specified.");
            }

            string rawAssetName = !string.IsNullOrWhiteSpace(updateInfo.AssetName)
                ? Path.GetFileName(updateInfo.AssetName)
                : string.Empty;

            string assetName = !string.IsNullOrWhiteSpace(rawAssetName)
                ? rawAssetName
                : (IsInstalledVersion ? "NovaSonics-Setup.exe" : "NovaSonics-Portable.zip");

            string tempDir = Path.GetTempPath();
            string downloadPath = Path.Combine(tempDir, assetName);

            if (File.Exists(downloadPath))
            {
                try { File.Delete(downloadPath); } catch { }
            }

            // 1. Stream asset with progress reporting
            using (var response = await DownloadHttpClient.GetAsync(updateInfo.DownloadUrl, HttpCompletionOption.ResponseHeadersRead, cancellationToken))
            {
                response.EnsureSuccessStatusCode();

                long? totalBytes = response.Content.Headers.ContentLength;
                await using var contentStream = await response.Content.ReadAsStreamAsync(cancellationToken);
                await using var fileStream = new FileStream(downloadPath, FileMode.Create, FileAccess.Write, FileShare.None, BufferSize, true);

                var buffer = new byte[BufferSize];
                long totalRead = 0;
                int bytesRead;

                while ((bytesRead = await contentStream.ReadAsync(buffer, 0, buffer.Length, cancellationToken)) > 0)
                {
                    await fileStream.WriteAsync(buffer, 0, bytesRead, cancellationToken);
                    totalRead += bytesRead;
                    if (totalBytes.HasValue && totalBytes.Value > 0)
                    {
                        double percent = Math.Min(100.0, (double)totalRead / totalBytes.Value * 100.0);
                        progress?.Report(percent);
                    }
                }
            }

            progress?.Report(100.0);

            // 2. Remove Zone.Identifier alternate data stream to avoid Windows SmartScreen block
            try
            {
                File.Delete(downloadPath + ":Zone.Identifier");
            }
            catch { }

            int currentPid = Environment.ProcessId;
            string appDir = AppContext.BaseDirectory.TrimEnd('\\', '/');

            // 3. Dual-Mode Update Dispatch
            if (IsInstalledVersion)
            {
                ApplyInstalledUpdate(downloadPath, appDir, currentPid);
            }
            else
            {
                ApplyPortableUpdate(downloadPath, appDir, currentPid, tempDir);
            }
        }

        private static void ApplyInstalledUpdate(string installerPath, string appDir, int currentPid)
        {
            string tempDir = Path.GetTempPath();
            string scriptPath = Path.Combine(tempDir, "novasonics_update_installed.ps1");

            string escapedInstallerPath = installerPath.Replace("'", "''");
            string escapedAppDir = appDir.Replace("'", "''");

            string script = $@"
$pidToWait = {currentPid}
$installerPath = '{escapedInstallerPath}'
$appDir = '{escapedAppDir}'
$exePath = Join-Path $appDir 'NovaSonics.exe'

# Wait up to 15 seconds for current process to exit cleanly
$sw = [System.Diagnostics.Stopwatch]::StartNew()
while ((Get-Process -Id $pidToWait -ErrorAction SilentlyContinue) -and ($sw.Elapsed.TotalSeconds -lt 15)) {{
    Start-Sleep -Milliseconds 200
}}

# Check if admin elevation is required
$isProgramFiles = $false
$pf = [Environment]::GetFolderPath([Environment+SpecialFolder]::ProgramFiles)
$pfX86 = [Environment]::GetFolderPath([Environment+SpecialFolder]::ProgramFilesX86)
if (![string]::IsNullOrEmpty($pf) -and $appDir.StartsWith($pf, [StringComparison]::OrdinalIgnoreCase)) {{
    $isProgramFiles = $true
}}
if (![string]::IsNullOrEmpty($pfX86) -and $appDir.StartsWith($pfX86, [StringComparison]::OrdinalIgnoreCase)) {{
    $isProgramFiles = $true
}}

$setupArgs = '/SILENT /SUPPRESSMSGBOXES /NORESTART /CLOSEAPPLICATIONS'
$installSucceeded = $false
try {{
    if ($isProgramFiles) {{
        $proc = Start-Process -FilePath $installerPath -ArgumentList $setupArgs -Verb RunAs -Wait -PassThru
    }} else {{
        $proc = Start-Process -FilePath $installerPath -ArgumentList $setupArgs -Wait -PassThru
    }}
    if ($proc -and $proc.ExitCode -eq 0) {{
        $installSucceeded = $true
    }}
}} catch {{}}

if ($installSucceeded) {{
    try {{ Remove-Item -Path $installerPath -Force -ErrorAction SilentlyContinue }} catch {{}}
}}

# Relaunch NovaSonics.exe
if (Test-Path $exePath) {{
    Start-Process -FilePath $exePath -WorkingDirectory $appDir
}}

# Self-delete script
try {{ Remove-Item -Path $PSCommandPath -Force -ErrorAction SilentlyContinue }} catch {{}}
";

            File.WriteAllText(scriptPath, script);

            var psi = new ProcessStartInfo
            {
                FileName = "powershell.exe",
                Arguments = $"-NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -File \"{scriptPath}\"",
                UseShellExecute = false,
                CreateNoWindow = true
            };
            Process.Start(psi);

            App.ExitApplication();
        }

        private static void ApplyPortableUpdate(string zipPath, string appDir, int currentPid, string tempDir)
        {
            string stagingDir = Path.Combine(tempDir, "NovaSonics_Portable_Staging");
            try
            {
                if (Directory.Exists(stagingDir))
                {
                    try { Directory.Delete(stagingDir, true); } catch { }
                }
                Directory.CreateDirectory(stagingDir);

                ZipFile.ExtractToDirectory(zipPath, stagingDir);

                var matches = Directory.GetFiles(stagingDir, "NovaSonics.exe", SearchOption.AllDirectories);
                if (matches.Length == 0)
                {
                    throw new FileNotFoundException("NovaSonics.exe was not found inside the downloaded portable package.");
                }
                string sourcePayloadDir = Path.GetDirectoryName(matches[0])!;

                string scriptPath = Path.Combine(tempDir, "novasonics_update_portable.ps1");
                string escapedSourcePayloadDir = sourcePayloadDir.Replace("'", "''");
                string escapedAppDir = appDir.Replace("'", "''");
                string escapedStagingDir = stagingDir.Replace("'", "''");
                string escapedZipPath = zipPath.Replace("'", "''");

                string script = $@"
$ErrorActionPreference = 'Stop'
$pidToWait = {currentPid}
$sourcePayloadDir = '{escapedSourcePayloadDir}'
$targetAppDir = '{escapedAppDir}'
$stagingDir = '{escapedStagingDir}'
$zipPath = '{escapedZipPath}'
$exePath = Join-Path $targetAppDir 'NovaSonics.exe'

# Wait up to 15 seconds for current process to exit cleanly
$sw = [System.Diagnostics.Stopwatch]::StartNew()
while ((Get-Process -Id $pidToWait -ErrorAction SilentlyContinue) -and ($sw.Elapsed.TotalSeconds -lt 15)) {{
    Start-Sleep -Milliseconds 200
}}

# Force-stop lingering process if it failed to exit in time so we never half-copy binaries
if (Get-Process -Id $pidToWait -ErrorAction SilentlyContinue) {{
    try {{ Stop-Process -Id $pidToWait -Force -ErrorAction SilentlyContinue }} catch {{}}
    Start-Sleep -Milliseconds 500
}}

# Retry copy up to 3 times in case AV scanner momentarily locks files
for ($attempt = 1; $attempt -le 3; $attempt++) {{
    try {{
        Copy-Item -Path ""$sourcePayloadDir\*"" -Destination ""$targetAppDir"" -Recurse -Force
        break
    }} catch {{
        if ($attempt -eq 3) {{ break }}
        Start-Sleep -Milliseconds 500
    }}
}}

# Clean up staging and downloaded zip
try {{ Remove-Item -Path $stagingDir -Recurse -Force -ErrorAction SilentlyContinue }} catch {{}}
try {{ Remove-Item -Path $zipPath -Force -ErrorAction SilentlyContinue }} catch {{}}

# Relaunch NovaSonics.exe
if (Test-Path $exePath) {{
    Start-Process -FilePath $exePath -WorkingDirectory $targetAppDir
}}

# Self-delete script
try {{ Remove-Item -Path $PSCommandPath -Force -ErrorAction SilentlyContinue }} catch {{}}
";

                File.WriteAllText(scriptPath, script);

                var psi = new ProcessStartInfo
                {
                    FileName = "powershell.exe",
                    Arguments = $"-NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -File \"{scriptPath}\"",
                    UseShellExecute = false,
                    CreateNoWindow = true
                };
                Process.Start(psi);

                App.ExitApplication();
            }
            catch
            {
                try { if (Directory.Exists(stagingDir)) Directory.Delete(stagingDir, true); } catch { }
                try { if (File.Exists(zipPath)) File.Delete(zipPath); } catch { }
                throw;
            }
        }
    }
}
