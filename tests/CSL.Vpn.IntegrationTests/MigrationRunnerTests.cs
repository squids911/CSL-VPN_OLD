using Microsoft.Extensions.Logging.Abstractions;
using CSL.Vpn.ControlPlane;
using Npgsql;
using Xunit;

namespace CSL.Vpn.IntegrationTests;

/// <summary>
/// The API applies embedded migrations at startup. Against the reset schema
/// the fixture provides, the host must have run the full chain and recorded
/// every migration exactly once.
/// </summary>
[Collection(ApiCollection.Name)]
public sealed class MigrationRunnerTests(ApiFixture fixture)
{

    [Fact]
    public async Task Concurrent_migration_runs_are_serialized_and_idempotent()
    {
        await using var first = NpgsqlDataSource.Create(ApiFixture.ConnectionString);
        await using var second = NpgsqlDataSource.Create(ApiFixture.ConnectionString);

        await Task.WhenAll(
            MigrationRunner.ApplyAsync(first, NullLogger.Instance),
            MigrationRunner.ApplyAsync(second, NullLogger.Instance));

        await using var command = first.CreateCommand(
            "SELECT name, count(*) FROM schema_migrations GROUP BY name ORDER BY name");
        await using var reader = await command.ExecuteReaderAsync();
        var rows = new List<(string Name, long Count)>();
        while (await reader.ReadAsync())
        {
            rows.Add((reader.GetString(0), reader.GetInt64(1)));
        }

        Assert.Equal(new[]
        {
            ("0001_initial.sql", 1L),
            ("0002_exclude_gateway.sql", 1L),
            ("0003_device_ip_binding.sql", 1L),
            ("0004_device_display_name_unique.sql", 1L),
            ("0005_network_password.sql", 1L),
            ("0006_device_revocation_reason.sql", 1L),
            ("0007_drop_enrollment_codes.sql", 1L),
        }, rows);
    }

    [Fact]
    public async Task All_embedded_migrations_are_applied_and_recorded()
    {
        // Touch the factory so the host (and its MigrationRunner) has started.
        _ = fixture.Services;

        await using var dataSource = NpgsqlDataSource.Create(ApiFixture.ConnectionString);
        await using var command = dataSource.CreateCommand("SELECT name FROM schema_migrations ORDER BY name");

        var applied = new List<string>();
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            applied.Add(reader.GetString(0));
        }

        Assert.Equal(new[] { "0001_initial.sql", "0002_exclude_gateway.sql", "0003_device_ip_binding.sql", "0004_device_display_name_unique.sql", "0005_network_password.sql", "0006_device_revocation_reason.sql", "0007_drop_enrollment_codes.sql" }, applied);
    }
}
