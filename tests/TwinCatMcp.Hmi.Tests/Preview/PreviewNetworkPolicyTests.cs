using TwinCatMcp.Hmi.Preview;

namespace TwinCatMcp.Hmi.Tests.Preview;

public sealed class PreviewNetworkPolicyTests
{
    [Theory]
    [InlineData("http://127.0.0.1:3004/engineering.html")]
    [InlineData("https://localhost/x.js")]
    [InlineData("http://LOCALHOST:81/")]
    [InlineData("http://[::1]:3004/")]
    [InlineData("ws://127.0.0.1:3004/")]
    [InlineData("wss://localhost:3005/")]
    [InlineData("data:image/png;base64,AAAA")]
    [InlineData("blob:http://127.0.0.1:3004/1234")]
    [InlineData("about:blank")]
    public void Loopback_IsAllowed(string url) => Assert.Null(PreviewNetworkPolicy.Check(url));

    [Theory]
    [InlineData("http://example.invalid/x.js")]
    [InlineData("http://10.0.0.1/x")]
    [InlineData("http://127.0.0.2/")]
    [InlineData("http://127.0.0.1.nip.io/")]
    [InlineData("http://localhost.example.com/")]
    [InlineData("http://127.0.0.1@evil.example/")]
    [InlineData("ws://192.168.1.10:3003/")]
    [InlineData("file:///C:/Windows/win.ini")]
    [InlineData("chrome-extension://abc/x.js")]
    [InlineData("ftp://127.0.0.1/")]
    [InlineData("")]
    [InlineData("not a url")]
    public void EverythingElse_IsBlocked(string url) => Assert.NotNull(PreviewNetworkPolicy.Check(url));

    [Fact]
    public void PageOrigin_IsLowercaseAuthority_ForLoopbackHttpOnly()
    {
        Assert.Equal("http://127.0.0.1:3004", PreviewNetworkPolicy.GetPageOrigin("http://127.0.0.1:3004/engineering.html?TargetPartial=Desktop.view"));
        Assert.Equal("http://localhost:81", PreviewNetworkPolicy.GetPageOrigin("http://LocalHost:81/a"));
        Assert.Throws<ArgumentException>(() => PreviewNetworkPolicy.GetPageOrigin("http://10.0.0.1/"));
        Assert.Throws<ArgumentException>(() => PreviewNetworkPolicy.GetPageOrigin("ws://127.0.0.1/"));
        Assert.Throws<ArgumentException>(() => PreviewNetworkPolicy.GetPageOrigin("about:blank"));
    }

    [Fact]
    public async Task Connection_RefusesNonLoopbackEndpoints()
    {
        await Assert.ThrowsAsync<ArgumentException>(() => CdpConnection.ConnectAsync(new Uri("ws://10.0.0.1:9222/devtools/browser/x")));
        await Assert.ThrowsAsync<ArgumentException>(() => CdpConnection.ConnectAsync(new Uri("http://127.0.0.1:9222/")));
    }

    [Fact]
    public void Viewport_IsValidated()
    {
        new PreviewViewport(1366, 768).Validate();
        Assert.Throws<ArgumentOutOfRangeException>(() => new PreviewViewport(0, 768).Validate());
        Assert.Throws<ArgumentOutOfRangeException>(() => new PreviewViewport(100, 100, 0).Validate());
    }

    [Fact]
    public void LocateBrowser_HonoursAMissingConfiguredPath()
        => Assert.Null(HmiPreviewBrowser.LocateBrowser(@"C:\does\not\exist\msedge.exe"));
}
