using System;
using System.Buffers;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using NovaSonics.Models;

namespace NovaSonics.Services
{
    public class UpdateService : IUpdateService
    {
        private const string GitHubApiLatestReleaseUrl = "https://api.github.com/repos/brazaoo4/novasonics/releases/latest";
        private const string AllowedRepoDownloadPrefix = "/brazaoo4/novasonics/releases/download/";
        private const string AllowedRepoReleasesPrefix = "/brazaoo4/novasonics/releases/";
        private const string ChecksumsAssetName = "SHA256SUMS.txt";
        private const string UserAgent = "NovaSonics-Updater";
        private const int BufferSize = 81920;
        private const int MaxRedirects = 5;
        private static readonly SearchValues<char> WhitespaceSeparators = SearchValues.Create(' ', '\t');

        private readonly Lock _cacheLock = new();
        private string? _cachedETag;
        private UpdateInfoModel? _cachedRelease;

        private static readonly HttpClient ApiHttpClient = CreateClient(TimeSpan.FromSeconds(10), allowAutoRedirect: true);
        private static readonly HttpClient ChecksumHttpClient = CreateClient(TimeSpan.FromSeconds(15), allowAutoRedirect: false);
        private static readonly HttpClient DownloadHttpClient = CreateClient(TimeSpan.FromMinutes(10), allowAutoRedirect: false);

        private static HttpClient CreateClient(TimeSpan timeout, bool allowAutoRedirect)
        {
            var handler = new SocketsHttpHandler
            {
                AllowAutoRedirect = allowAutoRedirect,
                PooledConnectionLifetime = TimeSpan.FromMinutes(2)
            };
            var client = new HttpClient(handler, disposeHandler: true) { Timeout = timeout };
            client.DefaultRequestHeaders.Add("User-Agent", UserAgent);
            return client;
        }

        private static Version NormalizeVersion(Version v) =>
            new(v.Major, v.Minor, Math.Max(0, v.Build), Math.Max(0, v.Revision));

        internal static bool IsAllowedDownloadUrl(string? url)
        {
            if (string.IsNullOrWhiteSpace(url) || !Uri.TryCreate(url, UriKind.Absolute, out var uri))
            {
                return false;
            }

            if (!string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            return string.Equals(uri.Host, "github.com", StringComparison.OrdinalIgnoreCase) &&
                   uri.AbsolutePath.StartsWith(AllowedRepoDownloadPrefix, StringComparison.OrdinalIgnoreCase);
        }

        internal static bool IsAllowedReleasePageUrl(string? url)
        {
            if (string.IsNullOrWhiteSpace(url) || !Uri.TryCreate(url, UriKind.Absolute, out var uri))
            {
                return false;
            }

            if (!string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            return string.Equals(uri.Host, "github.com", StringComparison.OrdinalIgnoreCase) &&
                   uri.AbsolutePath.StartsWith(AllowedRepoReleasesPrefix, StringComparison.OrdinalIgnoreCase);
        }

        internal static bool IsAllowedRedirectUrl(string? url)
        {
            if (IsAllowedDownloadUrl(url))
            {
                return true;
            }

            if (string.IsNullOrWhiteSpace(url) || !Uri.TryCreate(url, UriKind.Absolute, out var uri))
            {
                return false;
            }

            if (!string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            return string.Equals(uri.Host, "objects.githubusercontent.com", StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(uri.Host, "release-assets.githubusercontent.com", StringComparison.OrdinalIgnoreCase);
        }

        internal static bool HasVerifiedReleaseAssets(string? downloadUrl, string? checksumUrl) =>
            IsAllowedDownloadUrl(downloadUrl) && IsAllowedDownloadUrl(checksumUrl);

        private static bool IsRedirectStatusCode(HttpStatusCode statusCode) =>
            statusCode is HttpStatusCode.MovedPermanently
                or HttpStatusCode.Found
                or HttpStatusCode.SeeOther
                or HttpStatusCode.TemporaryRedirect
                or HttpStatusCode.PermanentRedirect;

        private static async Task<HttpResponseMessage> GetWithValidatedRedirectsAsync(
            HttpClient client,
            string initialUrl,
            HttpCompletionOption completionOption,
            CancellationToken cancellationToken)
        {
            if (!IsAllowedDownloadUrl(initialUrl) || !Uri.TryCreate(initialUrl, UriKind.Absolute, out var currentUri))
            {
                throw new InvalidOperationException("Untrusted or missing update download URL.");
            }

            for (int hop = 0; hop <= MaxRedirects; hop++)
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, currentUri);
                var response = await client.SendAsync(request, completionOption, cancellationToken);

                if (!IsRedirectStatusCode(response.StatusCode))
                {
                    return response;
                }

                var location = response.Headers.Location;
                response.Dispose();

                if (location == null)
                {
                    throw new InvalidOperationException("Update redirect response is missing a Location header.");
                }

                var nextUri = location.IsAbsoluteUri ? location : new Uri(currentUri, location);
                if (!IsAllowedRedirectUrl(nextUri.AbsoluteUri))
                {
                    throw new InvalidOperationException("Untrusted or insecure update redirect target.");
                }

                currentUri = nextUri;
            }

            throw new InvalidOperationException("Too many redirects while downloading update.");
        }

        internal static string? TryFindExpectedSha256(string sha256SumsContent, string assetFileName)
        {
            if (string.IsNullOrWhiteSpace(sha256SumsContent) || string.IsNullOrWhiteSpace(assetFileName))
            {
                return null;
            }

            string targetName = Path.GetFileName(assetFileName);
            using var reader = new StringReader(sha256SumsContent);
            string? line;
            while ((line = reader.ReadLine()) != null)
            {
                string trimmed = line.Trim();
                if (string.IsNullOrEmpty(trimmed) || trimmed.StartsWith('#')) continue;

                int sepIdx = trimmed.AsSpan().IndexOfAny(WhitespaceSeparators);
                if (sepIdx != 64) continue;

                string hashPart = trimmed.Substring(0, 64);
                bool validHex = true;
                for (int i = 0; i < hashPart.Length; i++)
                {
                    if (!Uri.IsHexDigit(hashPart[i]))
                    {
                        validHex = false;
                        break;
                    }
                }
                if (!validHex) continue;

                string filePart = trimmed.Substring(sepIdx).TrimStart(' ', '\t', '*');
                string candidateName = Path.GetFileName(filePart);
                if (string.Equals(candidateName, targetName, StringComparison.OrdinalIgnoreCase))
                {
                    return hashPart.ToLowerInvariant();
                }
            }

            return null;
        }

        public Version CurrentVersion { get; } = Assembly.GetExecutingAssembly().GetName().Version ?? new Version(1, 0, 0);

        public bool IsInstalledVersion => File.Exists(Path.Combine(AppContext.BaseDirectory, "unins000.exe"));

        public string CurrentVersionDisplay => $"v{CurrentVersion.ToString(3)} ({(IsInstalledVersion ? "Installed" : "Portable")})";

        public async Task<UpdateInfoModel?> CheckForUpdateAsync(CancellationToken cancellationToken = default)
        {
            try
            {
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                cts.CancelAfter(TimeSpan.FromSeconds(10));

                string? etag;
                UpdateInfoModel? cached;
                lock (_cacheLock)
                {
                    etag = _cachedETag;
                    cached = _cachedRelease;
                }

                using var request = new HttpRequestMessage(HttpMethod.Get, GitHubApiLatestReleaseUrl);
                if (!string.IsNullOrWhiteSpace(etag) && cached != null)
                {
                    request.Headers.TryAddWithoutValidation("If-None-Match", etag);
                }

                using var response = await ApiHttpClient.SendAsync(request, cts.Token);
                if (response.StatusCode == HttpStatusCode.NotModified && cached != null)
                {
                    return CloneUpdateInfo(cached);
                }

                if (!response.IsSuccessStatusCode)
                {
                    return null;
                }

                var json = await response.Content.ReadAsStringAsync(cts.Token);
                var parsed = ParseReleaseJson(json, CurrentVersion, IsInstalledVersion);
                if (parsed == null)
                {
                    return null;
                }

                string? newETag = response.Headers.ETag?.ToString();
                if (string.IsNullOrWhiteSpace(newETag) && response.Headers.TryGetValues("ETag", out var etagValues))
                {
                    newETag = etagValues.FirstOrDefault();
                }

                lock (_cacheLock)
                {
                    _cachedETag = string.IsNullOrWhiteSpace(newETag) ? null : newETag;
                    _cachedRelease = CloneUpdateInfo(parsed);
                }

                return parsed;
            }
            catch (Exception ex)
            {
                App.LogCrash("CheckForUpdateAsync", ex);
                return null;
            }
        }

        private static UpdateInfoModel CloneUpdateInfo(UpdateInfoModel source) => new()
        {
            IsUpdateAvailable = source.IsUpdateAvailable,
            LatestVersion = source.LatestVersion,
            ReleaseUrl = source.ReleaseUrl,
            DownloadUrl = source.DownloadUrl,
            ChecksumUrl = source.ChecksumUrl,
            AssetName = source.AssetName,
            ReleaseNotes = source.ReleaseNotes
        };

        internal static UpdateInfoModel? ParseReleaseJson(string json, Version currentVersion, bool isInstalledVersion)
        {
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

            bool isNewer = NormalizeVersion(remoteVersion) > NormalizeVersion(currentVersion);

            string? selectedDownloadUrl = null;
            string? selectedAssetName = null;
            string? checksumUrl = null;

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

                checksumUrl = assets
                    .FirstOrDefault(a => string.Equals(a.Name, ChecksumsAssetName, StringComparison.OrdinalIgnoreCase))
                    .Url;

                if (isInstalledVersion)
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

            bool hasTrustedDownload = IsAllowedDownloadUrl(selectedDownloadUrl);
            bool hasTrustedChecksum = IsAllowedDownloadUrl(checksumUrl);

            return new UpdateInfoModel
            {
                IsUpdateAvailable = isNewer && HasVerifiedReleaseAssets(selectedDownloadUrl, checksumUrl),
                LatestVersion = remoteVersion.ToString(3),
                ReleaseUrl = IsAllowedReleasePageUrl(htmlUrl) ? htmlUrl : string.Empty,
                DownloadUrl = hasTrustedDownload ? selectedDownloadUrl! : string.Empty,
                ChecksumUrl = hasTrustedChecksum ? checksumUrl! : string.Empty,
                AssetName = selectedAssetName ?? string.Empty,
                ReleaseNotes = body
            };
        }

        public async Task DownloadAndApplyUpdateAsync(UpdateInfoModel updateInfo, IProgress<double>? progress = null, CancellationToken cancellationToken = default)
        {
            if (!IsAllowedDownloadUrl(updateInfo.DownloadUrl))
            {
                throw new InvalidOperationException("Untrusted or missing update download URL.");
            }

            if (!IsAllowedDownloadUrl(updateInfo.ChecksumUrl))
            {
                throw new InvalidOperationException("Release is missing a valid SHA256SUMS.txt checksum asset.");
            }

            string rawAssetName = !string.IsNullOrWhiteSpace(updateInfo.AssetName)
                ? Path.GetFileName(updateInfo.AssetName)
                : string.Empty;

            string assetName = !string.IsNullOrWhiteSpace(rawAssetName)
                ? rawAssetName
                : (IsInstalledVersion ? "NovaSonics-Setup.exe" : "NovaSonics-Portable.zip");

            // Use a dedicated randomized temp workspace rather than predictable global %TEMP% paths
            string workDir = Path.Combine(Path.GetTempPath(), "NovaSonics_Update_" + Path.GetRandomFileName());
            Directory.CreateDirectory(workDir);
            string downloadPath = Path.Combine(workDir, assetName);

            try
            {
                // 1. Fetch release SHA256SUMS.txt before trusting the payload (with strict redirect validation)
                string sumsContent;
                using (var sumsResp = await GetWithValidatedRedirectsAsync(ChecksumHttpClient, updateInfo.ChecksumUrl, HttpCompletionOption.ResponseContentRead, cancellationToken))
                {
                    sumsResp.EnsureSuccessStatusCode();
                    sumsContent = await sumsResp.Content.ReadAsStringAsync(cancellationToken);
                }

                string? expectedSha256 = TryFindExpectedSha256(sumsContent, assetName);
                if (string.IsNullOrEmpty(expectedSha256))
                {
                    throw new InvalidDataException($"No SHA-256 checksum entry found for {assetName} in {ChecksumsAssetName}.");
                }

                // 2. Stream asset with progress reporting using Memory<byte> overloads (with strict redirect validation)
                using (var response = await GetWithValidatedRedirectsAsync(DownloadHttpClient, updateInfo.DownloadUrl, HttpCompletionOption.ResponseHeadersRead, cancellationToken))
                {
                    response.EnsureSuccessStatusCode();

                    long? totalBytes = response.Content.Headers.ContentLength;
                    await using var contentStream = await response.Content.ReadAsStreamAsync(cancellationToken);
                    await using var fileStream = new FileStream(downloadPath, FileMode.Create, FileAccess.Write, FileShare.None, BufferSize, useAsync: true);

                    var buffer = new byte[BufferSize];
                    long totalRead = 0;
                    int bytesRead;

                    while ((bytesRead = await contentStream.ReadAsync(buffer.AsMemory(), cancellationToken)) > 0)
                    {
                        await fileStream.WriteAsync(buffer.AsMemory(0, bytesRead), cancellationToken);
                        totalRead += bytesRead;
                        if (totalBytes.HasValue && totalBytes.Value > 0)
                        {
                            double percent = Math.Min(100.0, (double)totalRead / totalBytes.Value * 100.0);
                            progress?.Report(percent);
                        }
                    }
                }

                progress?.Report(100.0);

                // 3. Verify SHA-256 digest before stripping Zone.Identifier or launching installer/extractor
                string actualSha256;
                await using (var verifyStream = new FileStream(downloadPath, FileMode.Open, FileAccess.Read, FileShare.Read, BufferSize, useAsync: true))
                {
                    byte[] hashBytes = await SHA256.HashDataAsync(verifyStream, cancellationToken);
                    actualSha256 = Convert.ToHexStringLower(hashBytes);
                }

                if (!string.Equals(actualSha256, expectedSha256, StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidDataException($"SHA-256 verification failed for {assetName} (expected {expectedSha256}, got {actualSha256}).");
                }

                // 4. Remove Zone.Identifier alternate data stream only after cryptographic verification succeeds
                try
                {
                    File.Delete(downloadPath + ":Zone.Identifier");
                }
                catch { }

                int currentPid = Environment.ProcessId;
                string appDir = AppContext.BaseDirectory.TrimEnd('\\', '/');

                // 5. Dual-Mode Update Dispatch
                if (IsInstalledVersion)
                {
                    ApplyInstalledUpdate(downloadPath, appDir, currentPid, workDir);
                }
                else
                {
                    ApplyPortableUpdate(downloadPath, appDir, currentPid, workDir);
                }
            }
            catch
            {
                try { if (Directory.Exists(workDir)) Directory.Delete(workDir, recursive: true); } catch { }
                throw;
            }
        }

        private static void ApplyInstalledUpdate(string installerPath, string appDir, int currentPid, string workDir)
        {
            string scriptPath = Path.Combine(workDir, "update_installed.ps1");

            string escapedInstallerPath = installerPath.Replace("'", "''");
            string escapedAppDir = appDir.Replace("'", "''");
            string escapedWorkDir = workDir.Replace("'", "''");

            string script = $@"
$pidToWait = {currentPid}
$installerPath = '{escapedInstallerPath}'
$appDir = '{escapedAppDir}'
$workDir = '{escapedWorkDir}'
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
try {{
    if ($isProgramFiles) {{
        $null = Start-Process -FilePath $installerPath -ArgumentList $setupArgs -Verb RunAs -Wait -PassThru
    }} else {{
        $null = Start-Process -FilePath $installerPath -ArgumentList $setupArgs -Wait -PassThru
    }}
}} catch {{}}

# Relaunch NovaSonics.exe
if (Test-Path $exePath) {{
    Start-Process -FilePath $exePath -WorkingDirectory $appDir
}}

# Clean up isolated temp workspace
try {{ Remove-Item -Path $workDir -Recurse -Force -ErrorAction SilentlyContinue }} catch {{}}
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

        private static void ApplyPortableUpdate(string zipPath, string appDir, int currentPid, string workDir)
        {
            string stagingDir = Path.Combine(workDir, "staging");
            Directory.CreateDirectory(stagingDir);

            ZipFile.ExtractToDirectory(zipPath, stagingDir);

            var matches = Directory.GetFiles(stagingDir, "NovaSonics.exe", SearchOption.AllDirectories);
            if (matches.Length == 0)
            {
                throw new FileNotFoundException("NovaSonics.exe was not found inside the downloaded portable package.");
            }
            string sourcePayloadDir = Path.GetDirectoryName(matches[0])!;

            string scriptPath = Path.Combine(workDir, "update_portable.ps1");
            string escapedSourcePayloadDir = sourcePayloadDir.Replace("'", "''");
            string escapedAppDir = appDir.Replace("'", "''");
            string escapedWorkDir = workDir.Replace("'", "''");

            string script = $@"
$ErrorActionPreference = 'Stop'
$pidToWait = {currentPid}
$sourcePayloadDir = '{escapedSourcePayloadDir}'
$targetAppDir = '{escapedAppDir}'
$workDir = '{escapedWorkDir}'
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
$copied = $false
for ($attempt = 1; $attempt -le 3; $attempt++) {{
    try {{
        Copy-Item -Path ""$sourcePayloadDir\*"" -Destination ""$targetAppDir"" -Recurse -Force
        $copied = $true
        break
    }} catch {{
        if ($attempt -eq 3) {{ break }}
        Start-Sleep -Milliseconds 500
    }}
}}

# Prune obsolete binaries/scripts left over from previous major releases (e.g. v1.1.x NAudio/WinRT DLLs)
if ($copied) {{
    try {{
        $newNames = @{{}}
        Get-ChildItem -Path $sourcePayloadDir -File | ForEach-Object {{ $newNames[$_.Name.ToLowerInvariant()] = $true }}
        Get-ChildItem -Path $targetAppDir -File | Where-Object {{
            ($_.Extension -eq '.dll' -or $_.Extension -eq '.pdb' -or $_.Name -ieq 'update.ps1') -and
            (-not $newNames.ContainsKey($_.Name.ToLowerInvariant()))
        }} | Remove-Item -Force -ErrorAction SilentlyContinue
    }} catch {{}}
}}

# Relaunch NovaSonics.exe
if (Test-Path $exePath) {{
    Start-Process -FilePath $exePath -WorkingDirectory $targetAppDir
}}

# Clean up isolated temp workspace
try {{ Remove-Item -Path $workDir -Recurse -Force -ErrorAction SilentlyContinue }} catch {{}}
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
    }
}
