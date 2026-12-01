using CSLVpn.Client.Core;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace CSLVpn.Service;

public sealed class VpnWorker(
    ILogger<VpnWorker> logger,
    IConfiguration configuration,
    SoftEtherVpnClient softEther) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        logger.LogInformation("CSL VPN service started");
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await RunConnectionCycleAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "CSL VPN connection cycle failed; retrying in 60 seconds");
                try { await Task.Delay(TimeSpan.FromSeconds(60), stoppingToken); }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            }
        }
        logger.LogInformation("CSL VPN service stopped");
    }

    private async Task RunConnectionCycleAsync(CancellationToken stoppingToken)
    {
        var managementUrl = configuration["CSLVPN_SERVER_URL"];
        var vpnHost = configuration["CSLVPN_VPN_SERVER_HOST"];
        if (!Uri.TryCreate(managementUrl, UriKind.Absolute, out var endpoint) ||
            endpoint.Scheme != Uri.UriSchemeHttps ||
            string.IsNullOrWhiteSpace(vpnHost))
        {
            logger.LogWarning("Set CSLVPN_SERVER_URL (HTTPS) and CSLVPN_VPN_SERVER_HOST; VPN connection is deferred");
            await Task.Delay(TimeSpan.FromSeconds(30), stoppingToken);
            return;
        }

        var portText = configuration["CSLVPN_VPN_SERVER_PORT"];
        var port = int.TryParse(portText, out var parsedPort) ? parsedPort : 443;
        var transport = (configuration["CSLVPN_TRANSPORT"] ?? "tcp").Trim().ToLowerInvariant() switch
        {
            "tcp" => TransportMode.Tcp,
            "udp" => TransportMode.Udp,
            _ => throw new InvalidOperationException("CSLVPN_TRANSPORT must be tcp or udp; automatic fallback is not yet enabled.")
        };

        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
        var api = new ManagementApiClient(http, endpoint);
        var identityStore = new DeviceIdentityStore();
        var enrollment = new ManagementEnrollment(api, identityStore, logger);
        var identity = await enrollment.EnsureEnrolledAsync(ReadBootstrapToken(), stoppingToken);
        DeleteBootstrapTokenFile();

        var profile = await api.GetDeviceProfileAsync(identity.DeviceCredential, stoppingToken);
        ValidateDeviceProfile(identity, profile);
        if (!string.Equals(profile.ProvisioningStatus, "ready", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException($"CSL VPN provisioning is not ready: {profile.ProvisioningStatus}");

        var credentials = await api.GetSoftEtherCredentialsAsync(identity.DeviceCredential, stoppingToken);
        ValidateSoftEtherCredentials(identity, credentials);

        var lease = await api.StartSessionAsync(identity.DeviceCredential, VpnProtocol.SoftEther, transport, stoppingToken);
        var connectAttempted = false;
        try
        {
            connectAttempted = true;
            await softEther.ConnectAsync(
                vpnHost,
                port,
                profile.VpnIPv4,
                profile.VpnMac,
                credentials.Username,
                credentials.Password,
                transport == TransportMode.Tcp ? "tcp" : "udp",
                stoppingToken);
            logger.LogInformation(
                "CSL VPN data plane is connected for device {DeviceId}; address {VpnIPv4}; transport profile {Transport}",
                profile.DeviceId,
                profile.VpnIPv4,
                transport);

            using var heartbeat = new PeriodicTimer(TimeSpan.FromSeconds(30));
            while (await heartbeat.WaitForNextTickAsync(stoppingToken))
                await api.SendHeartbeatAsync(identity.DeviceCredential, lease.SessionToken, stoppingToken);
        }
        finally
        {
            if (connectAttempted)
                await softEther.DisconnectAsync(CancellationToken.None);
            try
            {
                await api.DisconnectSessionAsync(identity.DeviceCredential, lease.SessionToken, CancellationToken.None);
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Could not release CSL VPN session lease; it will expire automatically");
            }
        }
    }


    private static readonly string BootstrapTokenPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
        "CSL VPN", "enrollment-code.txt");

    private static string? ReadBootstrapToken()
    {
        var envToken = Environment.GetEnvironmentVariable("CSLVPN_BOOTSTRAP_TOKEN");
        if (!string.IsNullOrWhiteSpace(envToken)) return envToken.Trim();
        if (!File.Exists(BootstrapTokenPath)) return null;
        var token = File.ReadAllText(BootstrapTokenPath).Trim();
        return token.Length == 0 ? null : token;
    }

    private static void DeleteBootstrapTokenFile()
    {
        if (File.Exists(BootstrapTokenPath)) File.Delete(BootstrapTokenPath);
    }

    private static void ValidateDeviceProfile(DeviceIdentity identity, DeviceProfile profile)
    {
        if (!string.Equals(profile.Status, "active", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("The CSL VPN device is not active on the management server.");
        if (!string.Equals(profile.DeviceId, identity.ServerDeviceId, StringComparison.Ordinal) ||
            !string.Equals(profile.VpnIPv4, identity.VpnIPv4, StringComparison.Ordinal))
            throw new InvalidDataException("The management server device profile does not match the enrolled device identity.");
        if (!string.Equals(profile.VpnPrefix, "10.255.0.0/22", StringComparison.Ordinal))
            throw new InvalidDataException($"Unexpected CSL VPN address pool: {profile.VpnPrefix}");
        if (string.IsNullOrWhiteSpace(profile.VpnMac))
            throw new InvalidDataException("The management server did not assign a VPN adapter MAC address.");
    }

    private static void ValidateSoftEtherCredentials(DeviceIdentity identity, SoftEtherCredentials credentials)
    {
        if (!string.Equals(credentials.DeviceId, identity.ServerDeviceId, StringComparison.Ordinal))
            throw new InvalidDataException("The SoftEther credentials belong to a different device.");
        if (!string.Equals(credentials.AuthType, "password", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException($"Unsupported SoftEther authentication type: {credentials.AuthType}");
        if (!System.Text.RegularExpressions.Regex.IsMatch(credentials.Username, @"^dev-[0-9a-f]{20}$") ||
            !System.Text.RegularExpressions.Regex.IsMatch(credentials.Password, @"^[0-9a-f]{48}$"))
            throw new InvalidDataException("The management server returned malformed SoftEther credentials.");
    }
}
