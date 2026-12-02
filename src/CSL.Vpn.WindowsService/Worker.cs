using System.Text.Json;
using CSL.Vpn.WindowsService.Tunnel;

namespace CSL.Vpn.WindowsService;

/// <summary>
/// Agent loop: enroll using a password supplied through the interactive tray, then
/// heartbeat the control plane and keep the optional SoftEther tunnel alive.
/// </summary>
public sealed class Worker(
    ILogger<Worker> logger,
    IConfiguration configuration,
    ControlPlaneClient client,
    ClientIdentityStore identityStore,
    ClientState state,
    SoftEtherTunnelManager tunnel) : BackgroundService
{
    private static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(15);
    private bool _revocationCleanupDone;

    private string StateFile =>
        configuration["ControlPlane:StateFile"] ?? @"C:\ProgramData\CSL VPN\state.json";

    private TimeSpan HeartbeatInterval =>
        TimeSpan.FromSeconds(Math.Max(10, configuration.GetValue("ControlPlane:HeartbeatIntervalSeconds", 60)));

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        logger.LogInformation("CSL VPN agent started. SoftEther tunnel enabled: {TunnelEnabled}.", tunnel.Enabled);

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var healthy = await TickAsync(stoppingToken);
                await Task.Delay(healthy ? HeartbeatInterval : RetryDelay, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                // Normal shutdown.
            }
            catch (Exception exception)
            {
                logger.LogError(exception, "Unexpected error in the agent loop.");
                state.Update("error", message: exception.Message);
                PersistState();
                await Task.Delay(TimeSpan.FromSeconds(30), stoppingToken);
            }
        }

        await TryDisconnectAsync();
    }

    /// <summary>One loop iteration. Returns true when the next tick may wait a full heartbeat interval.</summary>
    private async Task<bool> TickAsync(CancellationToken cancellationToken)
    {
        var identity = identityStore.TryLoad();
        var deviceId = identity?.DeviceId ?? identityStore.LoadOrCreateDeviceId();
        if (identityStore.IsRevoked(deviceId))
        {
            await DisconnectTunnelBestEffortAsync(cancellationToken);
            state.SetTunnel(tunnel.Enabled ? "down" : null);
            state.Update(
                "device_revoked",
                message: "This device has been revoked. Contact the administrator.",
                clearAddress: true);
            PersistState();
            return false;
        }

        _revocationCleanupDone = false;

        if (identity is null)
        {
            return await TryEnrollAsync(cancellationToken);
        }

        var heartbeat = await client.HeartbeatAsync(identity.Credential, cancellationToken);
        if (heartbeat.Success && heartbeat.Value is not null)
        {
            state.Update("connected", heartbeat.Value.Address, heartbeat.Value.SessionId, heartbeat: true);
            PersistState();

            if (tunnel.Enabled)
            {
                if (heartbeat.Value.Address is { } address)
                {
                    await EnsureTunnelAsync(identity, address, cancellationToken);
                }
                else
                {
                    state.SetTunnel("down");
                    PersistState();
                }
            }

            return true;
        }

        if (heartbeat.Unauthorized)
        {
            await DisconnectTunnelBestEffortAsync(cancellationToken);
            state.SetTunnel(tunnel.Enabled ? "down" : null);

            if (heartbeat.Error == "device_revoked")
            {
                logger.LogWarning("The administrator revoked device {DeviceId}.", identity.DeviceId);
                identityStore.MarkRevoked(identity.DeviceId);
                state.Update(
                    "device_revoked",
                    message: "This device has been revoked. Contact the administrator.",
                    clearAddress: true);
            }
            else
            {
                logger.LogWarning(
                    "Device {DeviceId} credential was rejected ({Reason}); requesting network password for re-enrollment.",
                    identity.DeviceId,
                    heartbeat.Error);
                identityStore.Delete();
                var message = heartbeat.Error == "device_expired"
                    ? "This device was inactive for more than 14 days. Enter the network password to obtain a new IP address."
                    : "The device credential is no longer valid. Enter the network password to re-enroll.";
                state.Update("credential_rejected", message: message, clearAddress: true);
            }

            PersistState();
            return false;
        }

        state.Update("heartbeat_failed", message: heartbeat.Error);
        PersistState();
        return false;
    }

    private async Task<bool> TryEnrollAsync(CancellationToken cancellationToken)
    {
        state.Update(
            "waiting_for_network_password",
            message: "Enter the CSL VPN network password in the tray menu.");
        PersistState();

        var networkPassword = await NetworkPasswordPipe.ReceiveAsync(
            TimeSpan.FromSeconds(15), cancellationToken);
        if (networkPassword is null)
            return false;

        var deviceId = identityStore.LoadOrCreateDeviceId();
        var displayName = Environment.MachineName;
        var result = await client.EnrollAsync(
            networkPassword, displayName, deviceId, cancellationToken);
        if (result.Error == "display_name_in_use")
        {
            displayName = $"{Environment.MachineName}-{deviceId.ToString("N")[..8]}";
            logger.LogWarning(
                "Device name {DisplayName} is already in use; retrying enrollment with unique name {FallbackName}.",
                Environment.MachineName,
                displayName);
            result = await client.EnrollAsync(
                networkPassword, displayName, deviceId, cancellationToken);
        }

        if (result.Success && result.Value is not null)
        {
            identityStore.Save(new ClientIdentity(result.Value.DeviceId, result.Value.Credential));
            state.Update("enrolled", result.Value.Address, message: "Enrollment successful.");
            PersistState();
            logger.LogInformation(
                "Enrolled as device {DeviceId} with address {Address}.",
                result.Value.DeviceId,
                result.Value.Address);
            return false; // next tick starts heartbeats immediately
        }

        if (result.Error == "device_revoked")
        {
            identityStore.MarkRevoked(deviceId);
            state.Update(
                "device_revoked",
                message: "This device has been revoked. Contact the administrator.",
                clearAddress: true);
            PersistState();
            logger.LogWarning("Enrollment was rejected because device {DeviceId} is revoked.", deviceId);
            return false;
        }

        var message = result.Error switch
        {
            "network_not_configured" => "The network password has not been configured by the administrator yet.",
            "invalid_network_password" => "The network password was rejected. Check it and try again.",
            "display_name_in_use" => "The device name is already in use. Contact the administrator.",
            _ => "Enrollment failed. Check the network connection and try again.",
        };
        state.Update("enrollment_failed", message: message);
        PersistState();
        logger.LogWarning("Enrollment failed with result {Error}.", result.Error);
        return false;
    }

    private async Task DisconnectTunnelBestEffortAsync(CancellationToken cancellationToken)
    {
        if (!tunnel.Enabled || _revocationCleanupDone)
        {
            return;
        }

        try
        {
            await tunnel.DisconnectAsync(cancellationToken);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            logger.LogWarning(exception, "Could not disconnect the tunnel after device revocation.");
        }
        finally
        {
            _revocationCleanupDone = true;
        }
    }

    private void PersistState()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(StateFile)!);
            File.WriteAllText(
                StateFile,
                JsonSerializer.Serialize(state.Snapshot(), new JsonSerializerOptions(JsonSerializerDefaults.Web)));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning(exception, "Could not write the state file.");
        }
    }

    private async Task EnsureTunnelAsync(ClientIdentity identity, string address, CancellationToken cancellationToken)
    {
        try
        {
            var up = await tunnel.EnsureConnectedAsync(identity.DeviceId, identity.Credential, address, cancellationToken);
            state.SetTunnel(up ? "up" : "down");
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            logger.LogWarning(exception, "Tunnel bring-up failed.");
            state.SetTunnel("error");
        }

        PersistState();
    }

    private async Task TryDisconnectAsync()
    {
        try
        {
            await tunnel.DisconnectAsync(CancellationToken.None);

            var identity = identityStore.TryLoad();
            if (identity is not null)
            {
                await client.DisconnectAsync(identity.Credential, CancellationToken.None);
            }
        }
        catch (Exception exception)
        {
            logger.LogDebug(exception, "Disconnect on shutdown failed.");
        }
    }
}
