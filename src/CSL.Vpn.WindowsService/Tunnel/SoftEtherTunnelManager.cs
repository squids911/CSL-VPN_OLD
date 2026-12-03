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

    /// <summary>
    /// Creating a virtual adapter is asynchronous on the driver side: vpncmd
    /// returns before the Windows network interface shows up.
    /// </summary>
    private static readonly TimeSpan NicCreationTimeout = TimeSpan.FromSeconds(30);

    private static readonly TimeSpan AdapterTimeout = TimeSpan.FromSeconds(30);

    private readonly SemaphoreSlim _gate = new(1, 1);
    private string? _appliedFingerprint;

    public bool Enabled => configuration.GetValue("Tunnel:Enabled", true);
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
            logger.LogDebug("SoftEther virtual network adapter {NicName} already exists.", NicName);
            return;
        }

        // vpncmd exits 0 even when the command itself fails, so the exit code is
        // not evidence that the adapter exists. Only NicList is.
        var create = await RunVpnCmdAsync($"NicCreate {NicName}", cancellationToken);
        logger.LogInformation(
            "NicCreate {NicName} exited with {ExitCode}: {Output}",
            NicName,
            create.ExitCode,
            create.Output.Trim());

        if (await WaitForNicAsync(cancellationToken))
        {
            logger.LogInformation("Created SoftEther virtual network adapter {NicName}.", NicName);
            return;
        }

        // The SoftEther virtual NIC driver sometimes fails to attach on the first
        // attempt after a fresh install. Bounce the client service and retry once
        // before giving up.
        logger.LogWarning(
            "Virtual network adapter {NicName} was not created on the first attempt; restarting the SoftEther VPN Client service and retrying.",
            NicName);
        await RestartClientServiceAsync(cancellationToken);

        var retry = await RunVpnCmdAsync($"NicCreate {NicName}", cancellationToken);
        if (await WaitForNicAsync(cancellationToken))
        {
            logger.LogInformation("Created SoftEther virtual network adapter {NicName} after restarting the service.", NicName);
            return;
        }

        throw new InvalidOperationException(
            BuildNicCreationError(NicName, SoftEtherDir, list.Output, create, retry));
    }

    /// <summary>Builds an actionable failure message for a missing virtual adapter.</summary>
    internal static string BuildNicCreationError(
        string nicName, string softEtherDir, string nicList, CommandResult first, CommandResult second)
    {
        var details = $"SoftEther did not create virtual network adapter '{nicName}'. " +
            $"NicList before the attempt: {Flatten(nicList)}. " +
            $"NicCreate attempt 1 (exit {first.ExitCode}): {Flatten(first.Output)}. " +
            $"NicCreate attempt 2 (exit {second.ExitCode}): {Flatten(second.Output)}. ";

        var driverFile = FindAdapterDriver(softEtherDir);
        if (driverFile is null)
        {
            return details +
                $"No Neo6 adapter driver (.cat/.sys/.inf) was found in '{softEtherDir}' or its DriverPackages folder. " +
                "The SoftEther VPN Client was installed without its driver package; reinstall it with administrator rights.";
        }

        return details +
            $"The adapter driver package is present ({driverFile}). SoftEther installs this driver on demand, " +
            "so the usual causes are: the driver is blocked by Windows security policy (memory integrity / " +
            "HVCI, core isolation, or an endpoint-protection rule), the machine is an ARM64 device (the client " +
            "does not support ARM64 adapters), or the driver failed to start. Check Device Manager for a " +
            "network adapter with a warning icon, review Windows Setup API logs, then rerun setup as administrator.";
    }

    /// <summary>
    /// Finds the SoftEther virtual adapter driver package next to the client
    /// binaries or in the extracted DriverPackages folder.
    /// </summary>
    internal static string? FindAdapterDriver(string softEtherDir)
    {
        if (string.IsNullOrWhiteSpace(softEtherDir) || !Directory.Exists(softEtherDir))
        {
            return null;
        }

        foreach (var pattern in new[] { "Ne06*.cat", "neodrvr*.sys", "Ne06*.inf" })
        {
            var hit = Directory.EnumerateFiles(softEtherDir, pattern, SearchOption.AllDirectories)
                .FirstOrDefault();
            if (hit is not null)
            {
                return Path.GetFileName(hit);
            }
        }

        return null;
    }

    private static string Flatten(string value) =>
        string.Join(' ', value.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));

    private async Task<bool> WaitForNicAsync(CancellationToken cancellationToken)
    {
        var deadline = DateTimeOffset.UtcNow + NicCreationTimeout;
        while (DateTimeOffset.UtcNow < deadline)
        {
            var list = await RunVpnCmdAsync("NicList", cancellationToken);
            if (SoftEtherOutput.ListContains(list.Output, NicName))
            {
                return true;
            }

            await Task.Delay(TimeSpan.FromSeconds(2), cancellationToken);
        }

        return false;
    }

    private async Task RestartClientServiceAsync(CancellationToken cancellationToken)
    {
        await RunAsync("sc.exe", "stop SEVPNCLIENT", cancellationToken);
        var deadline = DateTimeOffset.UtcNow + TimeSpan.FromSeconds(30);
        while (DateTimeOffset.UtcNow < deadline &&
               (await RunAsync("sc.exe", "query SEVPNCLIENT", cancellationToken)).Output.Contains("RUNNING", StringComparison.OrdinalIgnoreCase))
        {
            await Task.Delay(TimeSpan.FromSeconds(1), cancellationToken);
        }

        await EnsureClientServiceAsync(cancellationToken);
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

    private async Task<string> WaitForWindowsAdapterAsync(CancellationToken cancellationToken)
    {
        var deadline = DateTimeOffset.UtcNow + AdapterTimeout;
        while (DateTimeOffset.UtcNow < deadline)
        {
            var name = TryGetWindowsAdapterName();
            if (name is not null)
            {
                return name;
            }

            await Task.Delay(TimeSpan.FromSeconds(2), cancellationToken);
        }

        throw new InvalidOperationException(
            $"SoftEther created adapter '{NicName}', but Windows never exposed '{AdapterDisplayName}'. " +
            "The virtual adapter driver is not attaching; reinstall the SoftEther VPN Client.");
    }

    private string? TryGetWindowsAdapterName()
    {
        foreach (var adapter in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (string.Equals(adapter.Description, AdapterDisplayName, StringComparison.OrdinalIgnoreCase))
            {
                return adapter.Name;
            }
        }

        return null;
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
        // The adapter appears in NetworkInterface a moment after SoftEther
        // reports the session, so poll instead of failing on the first look.
        var adapterName = await WaitForWindowsAdapterAsync(cancellationToken);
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
