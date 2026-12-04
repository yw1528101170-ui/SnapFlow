namespace Jietu.Tests;

public sealed class AppDiagnosticsTests
{
    [Fact]
    public void ParseReleaseInfo_DetectsNewerVersion()
    {
        const string json = """
            {
              "tag_name": "v1.3.0",
              "html_url": "https://github.com/yw1528101170-ui/SnapFlow/releases/tag/v1.3.0"
            }
            """;

        var result = AppDiagnostics.ParseReleaseInfo(json, new Version(1, 2, 2));

        Assert.True(result.HasUpdate);
        Assert.Equal("v1.3.0", result.LatestTag);
        Assert.Contains("v1.3.0", result.ReleaseUrl);
    }

    [Fact]
    public void ParseReleaseInfo_SameOrOlderVersion_ReturnsNoUpdate()
    {
        const string json = """{ "tag_name": "v1.2.2" }""";

        var same = AppDiagnostics.ParseReleaseInfo(json, new Version(1, 2, 2));
        var newerLocal = AppDiagnostics.ParseReleaseInfo(json, new Version(1, 2, 3));

        Assert.False(same.HasUpdate);
        Assert.False(newerLocal.HasUpdate);
        Assert.Equal(AppDiagnostics.ReleasesPageUrl, same.ReleaseUrl);
    }

    [Fact]
    public void SanitizeSettingsJson_RedactsApiKeyAndPreservesOtherFields()
    {
        const string raw = """
            {
              "regionHotkey": "Alt+A",
              "aiApiKey": "dpapi:SECRET_PAYLOAD_SHOULD_NOT_LEAK",
              "aiModel": "gpt-4o-mini"
            }
            """;

        var sanitized = AppDiagnostics.SanitizeSettingsJson(raw);

        Assert.DoesNotContain("SECRET_PAYLOAD_SHOULD_NOT_LEAK", sanitized);
        Assert.Contains("***REDACTED***", sanitized);
        Assert.Contains("Alt+A", sanitized);
        Assert.Contains("gpt-4o-mini", sanitized);
    }
}
