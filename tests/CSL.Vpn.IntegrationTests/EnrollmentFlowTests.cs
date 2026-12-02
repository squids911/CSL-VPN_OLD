using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using CslVpn.Shared.Contracts;
using CSL.Vpn.ControlPlane;
using CSL.Vpn.ControlPlane.Security;
using Npgsql;
using Xunit;

namespace CSL.Vpn.IntegrationTests;

/// <summary>Automatic password-authorized enrollment and device lifecycle against PostgreSQL.</summary>
[Collection(ApiCollection.Name)]
public sealed class EnrollmentFlowTests(ApiFixture fixture)
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private const string NetworkPassword = "Integration-network-password-2026!";

    [Fact]
    public async Task Full_enrollment_lifecycle()
    {
        using var client = fixture.CreateClient();
        await EnsureNetworkPasswordAsync();

        using (var badEnroll = await client.PostAsJsonAsync(
            "/enroll", new EnrollRequest("wrong-network-password", "bad", Guid.NewGuid()), JsonOptions))
        {
            Assert.Equal(HttpStatusCode.Forbidden, badEnroll.StatusCode);
        }

        var deviceId = Guid.NewGuid();
        var enroll = await PostAsync<EnrollResponse>(
            client, "/enroll", new EnrollRequest(NetworkPassword, "integration-test", deviceId));
        Assert.Equal(deviceId, enroll.DeviceId);
        Assert.StartsWith("10.255.", enroll.Address);
        Assert.False(string.IsNullOrWhiteSpace(enroll.Credential));

        var first = await PostWithBearerAsync<HeartbeatResponse>(client, "/session/heartbeat", enroll.Credential);
        var second = await PostWithBearerAsync<HeartbeatResponse>(client, "/session/heartbeat", enroll.Credential);
        Assert.Equal(first.SessionId, second.SessionId);
        Assert.Equal(enroll.Address, second.Address);

        using var wrongCredential = await client.SendAsync(
            BearerRequest(HttpMethod.Post, "/session/heartbeat", "wrong-token"));
        Assert.Equal(HttpStatusCode.Unauthorized, wrongCredential.StatusCode);

        using var revoke = await client.SendAsync(
            AdminRequest(HttpMethod.Post, $"/admin/devices/{deviceId}/revoke"));
        Assert.True(revoke.IsSuccessStatusCode);

        using var afterRevoke = await client.SendAsync(
            BearerRequest(HttpMethod.Post, "/session/heartbeat", enroll.Credential));
        Assert.Equal(HttpStatusCode.Unauthorized, afterRevoke.StatusCode);
        var revokeError = await afterRevoke.Content.ReadFromJsonAsync<ErrorResponse>(JsonOptions);
        Assert.Equal("device_revoked", revokeError?.Error);

        using var revokedEnroll = await client.PostAsJsonAsync(
            "/enroll", new EnrollRequest(NetworkPassword, "integration-test", deviceId), JsonOptions);
        Assert.Equal(HttpStatusCode.Forbidden, revokedEnroll.StatusCode);
    }

    [Fact]
    public async Task Concurrent_heartbeat_and_revocation_never_leave_an_active_session()
    {
        using var client = fixture.CreateClient();
        await EnsureNetworkPasswordAsync();
        var deviceId = Guid.NewGuid();
        var enroll = await PostAsync<EnrollResponse>(
            client, "/enroll", new EnrollRequest(NetworkPassword, "revoke-race", deviceId));

        using var heartbeat = BearerRequest(HttpMethod.Post, "/session/heartbeat", enroll.Credential);
        using var revoke = AdminRequest(HttpMethod.Post, $"/admin/devices/{deviceId}/revoke");

        var heartbeatTask = client.SendAsync(heartbeat);
        var revokeTask = client.SendAsync(revoke);
        using var heartbeatResponse = await heartbeatTask;
        using var revokeResponse = await revokeTask;

        Assert.Contains(heartbeatResponse.StatusCode, new[] { HttpStatusCode.OK, HttpStatusCode.Unauthorized });
        Assert.True(revokeResponse.IsSuccessStatusCode);

        await using var dataSource = NpgsqlDataSource.Create(ApiFixture.ConnectionString);
        await using var command = dataSource.CreateCommand("""
            SELECT d.revoked_at IS NOT NULL,
                   (SELECT count(*) FROM sessions s
                    WHERE s.device_id = d.id AND s.ended_at IS NULL)
            FROM devices d WHERE d.id = @id
            """);
        command.Parameters.AddWithValue("id", deviceId);
        await using var reader = await command.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync());
        Assert.True(reader.GetBoolean(0));
        Assert.Equal(0L, reader.GetInt64(1));
    }


    [Fact]
    public async Task Concurrent_heartbeat_and_revocation_never_leave_an_active_session()
    {
        using var client = fixture.CreateClient();
        var deviceId = Guid.NewGuid();
        var enroll = await PostAsync<EnrollResponse>(
            client, "/enroll",
            new EnrollRequest(await CreateCodeAsync(client), "revoke-race", deviceId));

        using var heartbeat = BearerRequest(HttpMethod.Post, "/session/heartbeat", enroll.Credential);
        using var revoke = AdminRequest(HttpMethod.Post, $"/admin/devices/{deviceId}/revoke");

        var heartbeatTask = client.SendAsync(heartbeat);
        var revokeTask = client.SendAsync(revoke);
        using var heartbeatResponse = await heartbeatTask;
        using var revokeResponse = await revokeTask;

        Assert.Contains(heartbeatResponse.StatusCode, new[] { HttpStatusCode.OK, HttpStatusCode.Unauthorized });
        Assert.True(revokeResponse.IsSuccessStatusCode);

        await using var dataSource = NpgsqlDataSource.Create(ApiFixture.ConnectionString);
        await using var command = dataSource.CreateCommand("""
            SELECT d.revoked_at IS NOT NULL,
                   (SELECT count(*) FROM sessions s
                    WHERE s.device_id = d.id AND s.ended_at IS NULL)
            FROM devices d WHERE d.id = @id
            """);
        command.Parameters.AddWithValue("id", deviceId);
        await using var reader = await command.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync());
        Assert.True(reader.GetBoolean(0));
        Assert.Equal(0L, reader.GetInt64(1));
    }

    [Fact]
    public async Task Two_devices_get_distinct_addresses()
    {
        using var client = fixture.CreateClient();
        await EnsureNetworkPasswordAsync();

        var first = await PostAsync<EnrollResponse>(
            client, "/enroll", new EnrollRequest(NetworkPassword, "device-a", Guid.NewGuid()));
        var second = await PostAsync<EnrollResponse>(
            client, "/enroll", new EnrollRequest(NetworkPassword, "device-b", Guid.NewGuid()));

        Assert.NotEqual(first.Address, second.Address);
    }

    [Fact]
    public async Task Rotating_network_password_does_not_disconnect_existing_devices()
    {
        using var client = fixture.CreateClient();
        const string firstPassword = "First-network-password-2026!";
        const string secondPassword = "Second-network-password-2026!";
        await SetNetworkPasswordAsync(firstPassword);

        var existing = await PostAsync<EnrollResponse>(
            client, "/enroll", new EnrollRequest(firstPassword, "password-rotation-existing", Guid.NewGuid()));

        await SetNetworkPasswordAsync(secondPassword);

        var heartbeat = await PostWithBearerAsync<HeartbeatResponse>(
            client, "/session/heartbeat", existing.Credential);
        Assert.Equal(existing.Address, heartbeat.Address);

        using var oldPassword = await client.PostAsJsonAsync(
            "/enroll", new EnrollRequest(firstPassword, "old-password-device", Guid.NewGuid()), JsonOptions);
        Assert.Equal(HttpStatusCode.Forbidden, oldPassword.StatusCode);

        var newDevice = await PostAsync<EnrollResponse>(
            client, "/enroll", new EnrollRequest(secondPassword, "new-password-device", Guid.NewGuid()));
        Assert.NotEqual(existing.Address, newDevice.Address);
    }

    [Fact]
    public async Task Expired_device_can_reenroll_after_its_old_address_is_reassigned()
    {
        using var client = fixture.CreateClient();
        await EnsureNetworkPasswordAsync();
        var deviceId = Guid.NewGuid();

        var initial = await PostAsync<EnrollResponse>(
            client, "/enroll", new EnrollRequest(NetworkPassword, "expired-device", deviceId));

        await using var dataSource = NpgsqlDataSource.Create(ApiFixture.ConnectionString);
        await using (var expire = dataSource.CreateCommand("""
            UPDATE devices SET last_seen_at = now() - interval '15 days' WHERE id = @id
            """))
        {
            expire.Parameters.AddWithValue("id", deviceId);
            await expire.ExecuteNonQueryAsync();
        }

        var revoked = await DeviceMaintenance.RevokeExpiredDevicesAsync(
            dataSource, TimeSpan.FromDays(14), CancellationToken.None);
        Assert.Equal(1, revoked);

        var replacement = await PostAsync<EnrollResponse>(
            client, "/enroll", new EnrollRequest(NetworkPassword, "replacement-device", Guid.NewGuid()));
        Assert.Equal(initial.Address, replacement.Address);

        using var expiredHeartbeat = await client.SendAsync(
            BearerRequest(HttpMethod.Post, "/session/heartbeat", initial.Credential));
        Assert.Equal(HttpStatusCode.Unauthorized, expiredHeartbeat.StatusCode);
        var expiredError = await expiredHeartbeat.Content.ReadFromJsonAsync<ErrorResponse>(JsonOptions);
        Assert.Equal("device_expired", expiredError?.Error);

        var renewed = await PostAsync<EnrollResponse>(
            client, "/enroll", new EnrollRequest(NetworkPassword, "expired-device", deviceId));
        Assert.NotEqual(initial.Address, renewed.Address);

        var heartbeat = await PostWithBearerAsync<HeartbeatResponse>(
            client, "/session/heartbeat", renewed.Credential);
        Assert.Equal(renewed.Address, heartbeat.Address);
    }

    [Fact]
    public async Task Administrator_can_make_an_expired_device_permanently_revoked()
    {
        using var client = fixture.CreateClient();
        await EnsureNetworkPasswordAsync();
        var deviceId = Guid.NewGuid();
        await PostAsync<EnrollResponse>(
            client, "/enroll", new EnrollRequest(NetworkPassword, "expired-then-blocked", deviceId));

        await using var dataSource = NpgsqlDataSource.Create(ApiFixture.ConnectionString);
        await using (var expire = dataSource.CreateCommand("""
            UPDATE devices SET last_seen_at = now() - interval '15 days' WHERE id = @id
            """))
        {
            expire.Parameters.AddWithValue("id", deviceId);
            await expire.ExecuteNonQueryAsync();
        }
        await DeviceMaintenance.RevokeExpiredDevicesAsync(dataSource, TimeSpan.FromDays(14), CancellationToken.None);

        using var block = await client.SendAsync(
            AdminRequest(HttpMethod.Post, $"/admin/devices/{deviceId}/revoke"));
        Assert.True(block.IsSuccessStatusCode);

        using var enroll = await client.PostAsJsonAsync(
            "/enroll", new EnrollRequest(NetworkPassword, "expired-then-blocked", deviceId), JsonOptions);
        Assert.Equal(HttpStatusCode.Forbidden, enroll.StatusCode);
        var error = await enroll.Content.ReadFromJsonAsync<ErrorResponse>(JsonOptions);
        Assert.Equal("device_revoked", error?.Error);
    }

    [Fact]
    public async Task Reenroll_with_preserved_identity_keeps_address_and_rotates_credential()
    {
        using var client = fixture.CreateClient();
        await EnsureNetworkPasswordAsync();
        var deviceId = Guid.NewGuid();

        var initial = await PostAsync<EnrollResponse>(
            client, "/enroll", new EnrollRequest(NetworkPassword, "device-c", deviceId));

        await using (var dataSource = NpgsqlDataSource.Create(ApiFixture.ConnectionString))
        await using (var rename = dataSource.CreateCommand(
            "UPDATE devices SET display_name = 'operator-renamed-device' WHERE id = @id"))
        {
            rename.Parameters.AddWithValue("id", deviceId);
            await rename.ExecuteNonQueryAsync();
        }

        var renewed = await PostAsync<EnrollResponse>(
            client, "/enroll", new EnrollRequest(NetworkPassword, "device-c", deviceId));

        Assert.Equal(initial.Address, renewed.Address);
        Assert.Equal("operator-renamed-device", renewed.DisplayName);
        Assert.NotEqual(initial.Credential, renewed.Credential);

        using var oldCredential = await client.SendAsync(
            BearerRequest(HttpMethod.Post, "/session/heartbeat", initial.Credential));
        Assert.Equal(HttpStatusCode.Unauthorized, oldCredential.StatusCode);
    }

    private static Task EnsureNetworkPasswordAsync() => SetNetworkPasswordAsync(NetworkPassword);

    private static async Task SetNetworkPasswordAsync(string password)
    {
        await using var dataSource = NpgsqlDataSource.Create(ApiFixture.ConnectionString);
        var (salt, hash) = NetworkPasswordService.CreateVerifier(password);
        await using var command = dataSource.CreateCommand("""
            INSERT INTO network_settings (id, password_salt, password_hash)
            VALUES (1, @salt, @hash)
            ON CONFLICT (id) DO UPDATE SET password_salt = EXCLUDED.password_salt,
                                           password_hash = EXCLUDED.password_hash,
                                           password_updated_at = now()
            """);
        command.Parameters.AddWithValue("salt", salt);
        command.Parameters.AddWithValue("hash", hash);
        await command.ExecuteNonQueryAsync();
    }

    private static async Task<T> PostAsync<T>(HttpClient client, string path, object body)
    {
        using var response = await client.PostAsJsonAsync(path, body, JsonOptions);
        response.EnsureSuccessStatusCode();
        var value = await response.Content.ReadFromJsonAsync<T>(JsonOptions);
        return value ?? throw new InvalidOperationException("Empty response body.");
    }

    private static async Task<T> PostWithBearerAsync<T>(HttpClient client, string path, string credential)
    {
        using var response = await client.SendAsync(BearerRequest(HttpMethod.Post, path, credential));
        response.EnsureSuccessStatusCode();
        var value = await response.Content.ReadFromJsonAsync<T>(JsonOptions);
        return value ?? throw new InvalidOperationException("Empty response body.");
    }

    private static HttpRequestMessage AdminRequest(HttpMethod method, string path)
    {
        var request = new HttpRequestMessage(method, path);
        request.Headers.Add("X-Admin-Key", ApiFixture.AdminKey);
        return request;
    }

    private static HttpRequestMessage BearerRequest(HttpMethod method, string path, string credential)
    {
        var request = new HttpRequestMessage(method, path);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", credential);
        return request;
    }
}
