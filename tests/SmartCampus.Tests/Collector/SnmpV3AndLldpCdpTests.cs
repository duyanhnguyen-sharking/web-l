using FluentAssertions;
using Lextm.SharpSnmpLib;
using Lextm.SharpSnmpLib.Messaging;
using Lextm.SharpSnmpLib.Security;
using SmartCampus.Collector.Services;
using SmartCampus.Core.Enums;
using SmartCampus.Core.Models;

namespace SmartCampus.Tests.Collector;

public class SnmpV3AndLldpCdpTests
{
    [Fact]
    public void BuildPrivacyProvider_NoAuthNoPriv_ReturnsDefaultPair()
    {
        var creds = new SnmpCredentials { Version = "3", Username = "noc-ro" };

        var provider = SnmpClientHelper.BuildPrivacyProvider(creds);

        provider.Should().BeSameAs(DefaultPrivacyProvider.DefaultPair);
        provider.AuthenticationProvider.Should().BeSameAs(DefaultAuthenticationProvider.Instance);
    }

#pragma warning disable CS0618 // Testing legacy switch SNMPv3 MD5/SHA1/DES compatibility alongside SHA256/AES
    [Theory]
    [InlineData("MD5", typeof(MD5AuthenticationProvider))]
    [InlineData("SHA1", typeof(SHA1AuthenticationProvider))]
    [InlineData("SHA", typeof(SHA1AuthenticationProvider))]
    [InlineData("SHA256", typeof(SHA256AuthenticationProvider))]
    public void BuildPrivacyProvider_AuthNoPriv_SelectsExpectedAuthProvider(string authProto, Type expectedAuthType)
    {
        var creds = new SnmpCredentials
        {
            Version = "3",
            Username = "noc-auth",
            AuthProtocol = authProto,
            AuthPassword = "AuthPassword123!"
        };

        var provider = SnmpClientHelper.BuildPrivacyProvider(creds);

        provider.Should().BeOfType<DefaultPrivacyProvider>();
        provider.AuthenticationProvider.Should().BeOfType(expectedAuthType);
    }

    [Theory]
    [InlineData("SHA1", "AES", typeof(AESPrivacyProvider))]
    [InlineData("SHA256", "AES128", typeof(AESPrivacyProvider))]
    [InlineData("MD5", "DES", typeof(DESPrivacyProvider))]
    public void BuildPrivacyProvider_AuthPriv_SelectsExpectedPrivacyProvider(string authProto, string privProto, Type expectedPrivType)
    {
        var creds = new SnmpCredentials
        {
            Version = "3",
            Username = "noc-priv",
            AuthProtocol = authProto,
            AuthPassword = "AuthPassword123!",
            PrivProtocol = privProto,
            PrivPassword = "PrivPassword123!"
        };

        var provider = SnmpClientHelper.BuildPrivacyProvider(creds);

        provider.Should().BeOfType(expectedPrivType);
    }
#pragma warning restore CS0618

    [Theory]
    [InlineData("1.3.6.1.6.3.15.1.1.3.0", "unknown user")]
    [InlineData("1.3.6.1.6.3.15.1.1.5.0", "wrong digest")]
    [InlineData("1.3.6.1.6.3.15.1.1.6.0", "decryption")]
    public void ValidateResponsePdu_WhenSnmpV3ReportMessageReturned_ThrowsSecurityError(string usmOid, string expectedFragment)
    {
        var reportVars = new List<Variable> { new(new ObjectIdentifier(usmOid), new Counter32(1)) };
        var reportMsg = new ReportMessage(
            VersionCode.V3,
            Header.Empty,
            SecurityParameters.Create(new OctetString("noc-user")),
            new Scope(new ReportPdu(1, ErrorCode.NoError, 0, reportVars)),
            DefaultPrivacyProvider.DefaultPair,
            null);

        var act = () => SnmpClientHelper.ValidateResponsePdu(reportMsg);

        act.Should().Throw<InvalidOperationException>()
            .Which.Message.Should().ContainEquivalentOf(expectedFragment);
    }

    [Fact]
    public void ValidateResponsePdu_WhenResponseHasNonZeroErrorStatus_ThrowsErrorException()
    {
        var resp = new ResponseMessage(
            1,
            VersionCode.V2,
            new OctetString("public"),
            ErrorCode.NoSuchName,
            1,
            [new Variable(new ObjectIdentifier("1.3.6.1.2.1.1.1.0"))]);

        var act = () => SnmpClientHelper.ValidateResponsePdu(resp);

        act.Should().Throw<ErrorException>();
    }

    [Fact]
    public void ParseLldpNeighbors_ExtractsMacHostnamePortsManagementIpAndInferredType()
    {
        var remVars = new List<Variable>
        {
            // timeMark=0, localPort=24, remIndex=1
            new(new ObjectIdentifier("1.0.8802.1.1.2.1.4.1.1.5.0.24.1"), new OctetString([0xAA, 0xBB, 0xCC, 0x11, 0x22, 0x33])),
            new(new ObjectIdentifier("1.0.8802.1.1.2.1.4.1.1.7.0.24.1"), new OctetString("Gi1/0/48")),
            new(new ObjectIdentifier("1.0.8802.1.1.2.1.4.1.1.9.0.24.1"), new OctetString("AP-A301-UNIFI")),
            new(new ObjectIdentifier("1.0.8802.1.1.2.1.4.1.1.10.0.24.1"), new OctetString("UniFi U6-Pro Access Point"))
        };

        // lldpRemManAddrIfSubtype (col 3) for IPv4 (subtype=1, len=4, 10.10.2.55)
        var manVars = new List<Variable>
        {
            new(new ObjectIdentifier("1.0.8802.1.1.2.1.4.2.1.3.0.24.1.1.4.10.10.2.55"), new Integer32(2))
        };

        var localPorts = new Dictionary<int, string> { [24] = "Gi0/24" };

        var neighbors = SnmpClientHelper.ParseLldpNeighbors(remVars, manVars, localPorts);

        neighbors.Should().ContainSingle();
        var n = neighbors[0];
        n.IpAddress.Should().Be("10.10.2.55");
        n.MacAddress.Should().Be("AA:BB:CC:11:22:33");
        n.Hostname.Should().Be("AP-A301-UNIFI");
        n.LocalPort.Should().Be("Gi0/24");
        n.RemotePort.Should().Be("Gi1/0/48");
        n.InferredType.Should().Be(DeviceType.AccessPoint);
        n.Source.Should().Be(DiscoverySource.LLDP);
    }

    [Fact]
    public void ParseLldpNeighbors_HandlesTimeMarkDriftAndAsciiMacChassisId()
    {
        // lldpRemTable walked with timeMark=100, while lldpRemManAddrTable drifted to timeMark=105
        var remVars = new List<Variable>
        {
            new(new ObjectIdentifier("1.0.8802.1.1.2.1.4.1.1.5.100.12.3"), new OctetString("aa-bb-cc-dd-ee-ff")),
            new(new ObjectIdentifier("1.0.8802.1.1.2.1.4.1.1.9.100.12.3"), new OctetString("SW-EDGE-12"))
        };

        var manVars = new List<Variable>
        {
            new(new ObjectIdentifier("1.0.8802.1.1.2.1.4.2.1.3.105.12.3.1.4.10.10.5.12"), new Integer32(2))
        };

        var neighbors = SnmpClientHelper.ParseLldpNeighbors(remVars, manVars);

        neighbors.Should().ContainSingle();
        neighbors[0].IpAddress.Should().Be("10.10.5.12");
        neighbors[0].MacAddress.Should().Be("AA:BB:CC:DD:EE:FF");
        neighbors[0].Hostname.Should().Be("SW-EDGE-12");
    }

    [Fact]
    public void ParseCdpNeighbors_ExtractsIpv4HostnamePortsPlatformAndInferredType()
    {
        var cdpVars = new List<Variable>
        {
            // ifIndex=10101, deviceIndex=7
            new(new ObjectIdentifier("1.3.6.1.4.1.9.9.23.1.2.1.1.4.10101.7"), new OctetString([10, 10, 1, 25])),
            new(new ObjectIdentifier("1.3.6.1.4.1.9.9.23.1.2.1.1.6.10101.7"), new OctetString("SW-A3-01.campus.local")),
            new(new ObjectIdentifier("1.3.6.1.4.1.9.9.23.1.2.1.1.7.10101.7"), new OctetString("GigabitEthernet1/0/1")),
            new(new ObjectIdentifier("1.3.6.1.4.1.9.9.23.1.2.1.1.8.10101.7"), new OctetString("cisco WS-C2960X-48FPS-L"))
        };

        var ifNames = new Dictionary<int, string> { [10101] = "Te1/1/1" };

        var neighbors = SnmpClientHelper.ParseCdpNeighbors(cdpVars, ifNames);

        neighbors.Should().ContainSingle();
        var n = neighbors[0];
        n.IpAddress.Should().Be("10.10.1.25");
        n.Hostname.Should().Be("SW-A3-01.campus.local");
        n.LocalPort.Should().Be("Te1/1/1");
        n.RemotePort.Should().Be("GigabitEthernet1/0/1");
        n.InferredType.Should().Be(DeviceType.Switch);
        n.Source.Should().Be(DiscoverySource.CDP);
    }

    [Fact]
    public void ParseCdpNeighbors_IgnoresZeroIpAndNonIpv4AddressType()
    {
        var cdpVars = new List<Variable>
        {
            // Entry 1: non-IPv4 address type (2)
            new(new ObjectIdentifier("1.3.6.1.4.1.9.9.23.1.2.1.1.3.10.1"), new Integer32(2)),
            new(new ObjectIdentifier("1.3.6.1.4.1.9.9.23.1.2.1.1.4.10.1"), new OctetString([10, 10, 1, 99])),
            new(new ObjectIdentifier("1.3.6.1.4.1.9.9.23.1.2.1.1.6.10.1"), new OctetString("NON-IPV4")),
            // Entry 2: IPv4 0.0.0.0
            new(new ObjectIdentifier("1.3.6.1.4.1.9.9.23.1.2.1.1.3.10.2"), new Integer32(1)),
            new(new ObjectIdentifier("1.3.6.1.4.1.9.9.23.1.2.1.1.4.10.2"), new OctetString([0, 0, 0, 0])),
            new(new ObjectIdentifier("1.3.6.1.4.1.9.9.23.1.2.1.1.6.10.2"), new OctetString("ZERO-IP"))
        };

        SnmpClientHelper.ParseCdpNeighbors(cdpVars).Should().BeEmpty();
    }
}
