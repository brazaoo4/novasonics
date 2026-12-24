using System.IO;
using System.IO.Compression;
using NovaSonics.Services;
using Xunit;

namespace NovaSonics.Tests;

public sealed class UpdateAndNotificationTests
{
    [Theory]
    [InlineData("https://github.com/brazaoo4/novasonics/releases/download/v1.2.1/NovaSonics-Setup-v1.2.1.exe", true)]
    [InlineData("https://github.com/brazaoo4/novasonics/releases/download/v1.2.1/SHA256SUMS.txt", true)]
    [InlineData("https://objects.githubusercontent.com/github-production-release-asset/12345", false)]
    [InlineData("https://release-assets.githubusercontent.com/github-production-release-asset/12345", false)]
    [InlineData("https://github.com/brazaoo4/novasonics/releases/download/../../attacker/repo/evil.exe", false)]
    [InlineData("http://github.com/brazaoo4/novasonics/releases/download/v1.2.1/NovaSonics-Setup-v1.2.1.exe", false)]
    [InlineData("https://user@github.com/brazaoo4/novasonics/releases/download/v1.2.1/file.zip", false)]
    [InlineData("https://github.com:9090/brazaoo4/novasonics/releases/download/v1.2.1/file.zip", false)]
    [InlineData("https://github.com/attacker/novasonics/releases/download/v1.2.1/evil.exe", false)]
    [InlineData("https://evil.example.com/NovaSonics-Setup-v1.2.1.exe", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void UpdateService_IsAllowedDownloadUrl_EnforcesRepoReleasePrefix(string? url, bool expected)
    {
        Assert.Equal(expected, UpdateService.IsAllowedDownloadUrl(url));
    }

    [Theory]
    [InlineData("https://github.com/brazaoo4/novasonics/releases/download/v1.2.1/NovaSonics-Setup-v1.2.1.exe", true)]
    [InlineData("https://objects.githubusercontent.com/github-production-release-asset/12345", true)]
    [InlineData("https://release-assets.githubusercontent.com/github-production-release-asset/12345", true)]
    [InlineData("http://objects.githubusercontent.com/github-production-release-asset/12345", false)]
    [InlineData("http://release-assets.githubusercontent.com/github-production-release-asset/12345", false)]
    [InlineData("https://evil.example.com/NovaSonics-Setup-v1.2.1.exe", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void UpdateService_IsAllowedRedirectUrl_AllowsGitHubCdnHttpsOnly(string? url, bool expected)
    {
        Assert.Equal(expected, UpdateService.IsAllowedRedirectUrl(url));
    }

    [Fact]
    public void UpdateService_HasVerifiedReleaseAssets_RequiresBothDownloadAndChecksumUrls()
    {
        const string validAsset = "https://github.com/brazaoo4/novasonics/releases/download/v1.2.1/NovaSonics-Setup-v1.2.1.exe";
        const string validSums = "https://github.com/brazaoo4/novasonics/releases/download/v1.2.1/SHA256SUMS.txt";

        Assert.True(UpdateService.HasVerifiedReleaseAssets(validAsset, validSums));
        Assert.False(UpdateService.HasVerifiedReleaseAssets(validAsset, null));
        Assert.False(UpdateService.HasVerifiedReleaseAssets(validAsset, string.Empty));
        Assert.False(UpdateService.HasVerifiedReleaseAssets(validAsset, "https://evil.example.com/SHA256SUMS.txt"));
        Assert.False(UpdateService.HasVerifiedReleaseAssets("https://evil.example.com/setup.exe", validSums));
    }

    [Fact]
    public void UpdateService_TryFindExpectedSha256_ParsesStandardManifestFormats()
    {
        const string hashA = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";
        const string hashB = "ABCDEF0123456789ABCDEF0123456789ABCDEF0123456789ABCDEF0123456789";

        string manifest = $"""
            # NovaSonics release checksums
            {hashA}  NovaSonics-Setup-v1.2.0.exe
            {hashB} *dist/NovaSonics-v1.2.0-Portable-win-x64.zip
            notahash  NovaSonics-Broken.zip
            """;

        Assert.Equal(hashA, UpdateService.TryFindExpectedSha256(manifest, "NovaSonics-Setup-v1.2.0.exe"));
        Assert.Equal(hashB.ToLowerInvariant(), UpdateService.TryFindExpectedSha256(manifest, "novasonics-v1.2.0-portable-win-x64.zip"));
        Assert.Null(UpdateService.TryFindExpectedSha256(manifest, "NovaSonics-Broken.zip"));
        Assert.Null(UpdateService.TryFindExpectedSha256(manifest, "Missing.exe"));
    }

    [Fact]
    public void ToastNotificationService_SanitizeBalloonContent_GuardsEmptyAndClampsLengths()
    {
        Assert.Null(ToastNotificationService.SanitizeBalloonContent("Title", ""));
        Assert.Null(ToastNotificationService.SanitizeBalloonContent("Title", "   "));

        var defaultTitle = ToastNotificationService.SanitizeBalloonContent(" ", "Hello world");
        Assert.NotNull(defaultTitle);
        Assert.Equal("NovaSonics", defaultTitle.Value.Title);
        Assert.Equal("Hello world", defaultTitle.Value.Message);

        string longTitle = new('T', 100);
        string longMsg = new('M', 400);
        var clamped = ToastNotificationService.SanitizeBalloonContent(longTitle, longMsg);
        Assert.NotNull(clamped);
        Assert.Equal(ToastNotificationService.MaxBalloonTitleLength, clamped.Value.Title.Length);
        Assert.EndsWith("…", clamped.Value.Title);
        Assert.Equal(ToastNotificationService.MaxBalloonTextLength, clamped.Value.Message.Length);
        Assert.EndsWith("…", clamped.Value.Message);
    }

    [Theory]
    [InlineData("https://github.com/brazaoo4/novasonics/releases/tag/v2.3.0", true)]
    [InlineData("https://github.com/brazaoo4/novasonics/releases/latest", true)]
    [InlineData("http://github.com/brazaoo4/novasonics/releases/tag/v2.3.0", false)]
    [InlineData("https://github.com/attacker/novasonics/releases/tag/v2.3.0", false)]
    [InlineData("https://evil.example.com/releases/tag/v2.3.0", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void UpdateService_IsAllowedReleasePageUrl_AllowsRepoHttpsReleasesOnly(string? url, bool expected)
    {
        Assert.Equal(expected, UpdateService.IsAllowedReleasePageUrl(url));
    }

    [Fact]
    public void UpdateService_RejectsConflictingManifestEntries()
    {
        var manifest = $"{new string('a', 64)}  package.zip\n{new string('b', 64)} *dist/Package.zip";
        Assert.Null(UpdateService.TryFindExpectedSha256(manifest, "package.zip"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void UpdateService_StagesEmbeddedScriptsAndKeepsPathsAsSeparateArguments(bool installed)
    {
        var dir = Directory.CreateTempSubdirectory("NovaSonics_Update_");
        try
        {
            string package = Path.Combine(dir.FullName, installed ? "Setup.exe" : "Portable.zip");
            string app = Path.Combine(dir.FullName, "Bruno's $audio [test] 音");
            if (!installed)
            {
                using var archive = ZipFile.Open(package, ZipArchiveMode.Create);
                foreach (string file in new[] { "NovaSonics.exe", "NovaSonics.dll", "NovaSonics.deps.json", "NovaSonics.runtimeconfig.json" })
                    archive.CreateEntry("nested/" + file);
            }
            var start = UpdateService.PrepareUpdate(dir.FullName, package, installed, app + "\\");
            Assert.False(start.UseShellExecute);
            var args = start.ArgumentList;
            string Argument(string key) => args[args.IndexOf(key) + 1];
            Assert.Equal(app, Argument("-AppDir"));
            Assert.Equal(installed ? "Installed" : "Portable", Argument("-Mode"));
            Assert.Equal(installed ? package : Path.Combine(dir.FullName, "staging", "nested"), Argument("-Payload"));
            Assert.True(File.Exists(Argument("-File")));
            Assert.DoesNotContain(app, File.ReadAllText(Argument("-File")));
            Assert.Equal(!installed, File.Exists(Path.Combine(dir.FullName, "update-portable.ps1")));
        }
        finally { dir.Delete(true); }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public void UpdateService_RejectsMissingIncompleteOrAmbiguousPortablePayload(int count)
    {
        var dir = Directory.CreateTempSubdirectory("NovaSonics_Update_");
        try
        {
            string zip = Path.Combine(dir.FullName, "portable.zip");
            using (var archive = ZipFile.Open(zip, ZipArchiveMode.Create))
                for (int i = 0; i < count; i++) archive.CreateEntry($"{i}/NovaSonics.exe");
            Assert.Throws<InvalidDataException>(() => UpdateService.PrepareUpdate(dir.FullName, zip, false, "app"));
            Assert.False(File.Exists(Path.Combine(dir.FullName, "apply-update.ps1")));
        }
        finally { dir.Delete(true); }
    }

    [Fact]
    public void UpdateService_OnlyOffersMatchingReleasePackages()
    {
        const string url = "https://github.com/brazaoo4/novasonics/releases/download/v2.3.0/";
        const string name = "NovaSonics-v2.3.0-Portable-win-x64.zip";
        string Release(params string[] files) => System.Text.Json.JsonSerializer.Serialize(new
        {
            tag_name = "v2.3.0",
            assets = files.Append("SHA256SUMS.txt").Select(file => new { name = file, browser_download_url = url + file })
        });
        var current = new Version(2, 2, 0);
        var wrong = Release("NovaSonics-v2.3.0-Portable-win-arm64.zip", "sources.zip", "tool.exe", "NovaSonics-Setup-v2.2.0.exe");
        Assert.False(UpdateService.ParseReleaseJson(wrong, current, false)!.IsUpdateAvailable);
        Assert.False(UpdateService.ParseReleaseJson(wrong, current, true)!.IsUpdateAvailable);
        var right = Release("NovaSonics-v2.3.0-Portable-win-arm64.zip", name);
        Assert.Equal(name, UpdateService.ParseReleaseJson(right, current, false)!.AssetName);
        string wrongTag = right.Replace(url, url.Replace("v2.3.0", "v2.2.0"));
        Assert.False(UpdateService.ParseReleaseJson(wrongTag, current, false)!.IsUpdateAvailable);
        string wrongFile = right.Replace(url + name, url + "source.zip");
        Assert.False(UpdateService.ParseReleaseJson(wrongFile, current, false)!.IsUpdateAvailable);
        string wrongSums = right.Replace(url + "SHA256SUMS.txt", url + "other.txt");
        Assert.False(UpdateService.ParseReleaseJson(wrongSums, current, false)!.IsUpdateAvailable);
    }

    [Fact]
    public void UpdateService_NormalizesTwoPartVersionsAndPreservesRevision()
    {
        var current = new Version(2, 1, 0);
        Assert.Equal("2.3.0", UpdateService.ParseReleaseJson("""{"tag_name":"v2.3"}""", current, false)?.LatestVersion);
        Assert.Equal("2.3.0.1", UpdateService.ParseReleaseJson("""{"tag_name":"v2.3.0.1"}""", current, false)?.LatestVersion);
    }

    [Fact]
    public void UpdateService_ParseReleaseJson_ValidatesAssetsAndReleasePageUrl()
    {
        const string json = """
            {
              "tag_name": "v2.3.0",
              "html_url": "https://github.com/brazaoo4/novasonics/releases/tag/v2.3.0",
              "body": "- Periodic update checks\n- Tray update badge",
              "assets": [
                {
                  "name": "NovaSonics-Setup-v2.3.0.exe",
                  "browser_download_url": "https://github.com/brazaoo4/novasonics/releases/download/v2.3.0/NovaSonics-Setup-v2.3.0.exe"
                },
                {
                  "name": "SHA256SUMS.txt",
                  "browser_download_url": "https://github.com/brazaoo4/novasonics/releases/download/v2.3.0/SHA256SUMS.txt"
                }
              ]
            }
            """;

        var parsed = UpdateService.ParseReleaseJson(json, new Version(2, 2, 0), isInstalledVersion: true);
        Assert.NotNull(parsed);
        Assert.True(parsed!.IsUpdateAvailable);
        Assert.Equal("2.3.0", parsed.LatestVersion);
        Assert.Equal("https://github.com/brazaoo4/novasonics/releases/tag/v2.3.0", parsed.ReleaseUrl);
        Assert.Contains("Tray update badge", parsed.ReleaseNotes);

        var sameVersion = UpdateService.ParseReleaseJson(json, new Version(2, 3, 0), isInstalledVersion: true);
        Assert.NotNull(sameVersion);
        Assert.False(sameVersion!.IsUpdateAvailable);
    }

    [Fact]
    public void ToastNotificationService_ConsumeLastToastAction_TracksUpdateClickAndResets()
    {
        var svc = new ToastNotificationService();
        Assert.Equal(ToastAction.ShowWindow, svc.ConsumeLastToastAction());

        svc.ShowUpdateAvailableToast("v2.3.0");
        Assert.Equal(ToastAction.OpenUpdates, svc.ConsumeLastToastAction());
        Assert.Equal(ToastAction.ShowWindow, svc.ConsumeLastToastAction());

        svc.ShowUpdateAvailableToast("2.3.1");
        svc.ShowLowBatteryToast(20);
        Assert.Equal(ToastAction.ShowWindow, svc.ConsumeLastToastAction());
    }
}
