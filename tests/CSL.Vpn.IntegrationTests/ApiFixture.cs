using System.Net;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Xunit;

namespace CSL.Vpn.IntegrationTests;

/// <summary>
/// Hosts the real control-plane API against a real PostgreSQL (the CI service
/// container). Applies the production bootstrap migration to a fresh schema.
/// </summary>
public sealed class ApiFixture : WebApplicationFactory<Program>, IAsyncLifetime
{
    public const string AdminKey = "integration-test-admin-key";

    public const string RadiusSecret = "integration-test-radius-secret";

    private const string DefaultConnectionString =
        "Host=localhost;Port=5432;Database=cslvpn_test;Username=postgres;Password=postgres;Timeout=5;Command Timeout=15";

    public static string ConnectionString =>
        Environment.GetEnvironmentVariable("CSLVPN_TEST_DB") ?? DefaultConnectionString;

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.ConfigureServices(services =>
            services.AddSingleton<IStartupFilter, TestRemoteIpStartupFilter>());

        builder.ConfigureAppConfiguration((_, configuration) =>
        {
            configuration.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:Postgres"] = ConnectionString,
                ["AdminApiKey"] = AdminKey,
                ["Radius:SharedSecret"] = RadiusSecret,
                ["Radius:Port"] = "0",
                ["RateLimiting:TrustedProxyIp"] = "127.0.0.1",
            });
        });
    }

    /// <summary>
    /// Resets the schema. Migrations themselves are applied by the API's
    /// MigrationRunner when the host starts (first CreateClient), which is
    /// exactly the path under test.
    /// </summary>
    public async Task InitializeAsync()
    {
        await using var dataSource = NpgsqlDataSource.Create(ConnectionString);
        await using var reset = dataSource.CreateCommand("DROP SCHEMA public CASCADE; CREATE SCHEMA public;");
        await reset.ExecuteNonQueryAsync();
    }

    async Task IAsyncLifetime.DisposeAsync()
    {
        await base.DisposeAsync();
    }
}


/// <summary>
/// TestServer does not provide a real TCP peer address. Give integration
/// requests a deterministic loopback peer so the trusted-proxy rate-limit
/// behavior can be exercised end-to-end.
/// </summary>
internal sealed class TestRemoteIpStartupFilter : IStartupFilter
{
    public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) =>
        app =>
        {
            app.Use(async (context, nextMiddleware) =>
            {
                context.Connection.RemoteIpAddress = IPAddress.Loopback;
                await nextMiddleware();
            });
            next(app);
        };
}
