using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace CSLVpn.Service;

public sealed class SoftEtherVpnClient(IConfiguration configuration, ILogger<SoftEtherVpnClient> logger)
{
    private const string ConnectionName = "CSL VPN";
    private const string AdapterName = "VPN2";
    private const string HubName = "CSL";
    private readonly string _vpnCmdPath = configuration["CSLVPN_VPNCMD_PATH"]
        ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "SoftEther VPN Client", "vpncmd.exe");

    public async Task ConnectAsync(string serverHost, int serverPort, string vpnIp, string vpnMac, string username, string password, string transport, CancellationToken cancellationToken)
    {
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("The SoftEther Windows client is supported only on Windows.");

        if (!File.Exists(_vpnCmdPath))
            throw new FileNotFoundException("SoftEther vpncmd.exe was not found. Install SoftEther VPN Client 4.44 Build 9807.", _vpnCmdPath);

        if (!IPAddress.TryParse(vpnIp, out var address) || address.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork)
            throw new InvalidDataException("The management API returned an invalid IPv4 address.");
        if (!Regex.IsMatch(vpnMac, @"^(?:[0-9A-Fa-f]{2}[:-]){5}[0-9A-Fa-f]{2}$"))
            throw new InvalidDataException("The management API returned an invalid virtual adapter MAC address.");
        if (!Regex.IsMatch(username, @"^dev-[0-9a-f]{20}$") || !Regex.IsMatch(password, @"^[0-9a-f]{48}$"))
            throw new InvalidDataException("The management API returned invalid SoftEther credentials.");
        if (!Regex.IsMatch(serverHost, @"^[a-zA-Z0-9.-]+$") || serverPort is < 1 or > 65535)
            throw new InvalidDataException("The SoftEther server endpoint is invalid.");
        if (transport is not ("tcp" or "udp"))
            throw new InvalidOperationException("Transport must be explicitly configured as tcp or udp; Automatic is not enabled until both modes are integration-tested.");

        var nicList = await RunAsync(["NicList"], cancellationToken);
        if (!Regex.IsMatch(nicList, @"(?im)^\s*" + Regex.Escape(AdapterName) + @"\s*(?:\||$)"))
            await RunAsync([$"NicCreate {AdapterName}"], cancellationToken);

        var accountList = await RunAsync(["AccountList"], cancellationToken);
        if (!accountList.Contains(ConnectionName, StringComparison.OrdinalIgnoreCase))
        {
            await RunAsync([$"AccountCreate \"{ConnectionName}\" /SERVER:{serverHost}:{serverPort} /HUB:{HubName} /USERNAME:{username} /NICNAME:{AdapterName}"], cancellationToken);
        }
        else
        {
            await RunAsync([$"AccountSet \"{ConnectionName}\" /SERVER:{serverHost}:{serverPort} /HUB:{HubName}", $"AccountUsernameSet \"{ConnectionName}\" /USERNAME:{username}", $"AccountNicSet \"{ConnectionName}\" /NICNAME:{AdapterName}"], cancellationToken);
        }

        // Password is carried only inside a short-lived UTF-8 batch file in a
        // directory whose ACL is restricted to this service identity and Administrators.
        await RunAsync([$"AccountPasswordSet \"{ConnectionName}\" /PASSWORD:{password} /TYPE:standard"], cancellationToken);
        await RunAsync([$"NicSetSetting {AdapterName} /MAC:{vpnMac}", $"NicEnable {AdapterName}"], cancellationToken);
        await RunAsync([$"AccountDetailSet \"{ConnectionName}\" /DISABLEUDP:{(transport == "tcp" ? "yes" : "no")}", $"AccountRetrySet \"{ConnectionName}\" /NUM:999 /INTERVAL:15", $"AccountConnect \"{ConnectionName}\""], cancellationToken);
        await WaitForConnectionAsync(cancellationToken);

        await ConfigureIPv4Async(vpnIp, cancellationToken);
        await VerifyAdapterAsync(vpnIp, cancellationToken);
        logger.LogInformation("SoftEther VPN Client connected; adapter {Adapter}, assigned IPv4 {VpnIPv4}, transport profile {Transport}", AdapterName, vpnIp, transport);
    }

    public async Task DisconnectAsync(CancellationToken cancellationToken)
    {
        if (!OperatingSystem.IsWindows() || !File.Exists(_vpnCmdPath))
            return;

        try
        {
            await RunAsync([$"AccountDisconnect \"{ConnectionName}\""], cancellationToken);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "SoftEther disconnect command did not complete cleanly");
        }
    }


    private async Task WaitForConnectionAsync(CancellationToken cancellationToken)
    {
        var deadline = DateTimeOffset.UtcNow.AddSeconds(60);
        string lastStatus = "not queried";
        while (DateTimeOffset.UtcNow < deadline)
        {
            cancellationToken.ThrowIfCancellationRequested();
            lastStatus = await RunAsync([$"AccountStatusGet \"{ConnectionName}\""], cancellationToken);
            if (lastStatus.Contains("Connection Completed (Session Established)", StringComparison.OrdinalIgnoreCase) ||
                lastStatus.Contains("Connection Established (Session Established)", StringComparison.OrdinalIgnoreCase))
                return;
            await Task.Delay(TimeSpan.FromSeconds(3), cancellationToken);
        }
        throw new TimeoutException("SoftEther did not establish a VPN session within 60 seconds. Last status: " + SanitizeOutput(lastStatus));
    }

    private async Task<string> RunAsync(string[] commands, CancellationToken cancellationToken)
    {
        var directory = GetRestrictedCommandDirectory();
        var scriptPath = Path.Combine(directory, $"{Guid.NewGuid():N}.txt");
        try
        {
            await File.WriteAllTextAsync(scriptPath, string.Join(Environment.NewLine, commands) + Environment.NewLine, new UTF8Encoding(false), cancellationToken);
            var start = new ProcessStartInfo
            {
                FileName = _vpnCmdPath,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8
            };
            start.ArgumentList.Add("localhost");
            start.ArgumentList.Add("/CLIENT");
            start.ArgumentList.Add($"/IN:{scriptPath}");

            using var process = new Process { StartInfo = start };
            if (!process.Start())
                throw new InvalidOperationException("Could not start SoftEther vpncmd.");

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(30));
            var stdoutTask = process.StandardOutput.ReadToEndAsync(timeout.Token);
            var stderrTask = process.StandardError.ReadToEndAsync(timeout.Token);
            try
            {
                await process.WaitForExitAsync(timeout.Token);
            }
            catch (OperationCanceledException)
            {
                try { process.Kill(entireProcessTree: true); } catch { }
                throw;
            }
            var stdout = await stdoutTask;
            var stderr = await stderrTask;
            if (process.ExitCode != 0)
                throw new InvalidOperationException($"SoftEther vpncmd failed (exit {process.ExitCode}): {SanitizeOutput(stdout + Environment.NewLine + stderr)}");
            return stdout + Environment.NewLine + stderr;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException("SoftEther vpncmd did not finish within 30 seconds.");
        }
        finally
        {
            try { if (File.Exists(scriptPath)) File.Delete(scriptPath); }
            catch (Exception ex) { logger.LogError(ex, "Could not remove temporary SoftEther command file"); }
        }
    }

    private static string GetRestrictedCommandDirectory()
    {
        var path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "CSL VPN", "commands");
        Directory.CreateDirectory(path);

        var currentSid = WindowsIdentity.GetCurrent().User
            ?? throw new InvalidOperationException("Cannot determine the Windows service identity.");
        var security = new DirectorySecurity();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        security.AddAccessRule(new FileSystemAccessRule(currentSid, FileSystemRights.FullControl, InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
        security.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null), FileSystemRights.FullControl, InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
        new DirectoryInfo(path).SetAccessControl(security);
        return path;
    }

    private static async Task ConfigureIPv4Async(string address, CancellationToken cancellationToken)
    {
        var netsh = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "netsh.exe");
        var start = new ProcessStartInfo(netsh)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        start.ArgumentList.Add("interface");
        start.ArgumentList.Add("ipv4");
        start.ArgumentList.Add("set");
        start.ArgumentList.Add("address");
        start.ArgumentList.Add($"name={AdapterName}");
        start.ArgumentList.Add("source=static");
        start.ArgumentList.Add($"address={address}");
        start.ArgumentList.Add("mask=255.255.252.0");
        start.ArgumentList.Add("gateway=none");
        using var process = Process.Start(start) ?? throw new InvalidOperationException("Could not start netsh.");
        await process.WaitForExitAsync(cancellationToken);
        if (process.ExitCode != 0)
            throw new InvalidOperationException("Windows could not assign the CSL VPN address to the SoftEther adapter.");
    }

    private static async Task VerifyAdapterAsync(string address, CancellationToken cancellationToken)
    {
        for (var attempt = 0; attempt < 20; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var adapter = NetworkInterface.GetAllNetworkInterfaces()
                .FirstOrDefault(x => string.Equals(x.Name, AdapterName, StringComparison.OrdinalIgnoreCase));
            if (adapter is { OperationalStatus: OperationalStatus.Up } &&
                adapter.GetIPProperties().UnicastAddresses.Any(x => x.Address.ToString() == address))
                return;
            await Task.Delay(TimeSpan.FromSeconds(1), cancellationToken);
        }
        throw new TimeoutException("SoftEther adapter did not become operational with the assigned VPN IPv4 address.");
    }

    private static string SanitizeOutput(string output) =>
        Regex.Replace(output, @"(?i)(/PASSWORD:)[^\s]+", "$1[REDACTED]");
}
