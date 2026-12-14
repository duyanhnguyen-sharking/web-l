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
}

