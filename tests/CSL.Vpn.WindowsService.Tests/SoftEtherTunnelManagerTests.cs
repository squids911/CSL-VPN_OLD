using CSL.Vpn.WindowsService.Tunnel;
using Xunit;

namespace CSL.Vpn.WindowsService.Tests;

public sealed class SoftEtherTunnelManagerTests
{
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
    public void Account_detail_disables_softether_route_table_adjustments()
    {
        Assert.Equal(
            "AccountDetailSet CSLVPN /NOTRACK:yes",
            SoftEtherTunnelManager.BuildAccountDetailArguments("CSLVPN"));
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
            "VPN Client Adapter - CSLVPN", "10.255.0.42", "255.255.252.0");

        Assert.Equal(
            "interface ipv4 set address name=\"VPN Client Adapter - CSLVPN\" source=static address=10.255.0.42 mask=255.255.252.0 gateway=none store=persistent",
            args);
        Assert.Contains("gateway=none", args);
        Assert.DoesNotContain("10.255.0.1", args);
    }

    [Fact]
    public void Nic_and_account_list_parsing_is_case_insensitive()
    {
        const string nicList = """
            Item                           |Value
            -------------------------------+---------------------------------------
            Virtual Network Adapter Name   |VPN Client Adapter - VPN2
            """;
        Assert.True(SoftEtherOutput.ListContains(nicList, "cslvpn"));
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
}
