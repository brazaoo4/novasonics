using System;
using System.Buffers;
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

        private static bool IsAllowedUrl(string? url, string prefix, bool allowCdn = false)
        {
            if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps ||
                !uri.IsDefaultPort || uri.UserInfo.Length != 0) return false;

            return uri.Host switch
            {
                "github.com" => uri.AbsolutePath.StartsWith(prefix, StringComparison.OrdinalIgnoreCase),
                "objects.githubusercontent.com" or "release-assets.githubusercontent.com" => allowCdn,
                _ => false
            };
        }

        internal static bool IsAllowedDownloadUrl(string? url) => IsAllowedUrl(url, AllowedRepoDownloadPrefix);
        internal static bool IsAllowedReleasePageUrl(string? url) => IsAllowedUrl(url, AllowedRepoReleasesPrefix);
        internal static bool IsAllowedRedirectUrl(string? url) => IsAllowedUrl(url, AllowedRepoDownloadPrefix, allowCdn: true);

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
            string? expected = null;
            using var reader = new StringReader(sha256SumsContent);
            string? line;
            while ((line = reader.ReadLine()) != null)
            {
                string trimmed = line.Trim();
                if (string.IsNullOrEmpty(trimmed) || trimmed.StartsWith('#')) continue;

                int sepIdx = trimmed.AsSpan().IndexOfAny(WhitespaceSeparators);
                if (sepIdx != 64) continue;

                string hashPart = trimmed[..64];
                if (!hashPart.All(Uri.IsHexDigit)) continue;

                string filePart = trimmed.Substring(sepIdx).TrimStart(' ', '\t', '*');
                string candidateName = Path.GetFileName(filePart);
                if (string.Equals(candidateName, targetName, StringComparison.OrdinalIgnoreCase))
                {
                    if (expected != null && !string.Equals(expected, hashPart, StringComparison.OrdinalIgnoreCase)) return null;
                    expected = hashPart.ToLowerInvariant();
                }
            }

            return expected;
        }

        public Version CurrentVersion { get; } = Assembly.GetExecutingAssembly().GetName().Version ?? new Version(1, 0, 0);

        public bool IsInstalledVersion => File.Exists(Path.Combine(AppContext.BaseDirectory, "unins000.exe"));

        private static string DisplayVersion(Version v) => v.ToString(v.Revision > 0 ? 4 : 3);

        public string CurrentVersionDisplay => $"v{DisplayVersion(CurrentVersion)} ({(IsInstalledVersion ? "Installed" : "Portable")})";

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

            remoteVersion = NormalizeVersion(remoteVersion);
            bool isNewer = remoteVersion > NormalizeVersion(currentVersion);

            string? selectedDownloadUrl = null;
            string packageName = isInstalledVersion
                ? $"NovaSonics-Setup-v{versionStr}.exe"
                : $"NovaSonics-v{versionStr}-Portable-win-x64.zip";
            string? checksumUrl = null;

            if (root.TryGetProperty("assets", out var assetsElem) && assetsElem.ValueKind == JsonValueKind.Array)
            {
                foreach (var asset in assetsElem.EnumerateArray())
                {
                    string name = asset.TryGetProperty("name", out var n) ? n.GetString() ?? string.Empty : string.Empty;
                    string url = asset.TryGetProperty("browser_download_url", out var u) ? u.GetString() ?? string.Empty : string.Empty;
                    if (name.Equals(packageName, StringComparison.OrdinalIgnoreCase)) selectedDownloadUrl = url;
                    if (name.Equals(ChecksumsAssetName, StringComparison.OrdinalIgnoreCase)) checksumUrl = url;
                }
            }

            // Both assets must belong to this tag, even when their labels are correct.
            string releaseBase = $"https://github.com{AllowedRepoDownloadPrefix}{tagName}/";
            bool hasTrustedDownload = string.Equals(selectedDownloadUrl, releaseBase + packageName, StringComparison.OrdinalIgnoreCase);
            bool hasTrustedChecksum = string.Equals(checksumUrl, releaseBase + ChecksumsAssetName, StringComparison.OrdinalIgnoreCase);

            return new UpdateInfoModel
            {
                IsUpdateAvailable = isNewer && hasTrustedDownload && hasTrustedChecksum,
                LatestVersion = DisplayVersion(remoteVersion),
                ReleaseUrl = IsAllowedReleasePageUrl(htmlUrl) ? htmlUrl : string.Empty,
                DownloadUrl = hasTrustedDownload ? selectedDownloadUrl! : string.Empty,
                ChecksumUrl = hasTrustedChecksum ? checksumUrl! : string.Empty,
                AssetName = hasTrustedDownload ? packageName : string.Empty,
                ReleaseNotes = body
            };
        }

        public async Task DownloadAndApplyUpdateAsync(UpdateInfoModel updateInfo, IProgress<double>? progress = null, CancellationToken cancellationToken = default)
        {
            if (!HasVerifiedReleaseAssets(updateInfo.DownloadUrl, updateInfo.ChecksumUrl))
            {
                throw new InvalidOperationException("Release is missing a trusted package or SHA256SUMS.txt URL.");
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

                // ResponseHeadersRead ends HttpClient.Timeout as soon as the headers arrive.
                // Keep the timeout active while streaming the response body too.
                using var download = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                download.CancelAfter(DownloadHttpClient.Timeout);
                cancellationToken = download.Token;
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

                cancellationToken.ThrowIfCancellationRequested();
                var start = await Task.Run(() => PrepareUpdate(workDir, downloadPath, IsInstalledVersion, AppContext.BaseDirectory), cancellationToken);
                cancellationToken.ThrowIfCancellationRequested();
                using var updater = Process.Start(start) ?? throw new InvalidOperationException("Could not start the update script.");
                App.ExitApplication();
            }
            catch
            {
                try { if (Directory.Exists(workDir)) Directory.Delete(workDir, recursive: true); } catch { }
                throw;
            }
        }

        private static string StageScript(string workDir, string name)
        {
            string path = Path.Combine(workDir, name);
            using var resource = typeof(UpdateService).Assembly.GetManifestResourceStream("NovaSonics." + name)
                ?? throw new InvalidOperationException($"Missing update script: {name}");
            using var output = File.Create(path);
            resource.CopyTo(output);
            return path;
        }

        internal static ProcessStartInfo PrepareUpdate(string workDir, string downloadPath, bool installed, string appDir)
        {
            string payload = downloadPath;
            if (!installed)
            {
                string staging = Path.Combine(workDir, "staging");
                Directory.CreateDirectory(staging);
                ZipFile.ExtractToDirectory(downloadPath, staging);
                string[] matches = Directory.GetFiles(staging, "NovaSonics.exe", SearchOption.AllDirectories);
                if (matches.Length != 1)
                    throw new InvalidDataException("Expected a single NovaSonics.exe in the portable package.");
                payload = Path.GetDirectoryName(matches[0])!;
                foreach (string file in new[] { "NovaSonics.dll", "NovaSonics.deps.json", "NovaSonics.runtimeconfig.json" })
                    if (!File.Exists(Path.Combine(payload, file))) throw new InvalidDataException($"Missing {file} in update payload.");
                StageScript(workDir, "update-portable.ps1");
            }

            // Pass paths as individual arguments so they are never parsed as PowerShell code.
            return new ProcessStartInfo
            {
                FileName = Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe"),
                ArgumentList =
                {
                    "-NoProfile", "-ExecutionPolicy", "Bypass", "-WindowStyle", "Hidden",
                    "-File", StageScript(workDir, "apply-update.ps1"),
                    "-ParentId", Environment.ProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture),
                    "-AppDir", Path.TrimEndingDirectorySeparator(appDir), "-Payload", payload,
                    "-Mode", installed ? "Installed" : "Portable", "-ShowErrors"
                },
                UseShellExecute = false,
                CreateNoWindow = true
            };
        }
    }
}
