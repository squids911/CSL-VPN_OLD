using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using CslVpn.Shared.Contracts;
using CSL.Vpn.ControlPlane;
using CSL.Vpn.ControlPlane.Security;
using Npgsql;
using Microsoft.AspNetCore.Http;
using Xunit;

namespace CSL.Vpn.IntegrationTests;

/// <summary>
/// The SoftEther SecureNAT gateway occupies 10.255.0.1 inside the client pool
/// range. Migration 0002 must keep it out of the allocatable pool forever.
/// </summary>
[Collection(ApiCollection.Name)]
public sealed class AddressPoolTests(ApiFixture fixture)
{
    [Fact]
    public async Task Gateway_address_is_not_allocatable()
    {
        await using var dataSource = NpgsqlDataSource.Create(ApiFixture.ConnectionString);

        await using var gateway = dataSource.CreateCommand(
            "SELECT count(*) FROM address_pool WHERE address = '10.255.0.1'");
        Assert.Equal(0L, (long)(await gateway.ExecuteScalarAsync())!);

        // 1022 addresses from 0001 (10.255.0.1 - 10.255.3.254) minus the gateway.
        await using var total = dataSource.CreateCommand("SELECT count(*) FROM address_pool");
        Assert.Equal(1021L, (long)(await total.ExecuteScalarAsync())!);
    }

    [Fact]
    public async Task Enrollment_never_assigns_the_gateway_address()
    {
        using var client = fixture.CreateClient();

        const string networkPassword = "Pool-test-network-password-2026!";
        var (salt, hash) = NetworkPasswordService.CreateVerifier(networkPassword);
        await using (var settings = new NpgsqlDataSourceBuilder(ApiFixture.ConnectionString).Build())
        await using (var save = settings.CreateCommand("""
            INSERT INTO network_settings (id, password_salt, password_hash)
            VALUES (1, @salt, @hash)
            ON CONFLICT (id) DO UPDATE SET password_salt = EXCLUDED.password_salt,
                                           password_hash = EXCLUDED.password_hash
            """))
        {
            save.Parameters.AddWithValue("salt", salt);
            save.Parameters.AddWithValue("hash", hash);
            await save.ExecuteNonQueryAsync();
        }

        using var enrollResponse = await client.PostAsJsonAsync(
            "/enroll", new EnrollRequest(networkPassword, "pool-test", Guid.NewGuid()));
        enrollResponse.EnsureSuccessStatusCode();
        var enroll = await enrollResponse.Content.ReadFromJsonAsync<EnrollResponse>(
            new JsonSerializerOptions(JsonSerializerDefaults.Web));

        Assert.NotNull(enroll);
        Assert.NotEqual("10.255.0.1", enroll.Address);
        Assert.StartsWith("10.255.", enroll.Address);
    }
}

/// <summary>
/// The forwarded value must be a valid IP and is used only when the direct
/// peer matches the configured trusted proxy. The dedicated unit tests below
/// verify that an untrusted peer cannot choose its rate-limit partition.
/// </summary>
[Collection(ApiCollection.Name)]
public sealed class RateLimitingTests(ApiFixture fixture)
{
    [Fact]
    public async Task Enroll_is_rate_limited_per_client_ip()
    {
        using var isolatedFactory = fixture.WithWebHostBuilder(_ => { });
        using var client = isolatedFactory.CreateClient();
        HttpStatusCode lastStatus = default;
        var tooManyRequests = 0;
        string? rejectionBody = null;

        for (var attempt = 0; attempt < 31; attempt++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, "/enroll");
            request.Content = JsonContent.Create(new EnrollRequest("wrong-network-password", "rl", Guid.NewGuid()));
            using var response = await client.SendAsync(request);

            lastStatus = response.StatusCode;
            if (response.StatusCode == HttpStatusCode.TooManyRequests)
            {
                tooManyRequests++;
                rejectionBody = await response.Content.ReadAsStringAsync();
            }
        }

        Assert.Equal(1, tooManyRequests);
        Assert.Equal(HttpStatusCode.TooManyRequests, lastStatus);
        Assert.NotNull(rejectionBody);
        Assert.Contains("rate_limited", rejectionBody);
    }

    [Fact]
    public async Task Heartbeat_is_rate_limited_per_client_ip()
    {
        using var isolatedFactory = fixture.WithWebHostBuilder(_ => { });
        using var client = isolatedFactory.CreateClient();
        var tooManyRequests = 0;
        for (var attempt = 0; attempt < 121; attempt++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, "/session/heartbeat");
            request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", "wrong");
            using var response = await client.SendAsync(request);
            if (response.StatusCode == HttpStatusCode.TooManyRequests)
            {
                tooManyRequests++;
            }
        }

        Assert.Equal(1, tooManyRequests);
    }
}

/// <summary>Forwarded addresses are trusted only when the direct peer is the configured proxy.</summary>
public sealed class ForwardedIpTrustTests
{
    [Fact]
    public void Untrusted_peer_cannot_choose_rate_limit_partition_with_forwarded_header()
    {
        var context = new DefaultHttpContext();
        context.Connection.RemoteIpAddress = IPAddress.Parse("203.0.113.20");
        context.Request.Headers["X-Forwarded-For"] = "198.51.100.77";

        Assert.Equal("203.0.113.20", ClientIpPartitionKey.Get(context, "203.0.113.21"));
    }


    [Fact]
    public void Trusted_proxy_matches_ipv4_mapped_ipv6_peer_address()
    {
        var context = new DefaultHttpContext();
        context.Connection.RemoteIpAddress = IPAddress.Parse("::ffff:127.0.0.1");
        context.Request.Headers["X-Forwarded-For"] = "198.51.100.55";

        Assert.Equal("198.51.100.55", ClientIpPartitionKey.Get(context, "127.0.0.1"));
    }

    [Fact]
    public void Trusted_proxy_uses_last_valid_forwarded_hop()
    {
        var context = new DefaultHttpContext();
        context.Connection.RemoteIpAddress = IPAddress.Parse("127.0.0.1");
        context.Request.Headers["X-Forwarded-For"] = "192.0.2.10, 198.51.100.44";

        Assert.Equal("198.51.100.44", ClientIpPartitionKey.Get(context, "127.0.0.1"));
    }
}
