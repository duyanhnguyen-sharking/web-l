using System.Net;
using FluentAssertions;
using Lextm.SharpSnmpLib;
using SmartCampus.Collector.Services;
using SmartCampus.Core.Engines;

namespace SmartCampus.Tests.Core;

public class MultiVlanAndCidrTests
{
    [Fact]
    public void CidrHelper_Normalize_AutoFixesBareIpv4ToSlash24()
    {
        var res = CidrHelper.Normalize("192.168.1.1");

        res.IsValid.Should().BeTrue();
        res.NormalizedCidr.Should().Be("192.168.1.0/24");
        res.PrefixLength.Should().Be(24);
        res.UsableHostCount.Should().Be(254);
        res.WasAutoNormalized.Should().BeTrue();
    }

    [Theory]
    [InlineData("10.10.2.55/23", "10.10.2.0/23", 23, 510)]
    [InlineData("10.20.0.0/20", "10.20.0.0/20", 20, 4094)]
    [InlineData("172.16.5.9/30", "172.16.5.8/30", 30, 2)]
    public void CidrHelper_Normalize_SupportsSlash20Through30AndZerosHostBits(
        string input, string expected, int prefix, int hosts)
    {
        var res = CidrHelper.Normalize(input);

        res.IsValid.Should().BeTrue();
        res.NormalizedCidr.Should().Be(expected);
        res.PrefixLength.Should().Be(prefix);
        res.UsableHostCount.Should().Be(hosts);
    }

    [Theory]
    [InlineData("10.0.0.0/8")]
    [InlineData("192.168.1.0/31")]
    [InlineData("not-an-ip/24")]
    public void CidrHelper_Normalize_RejectsInvalidOrOversizedSubnets(string badInput)
    {
        var res = CidrHelper.Normalize(badInput);
        res.IsValid.Should().BeFalse();
    }

    [Fact]
    public void CidrHelper_ContainsIp_And_FromIpAndMask_WorkAcrossVlans()
    {
        CidrHelper.FromIpAndMask("10.10.20.1", "255.255.254.0").Should().Be("10.10.20.0/23");
        CidrHelper.FromIpAndMask("10.10.20.1", "255.0.255.0").Should().BeNull(); // non-contiguous mask

        CidrHelper.ContainsIp("10.10.20.0/23", "10.10.21.254").Should().BeTrue();
        CidrHelper.ContainsIp("10.10.20.0/23", "10.10.22.1").Should().BeFalse();
    }

    [Fact]
    public void SnmpSubnetDiscoveryHelper_ParsesIpAddrAndRoutesWithVlanExtraction()
    {
        var ifNames = new Dictionary<int, string>
        {
            [10] = "Vlan20",
            [20] = "eth0.205",
            [30] = "wan-pppoe"
        };

        var ipAddrVars = new List<Variable>
        {
            // VLAN 20: 10.10.20.1 / 255.255.254.0 -> 10.10.20.0/23
            new(new ObjectIdentifier("1.3.6.1.2.1.4.20.1.2.10.10.20.1"), new Integer32(10)),
            new(new ObjectIdentifier("1.3.6.1.2.1.4.20.1.3.10.10.20.1"), new IP("255.255.254.0")),

            // Public WAN IP: 203.113.131.5 -> must be skipped (not private campus range)
            new(new ObjectIdentifier("1.3.6.1.2.1.4.20.1.2.203.113.131.5"), new Integer32(30)),
            new(new ObjectIdentifier("1.3.6.1.2.1.4.20.1.3.203.113.131.5"), new IP("255.255.255.0"))
        };

        var legacyRouteVars = new List<Variable>
        {
            // Downstream VLAN 205: 192.168.205.0 / 255.255.255.0
            new(new ObjectIdentifier("1.3.6.1.2.1.4.21.1.2.192.168.205.0"), new Integer32(20)),
            new(new ObjectIdentifier("1.3.6.1.2.1.4.21.1.7.192.168.205.0"), new IP("10.10.1.2")),
            new(new ObjectIdentifier("1.3.6.1.2.1.4.21.1.11.192.168.205.0"), new IP("255.255.255.0"))
        };

        var existing = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "10.10.20.0/23" };

        var fromAddr = SnmpSubnetDiscoveryHelper.ParseIpAddrTable(ipAddrVars, ifNames, 1, "SW-CORE", existing);
        fromAddr.Should().ContainSingle();
        fromAddr[0].Cidr.Should().Be("10.10.20.0/23");
        fromAddr[0].SuggestedVlanId.Should().Be(20);
        fromAddr[0].AlreadyConfigured.Should().BeTrue();

        var fromRoutes = SnmpSubnetDiscoveryHelper.ParseIpRouteSubnets(legacyRouteVars, [], ifNames, 1, "SW-CORE", existing);
        fromRoutes.Should().ContainSingle();
        fromRoutes[0].Cidr.Should().Be("192.168.205.0/24");
        fromRoutes[0].SuggestedVlanId.Should().Be(205);
        fromRoutes[0].GatewayIp.Should().Be("10.10.1.2");
        fromRoutes[0].AlreadyConfigured.Should().BeFalse();
    }
}
