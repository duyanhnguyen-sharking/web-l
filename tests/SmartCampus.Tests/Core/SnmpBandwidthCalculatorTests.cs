using FluentAssertions;
using SmartCampus.Core.Engines;

namespace SmartCampus.Tests.Core;

public class SnmpBandwidthCalculatorTests
{
    private readonly SnmpBandwidthCalculator _sut = new();

    [Fact]
    public void CalculateMbps_Valid64BitIncrement_ReturnsExpectedMbps()
    {
        // 125,000,000 bytes in 10 seconds = 1,000,000,000 bits / 10s = 100 Mbps
        var result = _sut.CalculateMbps(1_000_000_000UL, 1_125_000_000UL, TimeSpan.FromSeconds(10));

        result.Should().Be(100.0);
    }

    [Fact]
    public void CalculateMbps_WhenCounterResetOrWrapped_ReturnsNullToAvoidSpike()
    {
        var result = _sut.CalculateMbps(4_290_000_000UL, 5_000UL, TimeSpan.FromSeconds(20), is64BitCounter: false);

        result.Should().BeNull();
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-5)]
    public void CalculateMbps_WhenElapsedZeroOrNegative_ReturnsNull(double seconds)
    {
        var result = _sut.CalculateMbps(1000UL, 2000UL, TimeSpan.FromSeconds(seconds));

        result.Should().BeNull();
    }

    [Fact]
    public void CalculateMbps_WhenNoTraffic_ReturnsZero()
    {
        var result = _sut.CalculateMbps(50_000UL, 50_000UL, TimeSpan.FromSeconds(15));

        result.Should().Be(0.0);
    }
}

