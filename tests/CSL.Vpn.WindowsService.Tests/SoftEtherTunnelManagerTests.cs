using CSL.Vpn.WindowsService.Tunnel;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace CSL.Vpn.WindowsService.Tests;

public sealed class SoftEtherTunnelManagerTests
{
    [Theory]
    [InlineData(true, "vpncmd_x64.exe")]
    [InlineData(false, "vpncmd.exe")]
    public void Vpncmd_executable_matches_operating_system_architecture(bool is64BitOperatingSystem, string expected)
    {
        Assert.Equal(expected, SoftEtherTunnelManager.GetVpnCmdExecutableName(is64BitOperatingSystem));
    }

    [Fact]
    public void Account_create_arguments_carry_server_hub_username_and_nic()
    {
        var deviceId = Guid.Parse("83e1d3c4-76b8-4de8-a3e8-3912b10e4845");
        var args = SoftEtherTunnelManager.BuildAccountCreateArguments("CSLVPN", "v.csl.by:5555", "CSL", deviceId, "CSLVPN");

        Assert.Contains("AccountCreate CSLVPN", args);
        Assert.Contains("/SERVER:v.csl.by:5555", args);
        Assert.Contains("/HUB:CSL", args);
        Assert.Contains("/USERNAME:83e1d3c4-76b8-4de8-a3e8-3912b10e4845", args);
        Assert.Contains("/NICNAME:CSLVPN", args);
    }

    [Fact]
    public void Existing_account_settings_are_reapplied_to_the_current_device_and_server()
    {
        var deviceId = Guid.Parse("83e1d3c4-76b8-4de8-a3e8-3912b10e4845");

        Assert.Equal(
            "AccountSet CSLVPN /SERVER:v.csl.by:5555 /HUB:CSL",
            SoftEtherTunnelManager.BuildAccountSetArguments("CSLVPN", "v.csl.by:5555", "CSL"));
        Assert.Equal(
            "AccountUsernameSet CSLVPN /USERNAME:83e1d3c4-76b8-4de8-a3e8-3912b10e4845",
            SoftEtherTunnelManager.BuildAccountUsernameSetArguments("CSLVPN", deviceId));
        Assert.Equal(
            "AccountNicSet CSLVPN /NICNAME:CSLVPN",
            SoftEtherTunnelManager.BuildAccountNicSetArguments("CSLVPN", "CSLVPN"));
    }

    [Fact]
    public void Password_arguments_request_radius_auth_without_embedding_the_secret()
    {
        var args = SoftEtherTunnelManager.BuildPasswordArguments("CSLVPN");
        Assert.Equal("AccountPasswordSet CSLVPN /TYPE:radius", args);
        Assert.DoesNotContain("/PASSWORD:", args);
        Assert.DoesNotContain("secret-token", args);
    }

    [Fact]
    public void Password_is_supplied_twice_for_softether_confirmation()
    {
        const string credential = "private-test-value";
        Assert.Equal($"private-test-value{Environment.NewLine}private-test-value",
            SoftEtherTunnelManager.BuildPasswordInput(credential));
    }

    [Fact]
    public void Netsh_arguments_set_static_address_without_default_gateway()
    {
        var args = SoftEtherTunnelManager.BuildNetshArguments(
            "VPN2 - VPN Client", "10.255.0.42", "255.255.252.0", "none");

        Assert.Equal(
            "interface ipv4 set address name=\"VPN2 - VPN Client\" source=static address=10.255.0.42 mask=255.255.252.0 gateway=none store=persistent",
            args);
        Assert.DoesNotContain("10.255.0.1", args);
    }

    [Fact]
    public void Netsh_arguments_support_explicit_gateway()
    {
        var args = SoftEtherTunnelManager.BuildNetshArguments(
            "VPN2 - VPN Client", "10.255.0.42", "255.255.252.0", "10.255.0.1");

        Assert.Contains("gateway=10.255.0.1", args);
        Assert.Contains("gwmetric=1", args);
    }

    [Fact]
    public void Nic_and_account_list_parsing_is_case_insensitive()
    {
        const string nicList = """
            Item                           |Value
            -------------------------------+---------------------------------------
            Virtual Network Adapter Name   |VPN Client Adapter - VPN2
            """;
        Assert.True(SoftEtherOutput.ListContains(nicList, "VPN2"));
        Assert.False(SoftEtherOutput.ListContains(nicList, "cslvpn2"));
        Assert.False(SoftEtherOutput.ListContains(nicList, "other"));
    }

    [Fact]
    public void Connection_status_detection()
    {
        Assert.True(SoftEtherOutput.IsConnected("Session Status: Connection Completed (Session Established)"));
        Assert.False(SoftEtherOutput.IsConnected("Session Status: Connecting"));
        Assert.False(SoftEtherOutput.IsConnected("Session Status: Connection Failed"));
    }

    [Fact]
    public void Missing_adapter_error_names_the_driver_and_both_attempts()
    {
        var message = SoftEtherTunnelManager.BuildNicCreationError(
            "CSLVPN",
            @"C:\Program Files\CSL VPN\softether",
            "Virtual Network Adapter Name   |VPN Client Adapter - Other",
            new SoftEtherTunnelManager.CommandResult(0, "NicCreate command - Failed\r\nError occurred."),
            new SoftEtherTunnelManager.CommandResult(0, "NicCreate command - Failed"));

        // The temp directory has no driver package, so the message must call that out.
        Assert.Contains("No Neo6 adapter driver", message);
        Assert.Contains("attempt 1", message);
        Assert.Contains("attempt 2", message);
        Assert.Contains("NicCreate command - Failed", message);
        Assert.DoesNotContain("\r", message);
        Assert.DoesNotContain("\n", message);
    }

    [Fact]
    public void Adapter_driver_lookup_finds_the_ne06_package_anywhere_below_the_client_directory()
    {
        var root = Path.Combine(Path.GetTempPath(), "csl-driver-test-" + Guid.NewGuid().ToString("N"));
        var driverDir = Path.Combine(root, "DriverPackages", "Ne06_Win10", "x64");
        Directory.CreateDirectory(driverDir);
        var driver = Path.Combine(driverDir, "Ne06_x64 VPN.cat");
        File.WriteAllText(driver, "catalog");
        try
        {
            Assert.Equal("Ne06_x64 VPN.cat", SoftEtherTunnelManager.FindAdapterDriver(root));

            var withDriver = SoftEtherTunnelManager.BuildNicCreationError(
                "CSLVPN", root, "", new SoftEtherTunnelManager.CommandResult(0, ""),
                new SoftEtherTunnelManager.CommandResult(0, ""));
            Assert.Contains("Ne06_x64 VPN.cat", withDriver);
            Assert.Contains("HVCI", withDriver);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void Adapter_driver_lookup_returns_null_for_a_missing_directory()
    {
        Assert.Null(SoftEtherTunnelManager.FindAdapterDriver(Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"))));
    }

    [Fact]
    public void Nic_list_parsing_matches_the_full_adapter_name_softether_prints()
    {
        // SoftEther lists adapters as "VPN Client Adapter - <name>".
        const string nicList = """
            Item                           |Value
            -------------------------------+---------------------------------------
            Virtual Network Adapter Name   |VPN Client Adapter - CSLVPN
            """;
        Assert.True(SoftEtherOutput.ListContains(nicList, "CSLVPN"));
        Assert.False(SoftEtherOutput.ListContains(nicList, "CSL"));
    }

    [Fact]
    public void Tunnel_is_enabled_by_default_when_the_configuration_omits_it()
    {
        var configuration = new ConfigurationBuilder().Build();
        var manager = new SoftEtherTunnelManager(
            Microsoft.Extensions.Logging.Abstractions.NullLogger<SoftEtherTunnelManager>.Instance,
            configuration);

        Assert.True(manager.Enabled);
    }

    [Fact]
    public void Tunnel_can_still_be_disabled_explicitly()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Tunnel:Enabled"] = "false" })
            .Build();
        var manager = new SoftEtherTunnelManager(
            Microsoft.Extensions.Logging.Abstractions.NullLogger<SoftEtherTunnelManager>.Instance,
            configuration);

        Assert.False(manager.Enabled);
    }
}
