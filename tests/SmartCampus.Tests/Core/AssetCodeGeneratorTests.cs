using FluentAssertions;
using SmartCampus.Core.Engines;
using SmartCampus.Core.Enums;

namespace SmartCampus.Tests.Core;

public class AssetCodeGeneratorTests
{
    [Fact]
    public void SuggestNext_GeneratesIncrementalPlVp030401Code()
    {
        var existing = new[] { "PC-A201-01", "PC-A201-02", "PC-A201-03", "SW-A1-01" };

        var nextPc = AssetCodeGenerator.SuggestNext(DeviceType.Workstation, "A201-LAB", existing);
        var nextAp = AssetCodeGenerator.SuggestNext(DeviceType.AccessPoint, "A2-HL", existing);

        nextPc.Should().Be("PC-A201-04");
        nextAp.Should().Be("AP-A2-01");
    }

    [Theory]
    [InlineData("---")]
    [InlineData("")]
    [InlineData("   ")]
    public void SuggestNext_WithDashesOrBlankLocationCode_FallsBackToGenWithoutCrashing(string locationCode)
    {
        var code = AssetCodeGenerator.SuggestNext(DeviceType.Workstation, locationCode, []);
        code.Should().Be("PC-GEN-01");
    }

    [Fact]
    public void MacVendorLookup_HandlesBare12HexAndDotSeparatedFormats()
    {
        MacVendorLookup.NormalizeMacAddress("001cb3112233").Should().Be("00:1C:B3:11:22:33");
        MacVendorLookup.NormalizeMacAddress("001c.b311.2233").Should().Be("00:1C:B3:11:22:33");

        var (vendor, _) = MacVendorLookup.Classify("001cb3112233", null, "10.10.1.50");
        vendor.Should().Be("Apple");
    }
}

