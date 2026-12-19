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
}
