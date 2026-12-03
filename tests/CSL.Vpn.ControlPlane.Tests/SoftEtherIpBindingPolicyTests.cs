using CSL.Vpn.ControlPlane.Security;
using Xunit;

namespace CSL.Vpn.ControlPlane.Tests;

public sealed class SoftEtherIpBindingPolicyTests
{
    [Fact]
    public void Allow_rule_is_scoped_to_guid_and_exact_ipv4_address()
    {
        var deviceId = Guid.NewGuid();
        var rule = SoftEtherIpBindingService.BuildRule(
            deviceId.ToString("D"),
            $"CSL-IP-BINDING:v1:{deviceId:D}:allow:10.255.1.23",
            discard: false,
            sourceAddress: "10.255.1.23",
            sourceMask: "255.255.255.255",
            priority: 1);

        Assert.Equal(deviceId.ToString("D"), rule["SrcUsername_str"]);
        Assert.Equal("10.255.1.23", rule["SrcIpAddress_ip"]);
        Assert.Equal("255.255.255.255", rule["SrcSubnetMask_ip"]);
        Assert.Equal(false, rule["Discard_bool"]);
        Assert.Equal(true, rule["Active_bool"]);
        Assert.Equal((uint)1, rule["Priority_u32"]);
    }

    [Fact]
    public void Deny_rule_blocks_every_other_ipv4_address_for_same_guid()
    {
        var deviceId = Guid.NewGuid();
        var rule = SoftEtherIpBindingService.BuildRule(
            deviceId.ToString("D"),
            $"CSL-IP-BINDING:v1:{deviceId:D}:deny",
            discard: true,
            sourceAddress: "0.0.0.0",
            sourceMask: "0.0.0.0",
            priority: 2);

        Assert.Equal(deviceId.ToString("D"), rule["SrcUsername_str"]);
        Assert.Equal("0.0.0.0", rule["SrcIpAddress_ip"]);
        Assert.Equal("0.0.0.0", rule["SrcSubnetMask_ip"]);
        Assert.Equal(true, rule["Discard_bool"]);
        Assert.Equal((uint)2, rule["Priority_u32"]);
    }

    [Fact]
    public void Rules_are_ipv4_and_do_not_add_protocol_or_destination_restrictions()
    {
        var rule = SoftEtherIpBindingService.BuildRule(
            Guid.NewGuid().ToString("D"), "CSL-IP-BINDING:v1:test:deny",
            discard: true, sourceAddress: "0.0.0.0", sourceMask: "0.0.0.0", priority: 2);

        Assert.Equal(false, rule["IsIPv6_bool"]);
        Assert.Equal((uint)0, rule["Protocol_u32"]);
        Assert.False(rule.ContainsKey("DestIpAddress_ip"));
    }

    [Theory]
    [InlineData("https://10.254.100.252:443/api/", "CSL", "secret", true)]
    [InlineData("http://10.254.100.252:443/api/", "CSL", "secret", false)]
    [InlineData("https://10.254.100.252:443/", "CSL", "secret", false)]
    [InlineData("https://10.254.100.252:443/api/", "", "secret", false)]
    [InlineData("https://10.254.100.252:443/api/", "CSL", "", false)]
    [InlineData("not-a-url", "CSL", "secret", false)]
    public void Misconfiguration_is_detected_before_any_softether_call(
        string apiUrl, string hubName, string adminPassword, bool expected)
    {
        Assert.Equal(expected,
            SoftEtherIpBindingService.IsConfigurationValid(
                apiUrl, hubName, adminPassword));
    }
}
