using System.Net;
using Homepage.Content;
using Homepage.Themes;
using Homepage.Web.Rendering;
using Microsoft.AspNetCore.Http;

namespace Homepage.Tests;

/// <summary>Regression tests for the issues found in the security review of 0.2.1.</summary>
public class SecurityUnitTests
{
    [Fact]
    public void ContentCannotContainFormsOrOverlays()
    {
        var md = new MarkdownRenderer();
        var html = md.ToHtml("""<form method="post" action="/admin/content/7/delete"><button style="position:fixed;top:0;left:0;width:100vw;height:100vh;opacity:0;z-index:9999">x</button><input name="a"></form> text""");
        Assert.DoesNotContain("<form", html);
        Assert.DoesNotContain("<button", html);
        Assert.DoesNotContain("<input", html);
        Assert.DoesNotContain("position", html);
        Assert.DoesNotContain("z-index", html);
        Assert.Contains("text", html);
        Assert.DoesNotContain("<form", md.SanitizeHtml("<form action='/admin/logout'><button>go</button></form>"));
    }

    [Theory]
    [InlineData(".a{background:url(/\\/evil.example/x.png)}")]
    [InlineData(".a{background:u\\72l(https://evil.example/x.png)}")]
    [InlineData(".a{background:image-set(\"https://evil.example/x.png\" 1x)}")]
    [InlineData(".a{background:-webkit-image-set(url(https://evil.example/x.png) 1x)}")]
    [InlineData("@im@import;port \"https://evil.example/x.css\";")]
    [InlineData("@im/**/port url(https://evil.example/x.css);")]
    [InlineData(".a{background:url( //evil.example/x.png )}")]
    [InlineData(".a{background:url('https://evil.example/x.png')}")]
    public void CustomCssCannotLoadFromOtherSites(string css)
    {
        var clean = ThemeTokens.SanitizeCustomCss(css);
        Assert.DoesNotContain("evil.example", clean.Contains("url(", StringComparison.OrdinalIgnoreCase) || clean.Contains("@import", StringComparison.OrdinalIgnoreCase) ? clean : "", StringComparison.Ordinal);
        Assert.DoesNotContain("image-set(", clean, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("@import", clean, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("\\", clean);
        Assert.False(System.Text.RegularExpressions.Regex.IsMatch(clean, @"url\(\s*['""]?\s*(https?:|//)", System.Text.RegularExpressions.RegexOptions.IgnoreCase), clean);
    }

    [Fact]
    public void CustomCssKeepsSitePathsAndDataImages()
    {
        var clean = ThemeTokens.SanitizeCustomCss(".a{background:url(/media/x.png)} .b{background:url(\"data:image/png;base64,AAAA\")} .c{color:red}");
        Assert.Contains("url(/media/x.png)", clean);
        Assert.Contains("data:image/png", clean);
        Assert.Contains("color:red", clean);
    }

    [Theory]
    [InlineData(null, null, false)]
    [InlineData("", null, false)]
    [InlineData("1", null, false)]
    [InlineData("true", null, true)]
    [InlineData("true", "true", false)]
    public void OnlyRealHtmxRequestsGetFragments(string? hxRequest, string? hxBoosted, bool fragment)
    {
        var ctx = new DefaultHttpContext();
        if (hxRequest is not null) ctx.Request.Headers["HX-Request"] = hxRequest;
        if (hxBoosted is not null) ctx.Request.Headers["HX-Boosted"] = hxBoosted;
        Assert.Equal(fragment, Html.IsFragmentRequest(ctx.Request));
    }

    [Fact]
    public void SignInLimiterCountsPerAccountNetworkAndFreesSuccesses()
    {
        var limiter = new SignInLimiter(TimeProvider.System);
        var ip = IPAddress.Parse("203.0.113.5");
        var ok = limiter.TryReserve("OTHER", ip)!;
        limiter.Succeeded(ok);                                                      // correct passwords do not count
        for (var i = 0; i < SignInLimiter.PerAccountAndNetwork; i++) Assert.NotNull(limiter.TryReserve("ADMIN", ip));
        Assert.Equal((5, 5), limiter.Failures("ADMIN", ip));
        Assert.Null(limiter.TryReserve("ADMIN", ip, out var r));                    // the network is blocked now…
        Assert.True(r!.Started);
        Assert.Equal(1, r.Level);
        Assert.Null(limiter.TryReserve("OTHER", ip));                               // …for every account
        Assert.NotNull(limiter.TryReserve("ADMIN", IPAddress.Parse("198.51.100.7"))); // the real admin elsewhere is not locked out
    }

    [Fact]
    public void RepeatOffendersAreBlockedLongerEachTime()
    {
        var time = new ShiftedTime(TimeSpan.Zero);
        var limiter = new SignInLimiter(time);
        var ip = IPAddress.Parse("203.0.113.9");
        void Hammer(int expectedLevel)
        {
            for (var i = 0; i < SignInLimiter.PerAccountAndNetwork; i++) Assert.NotNull(limiter.TryReserve("ADMIN", ip));
            Assert.Null(limiter.TryReserve("ADMIN", ip, out var r));
            Assert.True(r!.Started);
            Assert.Equal(expectedLevel, r.Level);
            Assert.InRange(r.Until - time.GetUtcNow(), SignInLimiter.BlockSteps[expectedLevel - 1] - TimeSpan.FromSeconds(5), SignInLimiter.BlockSteps[expectedLevel - 1]);
        }
        Hammer(1);
        time.By += TimeSpan.FromMinutes(14);
        Assert.Null(limiter.TryReserve("NEW", ip, out var during));                // still blocked, every account
        Assert.Equal((false, 2), (during!.Started, during.Refused));
        time.By += TimeSpan.FromMinutes(2);                                          // the 15 minutes are over: a fresh start…
        Hammer(2);                                                                   // …but the next block is longer (1 hour)
        time.By += TimeSpan.FromHours(1) + TimeSpan.FromMinutes(1);
        Hammer(3);                                                                   // 6 hours
        Assert.Single(limiter.Blocked());
        time.By += TimeSpan.FromHours(6) + SignInLimiter.Forgive + TimeSpan.FromMinutes(1);
        Hammer(1);                                                                   // quiet for a day: back to 15 minutes
        Assert.True(limiter.Unblock(SignInLimiter.Network(ip)));
        Assert.NotNull(limiter.TryReserve("ADMIN", ip));
    }

    [Fact]
    public void ManyNetworksGuessingOneAccountLimitOnlyThatAccount()
    {
        var limiter = new SignInLimiter(TimeProvider.System);
        for (var i = 0; i < SignInLimiter.PerAccount; i++) Assert.NotNull(limiter.TryReserve("ADMIN", IPAddress.Parse($"198.51.{i / 4}.{i % 4 + 1}")));
        Assert.Null(limiter.TryReserve("ADMIN", IPAddress.Parse("192.0.2.200"), out var r));
        Assert.Equal(0, r!.Level);
        Assert.NotNull(limiter.TryReserve("OTHER", IPAddress.Parse("192.0.2.200"))); // that network is not blocked
        Assert.Empty(limiter.Blocked());
    }

    private static readonly IReadOnlyList<System.Net.IPNetwork> CfNets = Cloudflare.Networks([]);

    private static DefaultHttpContext Request(string peer, string? cfIp = null, string? xff = null)
    {
        var ctx = new DefaultHttpContext();
        ctx.Connection.RemoteIpAddress = IPAddress.Parse(peer);
        if (cfIp is not null) ctx.Request.Headers["CF-Connecting-IP"] = cfIp;
        if (xff is not null) ctx.Request.Headers["X-Forwarded-For"] = xff;
        return ctx;
    }

    /// <summary>The installer's forwarded-headers setup (Site:ForwardedHeaders:Enabled, loopback proxies trusted), then Cloudflare.</summary>
    private static async Task<IPAddress?> ThroughLocalProxy(DefaultHttpContext ctx, bool tunnel = false)
    {
        var options = new Microsoft.AspNetCore.Builder.ForwardedHeadersOptions
        {
            ForwardedHeaders = Microsoft.AspNetCore.HttpOverrides.ForwardedHeaders.XForwardedFor | Microsoft.AspNetCore.HttpOverrides.ForwardedHeaders.XForwardedProto,
        };
        var mw = new Microsoft.AspNetCore.HttpOverrides.ForwardedHeadersMiddleware(c => { Cloudflare.Apply(c, CfNets, tunnel); return Task.CompletedTask; },
            Microsoft.Extensions.Logging.Abstractions.NullLoggerFactory.Instance, Microsoft.Extensions.Options.Options.Create(options));
        await mw.Invoke(ctx);
        return ctx.Connection.RemoteIpAddress;
    }

    [Fact]
    public async Task VisitorAddressComesFromCloudflare()
    {
        // Cloudflare connects to the server itself
        var direct = Request("172.70.1.2", cfIp: "203.0.113.50");
        Assert.True(Cloudflare.Apply(direct, CfNets, tunnel: false));
        Assert.Equal(IPAddress.Parse("203.0.113.50"), direct.Connection.RemoteIpAddress);
        Assert.True(Cloudflare.Apply(Request("2606:4700::1", cfIp: "2001:db8::7"), CfNets, false));
        // Cloudflare → Caddy or nginx on this machine → the app (the proxy reports Cloudflare's address)
        Assert.Equal(IPAddress.Parse("203.0.113.51"), await ThroughLocalProxy(Request("127.0.0.1", cfIp: "203.0.113.51", xff: "162.158.10.20")));
        Assert.Equal(IPAddress.Parse("203.0.113.52"), await ThroughLocalProxy(Request("127.0.0.1", cfIp: "203.0.113.52", xff: "203.0.113.52, 162.158.10.20"))); // nginx appends
        // someone else cannot make up the header: not from Cloudflare, nothing changes
        var spoof = Request("198.51.100.66", cfIp: "203.0.113.99");
        Assert.False(Cloudflare.Apply(spoof, CfNets, false));
        Assert.Equal(IPAddress.Parse("198.51.100.66"), spoof.Connection.RemoteIpAddress);
        Assert.Equal(IPAddress.Parse("198.51.100.66"), await ThroughLocalProxy(Request("127.0.0.1", cfIp: "203.0.113.99", xff: "198.51.100.66")));
        // from Cloudflare without the header, or with something that is not one address: Cloudflare's address stays
        Assert.False(Cloudflare.Apply(Request("172.70.1.2"), CfNets, false));
        Assert.False(Cloudflare.Apply(Request("172.70.1.2", cfIp: "203.0.113.5, 10.0.0.1"), CfNets, false));
        // a Cloudflare Tunnel: cloudflared on this machine; only trusted when the tunnel setting says so
        Assert.False(Cloudflare.Apply(Request("127.0.0.1", cfIp: "203.0.113.53"), CfNets, tunnel: false));
        var viaTunnel = Request("::1", cfIp: "203.0.113.53");
        Assert.True(Cloudflare.Apply(viaTunnel, CfNets, tunnel: true));
        Assert.Equal(IPAddress.Parse("203.0.113.53"), viaTunnel.Connection.RemoteIpAddress);
        Assert.Equal(IPAddress.Parse("203.0.113.54"), await ThroughLocalProxy(Request("127.0.0.1", cfIp: "203.0.113.54"), tunnel: true));
        // the visitor's address is what the limits count
        Assert.Equal("203.0.113.50", SignInLimiter.Network(direct.Connection.RemoteIpAddress));
    }

    [Fact]
    public void CloudflareAddressesAreKnown()
    {
        var nets = Cloudflare.Networks([]);
        Assert.True(Cloudflare.IsCloudflare(IPAddress.Parse("172.70.1.2"), nets));
        Assert.True(Cloudflare.IsCloudflare(IPAddress.Parse("::ffff:162.158.3.4"), nets));
        Assert.True(Cloudflare.IsCloudflare(IPAddress.Parse("2a06:98c1::1"), nets));
        Assert.False(Cloudflare.IsCloudflare(IPAddress.Parse("203.0.113.5"), nets));
        Assert.False(Cloudflare.IsCloudflare(IPAddress.Loopback, nets));
        Assert.True(Cloudflare.IsCloudflare(IPAddress.Parse("10.1.2.3"), Cloudflare.Networks(["10.0.0.0/8"])));
    }

    [Fact]
    public void IPv6ClientsCountPer64()
    {
        Assert.Equal(SignInLimiter.Network(IPAddress.Parse("2001:db8:1:2:aaaa::1")), SignInLimiter.Network(IPAddress.Parse("2001:db8:1:2:ffff::9")));
        Assert.NotEqual(SignInLimiter.Network(IPAddress.Parse("2001:db8:1:2::1")), SignInLimiter.Network(IPAddress.Parse("2001:db8:1:3::1")));
        Assert.Equal("192.0.2.1", SignInLimiter.Network(IPAddress.Parse("::ffff:192.0.2.1")));
    }
}
