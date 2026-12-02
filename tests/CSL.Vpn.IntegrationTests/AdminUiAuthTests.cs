using System.Net;
using CSL.Vpn.ControlPlane.AdminUi;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace CSL.Vpn.IntegrationTests;

public sealed class AdminUiAuthTests
{
    [Fact]
    public void Trusted_proxy_https_sets_secure_cookie_policy()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["RateLimiting:TrustedProxyIp"] = "10.254.100.251",
            })
            .Build();
        var context = new DefaultHttpContext();
        context.Connection.RemoteIpAddress = IPAddress.Parse("::ffff:10.254.100.251");
        context.Request.Headers["X-Forwarded-Proto"] = "https";

        Assert.True(AdminUiAuth.IsSecureRequest(context, configuration));
    }

    [Fact]
    public void Untrusted_forwarded_https_is_ignored()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["RateLimiting:TrustedProxyIp"] = "10.254.100.251",
            })
            .Build();
        var context = new DefaultHttpContext();
        context.Connection.RemoteIpAddress = IPAddress.Parse("203.0.113.20");
        context.Request.Headers["X-Forwarded-Proto"] = "https";

        Assert.False(AdminUiAuth.IsSecureRequest(context, configuration));
    }
}
