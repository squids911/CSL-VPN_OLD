using System.Diagnostics;
using System.Net.NetworkInformation;

namespace CSL.Vpn.WindowsService.Tunnel;

public enum TunnelLinkStatus
{
    Unknown,
    Connected,
    Disconnected,
}

/// <summary>
/// Drives the bundled SoftEther VPN Client so the machine joins the L2
/// segment on hub "CSL". The control-plane credential is supplied as the
/// RADIUS password over stdin and is never placed on the process command line.
/// </summary>
public sealed class SoftEtherTunnelManager(
    ILogger<SoftEtherTunnelManager> logger,
    IConfiguration configuration)
{
    private static readonly TimeSpan CommandTimeout = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(45);

    private readonly SemaphoreSlim _gate = new(1, 1);
    private string? _appliedFingerprint;

    public bool Enabled => configuration.GetValue("Tunnel:Enabled", false);
    public string Server => configuration["Tunnel:Server"] ?? "v.csl.by:5555";
    public string Hub => configuration["Tunnel:Hub"] ?? "CSL";
    public string NicName => configuration["Tunnel:NicName"] ?? "CSLVPN";
    public string AccountName => configuration["Tunnel:AccountName"] ?? "CSLVPN";
    public string Gateway => configuration["Tunnel:Gateway"] ?? "none";

    public string SubnetMask => configuration["Tunnel:SubnetMask"] ?? "255.255.252.0";
    public string SoftEtherDir => configuration["Tunnel:SoftEtherDir"] ?? @"C:\Program Files\CSL VPN\softether";

    private string VpnCmdPath
    {
        get
        {
            var is64Bit = Environment.Is64BitOperatingSystem;
            var preferred = Path.Combine(SoftEtherDir, GetVpnCmdExecutableName(is64Bit));
            if (File.Exists(preferred))
            {
                return preferred;
            }

            var fallback = is64Bit ? "vpncmd.exe" : "vpncmd_x64.exe";
            return Path.Combine(SoftEtherDir, fallback);
        }
    }

    public static string GetVpnCmdExecutableName(bool is64BitOperatingSystem) =>
        is64BitOperatingSystem ? "vpncmd_x64.exe" : "vpncmd.exe";

    /// <summary>The display name SoftEther gives the virtual NIC.</summary>
    public string AdapterDisplayName => $"VPN Client Adapter - {NicName}";

    public async Task<bool> EnsureConnectedAsync(
        Guid deviceId, string credential, string address, CancellationToken cancellationToken)
    {
        if (!Enabled || !OperatingSystem.IsWindows())
        {
            return false;
        }

        await _gate.WaitAsync(cancellationToken);
        try
        {
            var fingerprint = $"{deviceId}|{credential}|{address}";
            var status = await GetLinkStatusAsync(cancellationToken);
            if (fingerprint == _appliedFingerprint && status == TunnelLinkStatus.Connected)
            {
                return true;
            }

            if (status == TunnelLinkStatus.Connected)
            {
                await RunVpnCmdAsync($"AccountDisconnect {AccountName}", cancellationToken);
            }

            await EnsureClientServiceAsync(cancellationToken);
            await EnsureNicAsync(cancellationToken);
            await EnsureAccountAsync(deviceId, cancellationToken);
            await SetPasswordAsync(credential, cancellationToken);
            await RunVpnCmdAsync($"AccountConnect {AccountName}", cancellationToken);

            status = await WaitForConnectionAsync(cancellationToken);
            if (status != TunnelLinkStatus.Connected)
            {
                logger.LogWarning("The VPN link did not reach the connected state within {Timeout}.", ConnectTimeout);
                return false;
            }

            await ConfigureAddressAsync(address, cancellationToken);
            _appliedFingerprint = fingerprint;
            logger.LogInformation("VPN tunnel up as {DeviceId} with address {Address}.", deviceId, address);
            return true;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Tears the link down (credential rotation, shutdown).</summary>
    public async Task DisconnectAsync(CancellationToken cancellationToken)
    {
        if (!Enabled || !OperatingSystem.IsWindows())
        {
            return;
        }

        await _gate.WaitAsync(cancellationToken);
        try
        {
            _appliedFingerprint = null;
            var result = await RunVpnCmdAsync($"AccountDisconnect {AccountName}", cancellationToken);
            if (result.ExitCode != 0)
            {
                logger.LogDebug("AccountDisconnect exited with {ExitCode}: {Output}", result.ExitCode, result.Output.Trim());
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    public static string BuildAccountCreateArguments(string account, string server, string hub, Guid deviceId, string nic) =>
        $"AccountCreate {account} /SERVER:{server} /HUB:{hub} /USERNAME:{deviceId} /NICNAME:{nic}";

    public static string BuildAccountSetArguments(string account, string server, string hub) =>
        $"AccountSet {account} /SERVER:{server} /HUB:{hub}";

    public static string BuildAccountUsernameSetArguments(string account, Guid deviceId) =>
        $"AccountUsernameSet {account} /USERNAME:{deviceId}";

    public static string BuildAccountNicSetArguments(string account, string nic) =>
        $"AccountNicSet {account} /NICNAME:{nic}";

    public static string BuildPasswordArguments(string account) =>
        $"AccountPasswordSet {account} /TYPE:radius";

    public static string BuildPasswordInput(string credential) =>
        $"{credential}{Environment.NewLine}{credential}";

    public static string BuildNetshArguments(string adapterName, string address, string mask, string gateway)
    {
        var gatewayArgument = string.IsNullOrWhiteSpace(gateway) ||
                              gateway.Equals("none", StringComparison.OrdinalIgnoreCase)
            ? "gateway=none"
            : $"gateway={gateway} gwmetric=1";

        return $"interface ipv4 set address name=\"{adapterName}\" source=static address={address} mask={mask} {gatewayArgument} store=persistent";
    }

    private async Task EnsureClientServiceAsync(CancellationToken cancellationToken)
    {
        var query = await RunAsync("sc.exe", "query SEVPNCLIENT", cancellationToken);
        if (query.Output.Contains("RUNNING", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        var start = await RunAsync("sc.exe", "start SEVPNCLIENT", cancellationToken);
        if (start.ExitCode != 0
            && !start.Output.Contains("already running", StringComparison.OrdinalIgnoreCase)
            && !start.Output.Contains("1056"))
        {
            throw new InvalidOperationException($"Could not start the SoftEther VPN Client service: {start.Output.Trim()}");
        }
    }

    private async Task EnsureNicAsync(CancellationToken cancellationToken)
    {
        var list = await RunVpnCmdAsync("NicList", cancellationToken);
        if (SoftEtherOutput.ListContains(list.Output, NicName))
        {
            return;
        }

        var create = await RunVpnCmdAsync($"NicCreate {NicName}", cancellationToken);
        if (create.ExitCode != 0)
        {
            throw new InvalidOperationException($"NicCreate failed: {create.Output.Trim()}");
        }
    }

    private async Task EnsureAccountAsync(Guid deviceId, CancellationToken cancellationToken)
    {
        var list = await RunVpnCmdAsync("AccountList", cancellationToken);
        if (!SoftEtherOutput.ListContains(list.Output, AccountName))
        {
            var create = await RunVpnCmdAsync(
                BuildAccountCreateArguments(AccountName, Server, Hub, deviceId, NicName), cancellationToken);
            if (create.ExitCode != 0)
            {
                throw new InvalidOperationException($"AccountCreate failed: {create.Output.Trim()}");
            }
        }

        await RunRequiredVpnCmdAsync(
            BuildAccountSetArguments(AccountName, Server, Hub), "AccountSet", cancellationToken);
        await RunRequiredVpnCmdAsync(
            BuildAccountUsernameSetArguments(AccountName, deviceId), "AccountUsernameSet", cancellationToken);
        await RunRequiredVpnCmdAsync(
            BuildAccountNicSetArguments(AccountName, NicName), "AccountNicSet", cancellationToken);
    }

    private async Task RunRequiredVpnCmdAsync(
        string command, string operation, CancellationToken cancellationToken)
    {
        var result = await RunVpnCmdAsync(command, cancellationToken);
        if (result.ExitCode != 0)
        {
            throw new InvalidOperationException($"{operation} failed: {result.Output.Trim()}");
        }
    }

    private async Task SetPasswordAsync(string credential, CancellationToken cancellationToken)
    {
        // vpncmd prompts for the password and its confirmation. Feed both
        // lines over stdin so the credential never appears in process arguments.
        var result = await RunVpnCmdWithInputAsync(
            BuildPasswordArguments(AccountName),
            BuildPasswordInput(credential),
            cancellationToken);
        if (result.ExitCode != 0)
        {
            throw new InvalidOperationException("AccountPasswordSet failed.");
        }
    }

    private async Task<TunnelLinkStatus> GetLinkStatusAsync(CancellationToken cancellationToken)
    {
        try
        {
            var result = await RunVpnCmdAsync($"AccountStatusGet {AccountName}", cancellationToken);
            return SoftEtherOutput.IsConnected(result.Output)
                ? TunnelLinkStatus.Connected
                : TunnelLinkStatus.Disconnected;
        }
        catch (Exception exception) when (exception is System.ComponentModel.Win32Exception or TimeoutException)
        {
            return TunnelLinkStatus.Unknown;
        }
    }

    private async Task<TunnelLinkStatus> WaitForConnectionAsync(CancellationToken cancellationToken)
    {
        var deadline = DateTimeOffset.UtcNow + ConnectTimeout;
        while (DateTimeOffset.UtcNow < deadline)
        {
            var status = await GetLinkStatusAsync(cancellationToken);
            if (status == TunnelLinkStatus.Connected)
            {
                return status;
            }

            await Task.Delay(TimeSpan.FromSeconds(2), cancellationToken);
        }

        return TunnelLinkStatus.Disconnected;
    }

    private string GetWindowsAdapterName()
    {
        foreach (var adapter in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (string.Equals(adapter.Description, AdapterDisplayName, StringComparison.OrdinalIgnoreCase))
            {
                return adapter.Name;
            }
        }

        throw new InvalidOperationException($"Windows network adapter '{AdapterDisplayName}' was not found.");
    }

    private async Task ConfigureAddressAsync(string address, CancellationToken cancellationToken)
    {
        var adapterName = GetWindowsAdapterName();
        var result = await RunAsync(
            "netsh.exe",
            BuildNetshArguments(adapterName, address, SubnetMask, Gateway),
            cancellationToken);
        if (result.ExitCode != 0)
        {
            throw new InvalidOperationException($"Configuring {address} on '{adapterName}' failed: {result.Output.Trim()}");
        }
    }

    private async Task<CommandResult> RunVpnCmdAsync(string command, CancellationToken cancellationToken) =>
        await RunAsync(VpnCmdPath, $"/client localhost /cmd {command}", cancellationToken);

    private async Task<CommandResult> RunVpnCmdWithInputAsync(
        string command, string standardInput, CancellationToken cancellationToken) =>
        await RunAsync(VpnCmdPath, $"/client localhost /cmd {command}", cancellationToken, standardInput);

    internal static async Task<CommandResult> RunAsync(
        string fileName, string arguments, CancellationToken cancellationToken, string? standardInput = null)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(CommandTimeout);

        using var process = new Process
        {
            StartInfo = new ProcessStartInfo(fileName, arguments)
            {
                WorkingDirectory = Path.GetDirectoryName(fileName) ?? Environment.CurrentDirectory,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            },
        };

        process.Start();
        var stdout = process.StandardOutput.ReadToEndAsync(cancellationToken);
        var stderr = process.StandardError.ReadToEndAsync(cancellationToken);

        if (standardInput is not null)
        {
            await process.StandardInput.WriteLineAsync(standardInput.AsMemory(), cancellationToken);
        }
        process.StandardInput.Close();
        try
        {
            await process.WaitForExitAsync(timeout.Token);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            try { process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
            throw new TimeoutException($"Command '{fileName} {arguments}' timed out after {CommandTimeout}.");
        }

        return new CommandResult(process.ExitCode, $"{await stdout}\n{await stderr}");
    }

    internal sealed record CommandResult(int ExitCode, string Output);
}

public static class SoftEtherOutput
{
    public static bool ListContains(string output, string name)
    {
        if (string.IsNullOrWhiteSpace(output) || string.IsNullOrWhiteSpace(name))
        {
            return false;
        }

        foreach (var line in output.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
        {
            foreach (var cell in line.Split('|', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
            {
                if (string.Equals(cell, name, StringComparison.OrdinalIgnoreCase)
                    || cell.EndsWith($" - {name}", StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
        }

        return false;
    }

    public static bool IsConnected(string output) =>
        output.Contains("Connection Completed", StringComparison.OrdinalIgnoreCase)
        || output.Contains("Session Established", StringComparison.OrdinalIgnoreCase);
}
