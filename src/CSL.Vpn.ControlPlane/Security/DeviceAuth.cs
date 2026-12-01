using Npgsql;

namespace CSL.Vpn.ControlPlane.Security;

/// <summary>Identity of an enrolled, non-revoked device resolved from a bearer credential.</summary>
public sealed record DeviceIdentity(Guid DeviceId, string DisplayName);

public static class DeviceAuth
{
    private const string BearerPrefix = "Bearer ";

    /// <summary>
    /// Resolves the device behind an Authorization: Bearer credential.
    /// Returns null when the credential is missing, unknown, revoked, or its
    /// device is revoked. Only credential hashes are consulted.
    /// </summary>
    public static async Task<string?> GetRevocationReasonAsync(
        NpgsqlDataSource dataSource,
        HttpRequest request,
        CancellationToken cancellationToken)
    {
        var hash = GetCredentialHash(request);
        if (hash is null)
        {
            return null;
        }

        await using var command = dataSource.CreateCommand("""
            SELECT d.revocation_reason
            FROM device_credentials c
            JOIN devices d ON d.id = c.device_id
            WHERE c.secret_hash = @hash
              AND (c.revoked_at IS NOT NULL OR d.revoked_at IS NOT NULL)
            ORDER BY c.issued_at DESC
            LIMIT 1
            """);
        command.Parameters.AddWithValue("hash", hash);
        var value = await command.ExecuteScalarAsync(cancellationToken);
        return value is string reason ? reason : null;
    }

    private static byte[]? GetCredentialHash(HttpRequest request)
    {
        var header = request.Headers.Authorization.ToString();
        if (!header.StartsWith(BearerPrefix, StringComparison.Ordinal))
        {
            return null;
        }

        var token = header[BearerPrefix.Length..].Trim();
        return token.Length == 0 ? null : TokenService.Hash(token);
    }

    /// <summary>
    /// Resolves a bearer credential to its device identity. Returns null for
    /// missing, invalid, revoked, or expired credentials.
    /// </summary>
    public static async Task<DeviceIdentity?> ResolveAsync(
        NpgsqlDataSource dataSource,
        HttpRequest request,
        CancellationToken cancellationToken)
    {
        var hash = GetCredentialHash(request);
        if (hash is null)
        {
            return null;
        }

        await using var command = dataSource.CreateCommand("""
            SELECT d.id, d.display_name
            FROM device_credentials c
            JOIN devices d ON d.id = c.device_id
            WHERE c.secret_hash = @hash
              AND c.revoked_at IS NULL
              AND d.revoked_at IS NULL
            """);
        command.Parameters.AddWithValue("hash", hash);

        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            return null;
        }

        return new DeviceIdentity(reader.GetGuid(0), reader.GetString(1));
    }
}
