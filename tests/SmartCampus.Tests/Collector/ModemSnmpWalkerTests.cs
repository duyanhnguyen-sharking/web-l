using FluentAssertions;
using Lextm.SharpSnmpLib;
using SmartCampus.Collector.Services;
using SmartCampus.Core.Models;

namespace SmartCampus.Tests.Collector;

public class ModemSnmpWalkerTests
{
    [Fact]
    public void ParseSystemInfo_ExtractsSystemMibCpuAndRam()
    {
        var sysVars = new List<Variable>
        {
            new(new ObjectIdentifier("1.3.6.1.2.1.1.1.0"), new OctetString("RouterOS RB750Gr3")),
            new(new ObjectIdentifier("1.3.6.1.2.1.1.2.0"), new ObjectIdentifier("1.3.6.1.4.1.14988.1")),
            new(new ObjectIdentifier("1.3.6.1.2.1.1.3.0"), new TimeTicks(8640000)), // 86400s = 1 day
            new(new ObjectIdentifier("1.3.6.1.2.1.1.4.0"), new OctetString("noc@campus.local")),
            new(new ObjectIdentifier("1.3.6.1.2.1.1.5.0"), new OctetString("GW-FPT-CORE")),
            new(new ObjectIdentifier("1.3.6.1.2.1.1.6.0"), new OctetString("Phong Mang"))
        };

        var procVars = new List<Variable>
        {
            new(new ObjectIdentifier("1.3.6.1.2.1.25.3.3.1.2.1"), new Integer32(20)),
            new(new ObjectIdentifier("1.3.6.1.2.1.25.3.3.1.2.2"), new Integer32(40))
        };

        var storageVars = new List<Variable>
        {
            new(new ObjectIdentifier("1.3.6.1.2.1.25.2.3.1.2.1"), new ObjectIdentifier("1.3.6.1.2.1.25.2.1.2")), // hrStorageRam
            new(new ObjectIdentifier("1.3.6.1.2.1.25.2.3.1.3.1"), new OctetString("main memory")),
            new(new ObjectIdentifier("1.3.6.1.2.1.25.2.3.1.4.1"), new Integer32(1024)),
            new(new ObjectIdentifier("1.3.6.1.2.1.25.2.3.1.5.1"), new Integer32(262144)), // 256 MB
            new(new ObjectIdentifier("1.3.6.1.2.1.25.2.3.1.6.1"), new Integer32(131072))  // 128 MB
        };

        var info = ModemSnmpWalker.ParseSystemInfo(sysVars, procVars, storageVars);

        info.SysName.Should().Be("GW-FPT-CORE");
        info.SysDescr.Should().Be("RouterOS RB750Gr3");
        info.UptimeSeconds.Should().Be(86400);
        info.CpuPercent.Should().Be(30.0);
        info.MemoryTotalMb.Should().Be(256.0);
        info.MemoryUsedMb.Should().Be(128.0);
        info.MemoryPercent.Should().Be(50.0);
    }

    [Fact]
    public void ParseSystemInfo_PrefersPhysicalMemoryOverBuffersAndCachedMemory()
    {
        var storageVars = new List<Variable>
        {
            // Index 1: Memory buffers (hrStorageRam OID, appears first on Linux net-snmp)
            new(new ObjectIdentifier("1.3.6.1.2.1.25.2.3.1.2.1"), new ObjectIdentifier("1.3.6.1.2.1.25.2.1.2")),
            new(new ObjectIdentifier("1.3.6.1.2.1.25.2.3.1.3.1"), new OctetString("Memory buffers")),
            new(new ObjectIdentifier("1.3.6.1.2.1.25.2.3.1.4.1"), new Integer32(1024)),
            new(new ObjectIdentifier("1.3.6.1.2.1.25.2.3.1.5.1"), new Integer32(10240)),
            new(new ObjectIdentifier("1.3.6.1.2.1.25.2.3.1.6.1"), new Integer32(1024)),

            // Index 2: Physical memory (actual RAM: 512 MB, 256 MB used -> 50%)
            new(new ObjectIdentifier("1.3.6.1.2.1.25.2.3.1.2.2"), new ObjectIdentifier("1.3.6.1.2.1.25.2.1.2")),
            new(new ObjectIdentifier("1.3.6.1.2.1.25.2.3.1.3.2"), new OctetString("Physical memory")),
            new(new ObjectIdentifier("1.3.6.1.2.1.25.2.3.1.4.2"), new Integer32(1024)),
            new(new ObjectIdentifier("1.3.6.1.2.1.25.2.3.1.5.2"), new Integer32(524288)),
            new(new ObjectIdentifier("1.3.6.1.2.1.25.2.3.1.6.2"), new Integer32(262144))
        };

        var info = ModemSnmpWalker.ParseSystemInfo([], [], storageVars);

        info.MemoryTotalMb.Should().Be(512.0);
        info.MemoryUsedMb.Should().Be(256.0);
        info.MemoryPercent.Should().Be(50.0);
    }

    [Fact]
    public void ParseInterfaces_Prefers64BitCountersAndClassifiesWanLanWifiLoopback()
    {
        var ifTable = new List<Variable>
        {
            // ifIndex 1: WAN PPPoE (64-bit available via ifXTable)
            new(new ObjectIdentifier("1.3.6.1.2.1.2.2.1.2.1"), new OctetString("pppoe-wan")),
            new(new ObjectIdentifier("1.3.6.1.2.1.2.2.1.3.1"), new Integer32(6)),
            new(new ObjectIdentifier("1.3.6.1.2.1.2.2.1.5.1"), new Gauge32(1000000000)),
            new(new ObjectIdentifier("1.3.6.1.2.1.2.2.1.6.1"), new OctetString(new byte[] { 0x4C, 0x5E, 0x0C, 0x11, 0x22, 0x01 })),
            new(new ObjectIdentifier("1.3.6.1.2.1.2.2.1.8.1"), new Integer32(1)),
            new(new ObjectIdentifier("1.3.6.1.2.1.2.2.1.10.1"), new Counter32(1000)),
            new(new ObjectIdentifier("1.3.6.1.2.1.2.2.1.16.1"), new Counter32(2000)),

            // ifIndex 2: LAN port (only 32-bit counters)
            new(new ObjectIdentifier("1.3.6.1.2.1.2.2.1.2.2"), new OctetString("ether2")),
            new(new ObjectIdentifier("1.3.6.1.2.1.2.2.1.3.2"), new Integer32(6)),
            new(new ObjectIdentifier("1.3.6.1.2.1.2.2.1.5.2"), new Gauge32(1000000000)),
            new(new ObjectIdentifier("1.3.6.1.2.1.2.2.1.8.2"), new Integer32(1)),
            new(new ObjectIdentifier("1.3.6.1.2.1.2.2.1.10.2"), new Counter32(55000)),
            new(new ObjectIdentifier("1.3.6.1.2.1.2.2.1.16.2"), new Counter32(77000)),

            // ifIndex 3: Wi-Fi 5G
            new(new ObjectIdentifier("1.3.6.1.2.1.2.2.1.2.3"), new OctetString("wlan1")),
            new(new ObjectIdentifier("1.3.6.1.2.1.2.2.1.3.3"), new Integer32(71)),
            new(new ObjectIdentifier("1.3.6.1.2.1.2.2.1.8.3"), new Integer32(1)),

            // ifIndex 4: Loopback
            new(new ObjectIdentifier("1.3.6.1.2.1.2.2.1.2.4"), new OctetString("lo")),
            new(new ObjectIdentifier("1.3.6.1.2.1.2.2.1.3.4"), new Integer32(24)),
            new(new ObjectIdentifier("1.3.6.1.2.1.2.2.1.8.4"), new Integer32(1))
        };

        var ifXTable = new List<Variable>
        {
            new(new ObjectIdentifier("1.3.6.1.2.1.31.1.1.1.1.1"), new OctetString("wan-fpt")),
            new(new ObjectIdentifier("1.3.6.1.2.1.31.1.1.1.6.1"), new Counter64(9_000_000_000UL)),
            new(new ObjectIdentifier("1.3.6.1.2.1.31.1.1.1.10.1"), new Counter64(4_000_000_000UL)),
            new(new ObjectIdentifier("1.3.6.1.2.1.31.1.1.1.15.1"), new Gauge32(1000))
        };

        var list = ModemSnmpWalker.ParseInterfaces(ifTable, ifXTable);

        list.Should().HaveCount(4);

        var wan = list.Single(x => x.IfIndex == 1);
        wan.Name.Should().Be("wan-fpt");
        wan.PortCategory.Should().Be("WAN");
        wan.Is64BitCounter.Should().BeTrue();
        wan.InOctets.Should().Be(9_000_000_000UL);
        wan.MacAddress.Should().Be("4C:5E:0C:11:22:01");

        var lan = list.Single(x => x.IfIndex == 2);
        lan.PortCategory.Should().Be("LAN");
        lan.Is64BitCounter.Should().BeFalse();
        lan.InOctets.Should().Be(55000UL);

        list.Single(x => x.IfIndex == 3).PortCategory.Should().Be("Wi-Fi");
        list.Single(x => x.IfIndex == 4).IsVirtualOrLoopback.Should().BeTrue();
    }

    [Fact]
    public void ParseInterfaces_DoesNotMisclassifyWindowsLocalAreaConnectionOrBroadcomNic()
    {
        var ifTable = new List<Variable>
        {
            new(new ObjectIdentifier("1.3.6.1.2.1.2.2.1.2.10"), new OctetString("Local Area Connection")),
            new(new ObjectIdentifier("1.3.6.1.2.1.2.2.1.3.10"), new Integer32(6)),
            new(new ObjectIdentifier("1.3.6.1.2.1.2.2.1.8.10"), new Integer32(1)),

            new(new ObjectIdentifier("1.3.6.1.2.1.2.2.1.2.11"), new OctetString("Broadcom NetXtreme Gigabit Ethernet")),
            new(new ObjectIdentifier("1.3.6.1.2.1.2.2.1.3.11"), new Integer32(6)),
            new(new ObjectIdentifier("1.3.6.1.2.1.2.2.1.8.11"), new Integer32(1)),

            new(new ObjectIdentifier("1.3.6.1.2.1.2.2.1.2.12"), new OctetString("br-lan")),
            new(new ObjectIdentifier("1.3.6.1.2.1.2.2.1.3.12"), new Integer32(6)),
            new(new ObjectIdentifier("1.3.6.1.2.1.2.2.1.8.12"), new Integer32(1))
        };

        var list = ModemSnmpWalker.ParseInterfaces(ifTable, []);

        var winLan = list.Single(x => x.IfIndex == 10);
        winLan.IsVirtualOrLoopback.Should().BeFalse();
        winLan.PortCategory.Should().Be("LAN");

        var broadcom = list.Single(x => x.IfIndex == 11);
        broadcom.IsVirtualOrLoopback.Should().BeFalse();
        broadcom.PortCategory.Should().Be("LAN");

        var bridge = list.Single(x => x.IfIndex == 12);
        bridge.PortCategory.Should().Be("Bridge/VLAN");
    }

    [Fact]
    public void ParseConnectedClients_CorrelatesArpWithBridgePortsAndFiltersInvalidEntries()
    {
        var interfaces = new List<ModemInterfaceEntry>
        {
            new() { IfIndex = 10, Name = "br-lan", PortCategory = "Bridge/VLAN", MacAddress = "4C:5E:0C:AA:BB:CC" },
            new() { IfIndex = 2, Name = "ether2", PortCategory = "LAN" },
            new() { IfIndex = 3, Name = "wlan0", PortCategory = "Wi-Fi" }
        };

        // Bridge port 1 -> ifIndex 2 (ether2), Bridge port 2 -> ifIndex 3 (wlan0)
        var bridgeMap = new List<Variable>
        {
            new(new ObjectIdentifier("1.3.6.1.2.1.17.1.4.1.2.1"), new Integer32(2)),
            new(new ObjectIdentifier("1.3.6.1.2.1.17.1.4.1.2.2"), new Integer32(3))
        };

        // ARP entries on br-lan (ifIndex 10)
        var arpVars = new List<Variable>
        {
            // Client 1: Apple device 192.168.1.25 (MAC 28:CF:E9:11:22:33) -> matches Bridge port 2 (wlan0)
            new(new ObjectIdentifier("1.3.6.1.2.1.4.22.1.2.10.192.168.1.25"), new OctetString(new byte[] { 0x28, 0xCF, 0xE9, 0x11, 0x22, 0x33 })),
            new(new ObjectIdentifier("1.3.6.1.2.1.4.22.1.4.10.192.168.1.25"), new Integer32(3)), // dynamic

            // Invalid ARP entry (type=2) -> must be skipped
            new(new ObjectIdentifier("1.3.6.1.2.1.4.22.1.2.10.192.168.1.99"), new OctetString(new byte[] { 0x00, 0x1B, 0x21, 0x01, 0x02, 0x03 })),
            new(new ObjectIdentifier("1.3.6.1.2.1.4.22.1.4.10.192.168.1.99"), new Integer32(2)),

            // Router's own MAC -> must be filtered out
            new(new ObjectIdentifier("1.3.6.1.2.1.4.22.1.2.10.192.168.1.1"), new OctetString(new byte[] { 0x4C, 0x5E, 0x0C, 0xAA, 0xBB, 0xCC })),
            new(new ObjectIdentifier("1.3.6.1.2.1.4.22.1.4.10.192.168.1.1"), new Integer32(4))
        };

        // Bridge FDB:
        // - 28:CF:E9:11:22:33 (decimal: 40.207.233.17.34.51) on bridge port 2 (wlan0)
        // - 48:4D:7E:01:02:03 (decimal: 72.77.126.1.2.3) pure L2 device on bridge port 1 (ether2)
        var fdbVars = new List<Variable>
        {
            new(new ObjectIdentifier("1.3.6.1.2.1.17.4.3.1.2.40.207.233.17.34.51"), new Integer32(2)),
            new(new ObjectIdentifier("1.3.6.1.2.1.17.4.3.1.3.40.207.233.17.34.51"), new Integer32(3)), // learned
            new(new ObjectIdentifier("1.3.6.1.2.1.17.4.3.1.2.72.77.126.1.2.3"), new Integer32(1)),
            new(new ObjectIdentifier("1.3.6.1.2.1.17.4.3.1.3.72.77.126.1.2.3"), new Integer32(3))
        };

        var clients = ModemSnmpWalker.ParseConnectedClients(
            arpVars,
            [],
            bridgeMap,
            fdbVars,
            [],
            interfaces,
            DateTime.UtcNow);

        clients.Should().HaveCount(2);

        var apple = clients.Single(c => c.IpAddress == "192.168.1.25");
        apple.MacAddress.Should().Be("28:CF:E9:11:22:33");
        apple.Vendor.Should().Be("Apple");
        apple.InterfaceName.Should().Be("wlan0");
        apple.BridgePortLabel.Should().Be("wlan0 (Port 2)");
        apple.Source.Should().Be("ARP + Bridge");

        var l2Only = clients.Single(c => string.IsNullOrEmpty(c.IpAddress));
        l2Only.MacAddress.Should().Be("48:4D:7E:01:02:03");
        l2Only.Vendor.Should().Be("Dell");
        l2Only.InterfaceName.Should().Be("ether2");
        l2Only.Source.Should().Be("Bridge MAC (FDB)");
    }

    [Fact]
    public void ParseConnectedClients_AllowsValidCampusSupernetDotZeroAndDot255HostIps()
    {
        var interfaces = new List<ModemInterfaceEntry>
        {
            new() { IfIndex = 2, Name = "vlan10", PortCategory = "Bridge/VLAN" }
        };

        // Valid unicast host IPs inside 10.10.0.0/22: 10.10.1.0 and 10.10.1.255
        var arpVars = new List<Variable>
        {
            new(new ObjectIdentifier("1.3.6.1.2.1.4.22.1.2.2.10.10.1.0"), new OctetString(new byte[] { 0x28, 0xCF, 0xE9, 0x00, 0x01, 0x00 })),
            new(new ObjectIdentifier("1.3.6.1.2.1.4.22.1.4.2.10.10.1.0"), new Integer32(3)),
            new(new ObjectIdentifier("1.3.6.1.2.1.4.22.1.2.2.10.10.1.255"), new OctetString(new byte[] { 0x28, 0xCF, 0xE9, 0x00, 0x01, 0xFF })),
            new(new ObjectIdentifier("1.3.6.1.2.1.4.22.1.4.2.10.10.1.255"), new Integer32(3)),
            // Broadcast MAC must still be rejected
            new(new ObjectIdentifier("1.3.6.1.2.1.4.22.1.2.2.10.10.3.255"), new OctetString(new byte[] { 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF })),
            new(new ObjectIdentifier("1.3.6.1.2.1.4.22.1.4.2.10.10.3.255"), new Integer32(4))
        };

        var clients = ModemSnmpWalker.ParseConnectedClients(arpVars, [], [], [], [], interfaces, DateTime.UtcNow);

        clients.Select(c => c.IpAddress).Should().BeEquivalentTo(["10.10.1.0", "10.10.1.255"]);
    }

    [Fact]
    public void BuildDiagnosticMessage_Timeout_MentionsFptBridgeModeHint_AndDoesNotLeakCommunity()
    {
        var (msg, hint) = ModemSnmpWalker.BuildDiagnosticMessage(
            new TimeoutException("Request timed out"),
            "192.168.1.1",
            161,
            new SnmpCredentials { Version = "2c", Community = "SuperSecretComm99!" });

        msg.Should().Contain("192.168.1.1:161");
        hint.Should().Contain("Bridge Mode");
        hint.Should().Contain("FPT");
        msg.Should().NotContain("SuperSecretComm99!");
        hint.Should().NotContain("SuperSecretComm99!");
    }
}
