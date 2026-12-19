using NovaSonics.Services;
using Xunit;

namespace NovaSonics.Tests;

public sealed class UpdateAndNotificationTests
{
    [Theory]
    [InlineData("https://github.com/brazaoo4/novasonics/releases/download/v1.2.0/NovaSonics-Setup-v1.2.0.exe", true)]
    [InlineData("https://objects.githubusercontent.com/github-production-release-asset/12345", true)]
    [InlineData("https://release-assets.githubusercontent.com/github-production-release-asset/12345", true)]
    [InlineData("http://github.com/brazaoo4/novasonics/releases/download/v1.2.0/NovaSonics-Setup-v1.2.0.exe", false)]
    [InlineData("https://github.com/attacker/novasonics/releases/download/v1.2.0/evil.exe", false)]
    [InlineData("https://evil.example.com/NovaSonics-Setup-v1.2.0.exe", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void UpdateService_IsAllowedDownloadUrl_EnforcesTrustedHttpsOrigins(string? url, bool expected)
    {
        Assert.Equal(expected, UpdateService.IsAllowedDownloadUrl(url));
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
