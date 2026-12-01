using CSLVpn.Client.Core;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace CSLVpn.Service;

public sealed class VpnWorker(ILogger<VpnWorker> logger, IConfiguration configuration) : BackgroundService
{
    private static readonly string BootstrapTokenPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
        "CSL VPN", "enrollment-code.txt");

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        logger.LogInformation("CSL VPN service started");
        await InitializeManagementPlaneAsync(stoppingToken);
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(30));
        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken))
                logger.LogDebug("CSL VPN supervisor is waiting for data-plane integration");
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
        logger.LogInformation("CSL VPN service stopped");
    }

    private async Task InitializeManagementPlaneAsync(CancellationToken stoppingToken)
    {
        var endpointValue = configuration["CSLVPN_SERVER_URL"]
            ?? configuration["ControlPlane:BaseUrl"] ?? "https://v.csl.by/";
        if (!Uri.TryCreate(endpointValue, UriKind.Absolute, out var endpoint) ||
            endpoint.Scheme != Uri.UriSchemeHttps)
        {
            logger.LogError("CSL VPN management endpoint must be an absolute HTTPS URL");
            return;
        }

        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
        var api = new ManagementApiClient(http, endpoint);
        var identityStore = new DeviceIdentityStore();
        var enrollment = new ManagementEnrollment(api, identityStore, logger);

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var identity = await enrollment.EnsureEnrolledAsync(ReadBootstrapToken(), stoppingToken);
                DeleteBootstrapTokenFile();
                var profile = await api.GetDeviceProfileAsync(identity.DeviceCredential, stoppingToken);

                if (!string.Equals(profile.Status, "active", StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException("The CSL VPN device is not active on the management server.");
                if (!string.Equals(profile.DeviceId, identity.ServerDeviceId, StringComparison.Ordinal) ||
                    !string.Equals(profile.VpnIPv4, identity.VpnIPv4, StringComparison.Ordinal))
                    throw new InvalidDataException("The management server device profile does not match the enrolled device identity.");
                if (!string.Equals(profile.VpnPrefix, "10.255.0.0/22", StringComparison.Ordinal))
                    throw new InvalidDataException($"Unexpected CSL VPN address pool: {profile.VpnPrefix}");
                if (!string.Equals(profile.ProvisioningStatus, "ready", StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException($"CSL VPN server provisioning is not ready: {profile.ProvisioningStatus}");
                if (string.IsNullOrWhiteSpace(profile.VpnMac))
                    throw new InvalidDataException("The management server did not assign a VPN adapter MAC address.");

                logger.LogInformation("CSL VPN device profile validated; server ID {DeviceId}, assigned VPN IP {VpnIPv4} and MAC {VpnMac}",
                    profile.DeviceId, profile.VpnIPv4, profile.VpnMac);
                return;
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { return; }
            catch (Exception ex)
            {
                logger.LogError(ex, "CSL VPN management enrollment failed; retrying in 60 seconds");
                await Task.Delay(TimeSpan.FromSeconds(60), stoppingToken);
            }
        }
    }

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
}
