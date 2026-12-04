namespace Jietu.Tests;

public sealed class VaultBridgeProtocolTests
{
    [Theory]
    [InlineData("https://github.com", "https://github.com/login", true)]
    [InlineData("https://github.com", "https://api.github.com/repos", true)]   // 子域
    [InlineData("https://github.com", "https://notgithub.com", false)]         // 前缀伪造
    [InlineData("https://www.example.com", "http://example.com/whatever", true)] // www. 前缀等价 + 忽略协议
    [InlineData("http://x.test:8080", "http://x.test/", true)]                 // 忽略端口
    [InlineData("", "https://a.com", false)]
    [InlineData("https://a.com", "", false)]
    [InlineData("example.com", "https://example.com/signin", true)]            // 用户手存的裸域名
    [InlineData("localhost:3000/login", "http://localhost:8080/signin", true)] // 裸主机+端口
    [InlineData("example.com", "https://evilexample.com", false)]
    public void UrlMatches_MatchesHostWithSubdomainSuffix(string entryUrl, string requestUrl, bool expected)
    {
        Assert.Equal(expected, VaultBridgeProtocol.UrlMatches(entryUrl, requestUrl));
    }

    [Theory]
    [InlineData("https://example.com", "http://www.example.com/login", true)]
    [InlineData("https://github.com", "https://api.github.com/login", false)]
    [InlineData("localhost:3000", "http://localhost:3000/login", true)]
    [InlineData("", "https://example.com", false)]
    public void ExactHostMatches_RejectsSubdomainReuse(string entryUrl, string requestUrl, bool expected)
    {
        Assert.Equal(expected, VaultBridgeProtocol.ExactHostMatches(entryUrl, requestUrl));
    }

    [Fact]
    public void ToBridgeLogin_IncludesLiveTotpWhenConfigured()
    {
        var at = DateTimeOffset.FromUnixTimeSeconds(59);
        var entry = new VaultEntry
        {
            Title = "GitHub",
            Username = "alice",
            Password = "pw",
            Url = "https://github.com",
            TotpSecret = "GEZDGNBVGY3TQOJQGEZDGNBVGY3TQOJQ", // RFC 6238 SHA1 测试密钥 ("12345678901234567890")
        };

        var login = VaultBridge.ToBridgeLogin(entry, at);

        Assert.Equal("94287082"[^6..], login.TotpCode);
        Assert.Equal(1, login.TotpRemainingSeconds);
    }

    [Fact]
    public void ToBridgeLogin_WithoutTotp_LeavesTotpNull()
    {
        var entry = new VaultEntry
        {
            Title = "Example",
            Username = "bob",
            Password = "pw",
            Url = "https://example.com",
            TotpSecret = "",
        };

        var login = VaultBridge.ToBridgeLogin(entry);

        Assert.Null(login.TotpCode);
        Assert.Null(login.TotpRemainingSeconds);
    }
}
