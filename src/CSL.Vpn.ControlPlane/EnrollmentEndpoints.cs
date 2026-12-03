using CSL.Vpn.ControlPlane.Security;
using CslVpn.Shared.Contracts;
using Npgsql;

namespace CSL.Vpn.ControlPlane;

/// <summary>
/// POST /enroll — automatic password-authorized device enrollment.
/// The shared network password is checked against a PBKDF2 verifier; device
/// credentials are generated per device and stored only as hashes.
/// </summary>
public static class EnrollmentEndpoints
{
    private const string DisplayNameConstraint = "devices_display_name_lower_uq";

    public static void MapEnrollmentEndpoints(this WebApplication app)
    {
        app.MapPost("/enroll", EnrollAsync).RequireRateLimiting("enrollment");
    }

    private static async Task<IResult> EnrollAsync(
        EnrollRequest request,
        NpgsqlDataSource dataSource,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrEmpty(request.NetworkPassword) || request.NetworkPassword.Length > 256)
            return Error("invalid_network_password", StatusCodes.Status403Forbidden);

        var displayName = (request.DisplayName ?? string.Empty).Trim();
        if (displayName.Length is 0 or > 100)
            return Error("invalid_display_name");

        if (request.DeviceId == Guid.Empty)
            return Error("invalid_device_id");

        // Fetch only the verifier. Never log or persist the submitted password.
        byte[] salt;
        byte[] passwordHash;
        await using (var settings = dataSource.CreateCommand(
            "SELECT password_salt, password_hash FROM network_settings WHERE id = 1"))
        await using (var reader = await settings.ExecuteReaderAsync(cancellationToken))
        {
            if (!await reader.ReadAsync(cancellationToken))
                return Error("network_not_configured", StatusCodes.Status503ServiceUnavailable);
            salt = reader.GetFieldValue<byte[]>(0);
            passwordHash = reader.GetFieldValue<byte[]>(1);
        }

        if (!NetworkPasswordService.Verify(request.NetworkPassword, salt, passwordHash))
            return Error("invalid_network_password", StatusCodes.Status403Forbidden);

        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);

        try
        {
            // Create a new device, preserve an active identity, or reactivate
            // an identity that the 14-day sweeper expired. Administrator
            // revocations are never eligible for automatic re-enrollment.
            var deviceId = request.DeviceId;
            var exists = false;
            var effectiveDisplayName = displayName;
            DateTimeOffset? revokedAt = null;
            string? revocationReason = null;
            await using (var lookup = new NpgsqlCommand(
                "SELECT revoked_at, revocation_reason, display_name FROM devices WHERE id = @id FOR UPDATE", connection, transaction))
            {
                lookup.Parameters.AddWithValue("id", deviceId);
                await using var reader = await lookup.ExecuteReaderAsync(cancellationToken);
                if (await reader.ReadAsync(cancellationToken))
                {
                    exists = true;
                    revokedAt = await reader.IsDBNullAsync(0, cancellationToken)
                        ? null
                        : reader.GetFieldValue<DateTimeOffset>(0);
                    revocationReason = await reader.IsDBNullAsync(1, cancellationToken)
                        ? null
                        : reader.GetString(1);
                    effectiveDisplayName = reader.GetString(2);
                }
            }

            if (!exists)
            {
                await InsertDeviceAsync(connection, transaction, deviceId, displayName, cancellationToken);
            }
            else if (revokedAt is not null)
            {
                if (revocationReason != "inactive")
                {
                    return Error("device_revoked", StatusCodes.Status403Forbidden);
                }

                await using var reactivate = new NpgsqlCommand("""
                    UPDATE devices
                    SET enrolled_at = now(),
                        last_seen_at = NULL,
                        revoked_at = NULL,
                        revocation_reason = NULL
                    WHERE id = @id
                    """, connection, transaction);
                reactivate.Parameters.AddWithValue("id", deviceId);
                await reactivate.ExecuteNonQueryAsync(cancellationToken);
            }
            else
            {
                await using var rename = new NpgsqlCommand(
                    "UPDATE devices SET enrolled_at = now(), last_seen_at = now() WHERE id = @id",
                    connection, transaction);
                rename.Parameters.AddWithValue("id", deviceId);
                await rename.ExecuteNonQueryAsync(cancellationToken);
            }

            // Any enrollment lifecycle transition invalidates prior policy readiness.
            // RADIUS stays closed until SoftEther ACLs for this identity/address are reconciled.
            await ExecuteForDeviceAsync(connection, transaction,
                "UPDATE devices SET vpn_policy_synced_at = NULL WHERE id = @id",
                deviceId, cancellationToken);

            var address = await GetReservedAddressAsync(connection, transaction, deviceId, cancellationToken)
                ?? await AllocateAddressAsync(connection, transaction, deviceId, cancellationToken);
            if (address is null)
                return Error("pool_exhausted", StatusCodes.Status503ServiceUnavailable);

            // Re-enrollment rotates the credential and closes any old session.
            await ExecuteForDeviceAsync(connection, transaction,
                "UPDATE device_credentials SET revoked_at = now() WHERE device_id = @id AND revoked_at IS NULL",
                deviceId, cancellationToken);
            await ExecuteForDeviceAsync(connection, transaction,
                "UPDATE sessions SET ended_at = now() WHERE device_id = @id AND ended_at IS NULL",
                deviceId, cancellationToken);

            var credential = TokenService.NewToken();
            await using (var command = new NpgsqlCommand(
                "INSERT INTO device_credentials (device_id, secret_hash) VALUES (@id, @hash)", connection, transaction))
            {
                command.Parameters.AddWithValue("id", deviceId);
                command.Parameters.AddWithValue("hash", TokenService.Hash(credential));
                await command.ExecuteNonQueryAsync(cancellationToken);
            }

            await transaction.CommitAsync(cancellationToken);
            return Results.Ok(new EnrollResponse(deviceId, effectiveDisplayName, address, credential));
        }
        catch (PostgresException exception) when (exception.SqlState == PostgresErrorCodes.UniqueViolation)
        {
            // Only the display-name index is a client-facing conflict. Any other
            // unique violation (for example a credential hash collision or a new
            // index added later) is a server-side error and must not be reported
            // as a name conflict.
            if (exception.ConstraintName == DisplayNameConstraint)
            {
                return Error("display_name_in_use", StatusCodes.Status409Conflict);
            }

            throw;
        }
    }

    private static async Task InsertDeviceAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction,
        Guid deviceId, string displayName, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(
            "INSERT INTO devices (id, display_name) VALUES (@id, @name)", connection, transaction);
        command.Parameters.AddWithValue("id", deviceId);
        command.Parameters.AddWithValue("name", displayName);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task<string?> GetReservedAddressAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction,
        Guid deviceId, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(
            "SELECT host(address) FROM address_pool WHERE reserved_by = @id", connection, transaction);
        command.Parameters.AddWithValue("id", deviceId);
        return (string?)await command.ExecuteScalarAsync(cancellationToken);
    }

    private static async Task<string?> AllocateAddressAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction,
        Guid deviceId, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("""
            UPDATE address_pool
            SET reserved_by = @id, reserved_at = now()
            WHERE address = (
                SELECT address FROM address_pool
                WHERE reserved_by IS NULL
                ORDER BY address
                LIMIT 1
                FOR UPDATE SKIP LOCKED)
            RETURNING host(address)
            """, connection, transaction);
        command.Parameters.AddWithValue("id", deviceId);
        return (string?)await command.ExecuteScalarAsync(cancellationToken);
    }

    private static async Task ExecuteForDeviceAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction,
        string sql, Guid deviceId, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        command.Parameters.AddWithValue("id", deviceId);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static IResult Error(string code, int statusCode = StatusCodes.Status400BadRequest) =>
        Results.Json(new ErrorResponse(code), statusCode: statusCode);
}
