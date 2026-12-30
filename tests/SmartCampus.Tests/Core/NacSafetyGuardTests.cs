using FluentAssertions;
using SmartCampus.Core.Engines;
using SmartCampus.Core.Enums;
using SmartCampus.Core.Models;

namespace SmartCampus.Tests.Core;

public class NacSafetyGuardTests
{
    [Theory]
    [InlineData("10.10.2.105", "10.10.2.105")]
    [InlineData("  ::ffff:10.10.2.105  ", "10.10.2.105")]
    [InlineData("invalid-ip", null)]
    [InlineData("", null)]
    public void NormalizeIp_UnwrapsIpv4MappedIpv6AndRejectsInvalid(string input, string? expected)
    {
        NacSafetyGuard.NormalizeIp(input).Should().Be(expected);
    }

    [Theory]
    [InlineData("127.0.0.1")]
    [InlineData("::1")]
    [InlineData("0.0.0.0")]
    [InlineData("255.255.255.255")]
    [InlineData("224.0.0.1")]
    [InlineData("169.254.169.254")]
    public void ValidateBlockTarget_RejectsSpecialAndLoopbackAddresses(string specialIp)
    {
        var (allowed, reason) = NacSafetyGuard.ValidateBlockTarget(specialIp, null, [], null, null, []);
        allowed.Should().BeFalse();
        reason.Should().NotBeNullOrWhiteSpace();
    }

    [Fact]
    public void ValidateBlockTarget_PreventsSelfLockout_ServerOperatorWhitelistAndInfrastructure()
    {
        var serverIps = new[] { "10.10.1.10" };
        var managed = new[]
        {
            new NacManagedDeviceSnapshot(1, "FW-01", "Core Firewall", "10.10.1.1", "00:11:22:33:44:01", true, DeviceType.Firewall, AssetStatus.InUse),
            new NacManagedDeviceSnapshot(2, "SW-01", "Core Switch", "10.10.1.2", "00:11:22:33:44:02", false, DeviceType.Switch, AssetStatus.InUse),
            new NacManagedDeviceSnapshot(3, "PC-01", "Lab PC", "10.10.2.50", "00:11:22:33:44:50", false, DeviceType.Workstation, AssetStatus.InUse)
        };

        // Server itself
        NacSafetyGuard.ValidateBlockTarget("10.10.1.10", null, serverIps, "10.10.1.99", null, managed).Allowed.Should().BeFalse();
        // Operator browser IP
        NacSafetyGuard.ValidateBlockTarget("10.10.1.99", null, serverIps, "::ffff:10.10.1.99", null, managed).Allowed.Should().BeFalse();
        // Root Gateway by IP or MAC
        NacSafetyGuard.ValidateBlockTarget("10.10.1.1", null, serverIps, null, null, managed).Allowed.Should().BeFalse();
        NacSafetyGuard.ValidateBlockTarget("10.10.9.9", "00-11-22-33-44-01", serverIps, null, null, managed).Allowed.Should().BeFalse();
        // Core Switch
        NacSafetyGuard.ValidateBlockTarget("10.10.1.2", null, serverIps, null, null, managed).Allowed.Should().BeFalse();
        // Protected CIDR & MAC whitelist
        NacSafetyGuard.ValidateBlockTarget("10.10.5.7", null, serverIps, null, "10.10.5.0/28, AA:BB:CC:DD:EE:FF", managed).Allowed.Should().BeFalse();
        NacSafetyGuard.ValidateBlockTarget("10.10.8.8", "aa-bb-cc-dd-ee-ff", serverIps, null, "10.10.5.0/28, AA:BB:CC:DD:EE:FF", managed).Allowed.Should().BeFalse();

        // Unknown / rogue client IP is allowed to block
        NacSafetyGuard.ValidateBlockTarget("10.10.2.105", "00:1A:2B:3C:20:05", serverIps, "10.10.1.99", "10.10.5.0/28", managed).Allowed.Should().BeTrue();
    }

    [Theory]
    [InlineData("https://192.168.88.1", true)]
    [InlineData("http://10.10.1.1:8080/nac", true)]
    [InlineData("file:///etc/passwd", false)]
    [InlineData("http://169.254.169.254/latest/meta-data", false)]
    [InlineData("https://metadata.google.internal/computeMetadata/v1/", false)]
    [InlineData("http://10.10.1.1\\evil.com", false)]
    [InlineData("http://0.0.0.0/hook", false)]
    public void ValidateExternalEndpointUrl_BlocksSsrfAndInvalidSchemes(string url, bool expectedValid)
    {
        var ok = NacSafetyGuard.ValidateExternalEndpointUrl(url, out _, out _);
        ok.Should().Be(expectedValid);
    }

    [Fact]
    public void BuildCliSuggestions_SanitizesMaliciousPortNameAndFormatsMacSafely()
    {
        var safe = NacSafetyGuard.BuildCliSuggestions("10.10.2.105", "aa-bb-cc-dd-ee-ff", "Gi0/5");
        safe.CiscoIos.Should().Contain("interface Gi0/5").And.Contain("shutdown");
        safe.MikroTik.Should().Contain("address=10.10.2.105").And.Contain("AA:BB:CC:DD:EE:FF");
        safe.WindowsFirewall.Should().Contain("remoteip=10.10.2.105");

        // Malicious port string containing newline/semicolon must be ignored
        var injected = NacSafetyGuard.BuildCliSuggestions("10.10.2.105", "AA:BB:CC:DD:EE:FF", "Gi0/5\nreload\n");
        injected.CiscoIos.Should().NotContain("reload");
        injected.CiscoIos.Should().Contain("aabb.ccdd.eeff");
    }
}
