using FluentAssertions;
using SmartCampus.Core.Engines;
using SmartCampus.Core.Models;

namespace SmartCampus.Tests.Core;

public class TopologyAnalyzerTests
{
    private readonly TopologyAnalyzer _sut = new();

    private static TopologyNodeInput Node(int id, bool isRoot = false, bool isDown = false, bool maint = false) =>
        new(id, $"Dev-{id}", $"DEV-{id:D2}", "Tòa A", isRoot, isDown, maint);

    private static TopologyEdgeInput Edge(int id, int a, int b, bool active = true) =>
        new(id, a, b, active);

    [Fact]
    public void Analyze_WhenCoreSwitchDown_IdentifiesCoreAsRootCauseAndSuppressesSubtree()
    {
        // GW(1) -> Core(2)[DOWN] -> SW2(3)[DOWN] -> PC1(4)[DOWN], PC2(5)[DOWN]
        //                       -> AP1(6)[DOWN]
        var nodes = new[]
        {
            Node(1, isRoot: true, isDown: false),
            Node(2, isDown: true),
            Node(3, isDown: true),
            Node(4, isDown: true),
            Node(5, isDown: true),
            Node(6, isDown: true)
        };
        var edges = new[]
        {
            Edge(1, 1, 2),
            Edge(2, 2, 3),
            Edge(3, 3, 4),
            Edge(4, 3, 5),
            Edge(5, 2, 6)
        };

        var result = _sut.Analyze(nodes, edges);

        result.ReachableDeviceIds.Should().BeEquivalentTo([1]);
        result.RootCauseDeviceIds.Should().BeEquivalentTo([2]);
        result.SuppressedToRootCauseMap.Keys.Should().BeEquivalentTo([3, 4, 5, 6]);
        result.SuppressedToRootCauseMap.Values.Should().AllBeEquivalentTo(2);
        result.RootCauseAffectedDevices[2].Should().BeEquivalentTo([3, 4, 5, 6]);
    }

    [Fact]
    public void Analyze_WhenRedundantLinkExists_DoesNotSuppressReachableChild()
    {
        // GW(1) -> CoreA(2)[DOWN] -> SW2(4)[UP]
        // GW(1) -> CoreB(3)[UP]   -> SW2(4)[UP] -> PC1(5)[UP]
        var nodes = new[]
        {
            Node(1, isRoot: true, isDown: false),
            Node(2, isDown: true),
            Node(3, isDown: false),
            Node(4, isDown: false),
            Node(5, isDown: false)
        };
        var edges = new[]
        {
            Edge(1, 1, 2),
            Edge(2, 2, 4),
            Edge(3, 1, 3),
            Edge(4, 3, 4),
            Edge(5, 4, 5)
        };

        var result = _sut.Analyze(nodes, edges);

        result.ReachableDeviceIds.Should().BeEquivalentTo([1, 3, 4, 5]);
        result.RootCauseDeviceIds.Should().BeEquivalentTo([2]);
        result.SuppressedToRootCauseMap.Should().BeEmpty();
        result.RootCauseAffectedDevices[2].Should().BeEmpty();
    }

    [Fact]
    public void Analyze_WithCyclesInTopology_TerminatesCleanlyAndSuppressesIsolatedRing()
    {
        // GW(1) -> SW1(2)[DOWN] -> SW2(3)[DOWN] -> SW3(4)[DOWN] -> SW1(2) (ring cycle)
        var nodes = new[]
        {
            Node(1, isRoot: true, isDown: false),
            Node(2, isDown: true),
            Node(3, isDown: true),
            Node(4, isDown: true)
        };
        var edges = new[]
        {
            Edge(1, 1, 2),
            Edge(2, 2, 3),
            Edge(3, 3, 4),
            Edge(4, 4, 2)
        };

        var result = _sut.Analyze(nodes, edges);

        result.RootCauseDeviceIds.Should().BeEquivalentTo([2]);
        result.SuppressedToRootCauseMap.Keys.Should().BeEquivalentTo([3, 4]);
    }

    [Fact]
    public void Analyze_WhenTwoIndependentBranchesFail_IdentifiesBothAsRootCauses()
    {
        // GW(1) -> Core(2)[UP] -> SW2(3)[DOWN] -> PC1(4)[DOWN]
        //                      -> AP1(5)[DOWN]
        var nodes = new[]
        {
            Node(1, isRoot: true, isDown: false),
            Node(2, isDown: false),
            Node(3, isDown: true),
            Node(4, isDown: true),
            Node(5, isDown: true)
        };
        var edges = new[]
        {
            Edge(1, 1, 2),
            Edge(2, 2, 3),
            Edge(3, 3, 4),
            Edge(4, 2, 5)
        };

        var result = _sut.Analyze(nodes, edges);

        result.ReachableDeviceIds.Should().BeEquivalentTo([1, 2]);
        result.RootCauseDeviceIds.Should().BeEquivalentTo([3, 5]);
        result.SuppressedToRootCauseMap.Should().ContainKey(4).WhoseValue.Should().Be(3);
        result.RootCauseAffectedDevices[5].Should().BeEmpty();
    }

    [Fact]
    public void Analyze_UnwiredStandaloneUnreachableNode_IsTreatedAsRootCause()
    {
        var nodes = new[]
        {
            Node(1, isRoot: true, isDown: false),
            Node(99, isDown: true) // no edges yet
        };

        var result = _sut.Analyze(nodes, []);

        result.ReachableDeviceIds.Should().BeEquivalentTo([1]);
        result.RootCauseDeviceIds.Should().BeEquivalentTo([99]);
        result.SuppressedToRootCauseMap.Should().BeEmpty();
    }

    [Fact]
    public void Analyze_WhenSwitchInMaintenance_SuppressesUnreachableChildrenWithoutFalseRootCause_AndKeepsOnlineChildrenReachable()
    {
        // GW(1) -> SW2(2)[Maintenance] -> PC1(3)[DOWN], PC2(4)[DOWN], PC3(5)[UP]
        var nodes = new[]
        {
            Node(1, isRoot: true, isDown: false),
            Node(2, isDown: false, maint: true),
            Node(3, isDown: true),
            Node(4, isDown: true),
            Node(5, isDown: false)
        };
        var edges = new[]
        {
            Edge(1, 1, 2),
            Edge(2, 2, 3),
            Edge(3, 2, 4),
            Edge(4, 2, 5)
        };

        var result = _sut.Analyze(nodes, edges);

        result.RootCauseDeviceIds.Should().BeEmpty();
        result.ReachableDeviceIds.Should().BeEquivalentTo([1, 2, 5]);
        result.SuppressedToRootCauseMap.Should().ContainKey(3).WhoseValue.Should().Be(2);
        result.SuppressedToRootCauseMap.Should().ContainKey(4).WhoseValue.Should().Be(2);
        result.SuppressedToRootCauseMap.Should().NotContainKey(5);
    }

    [Fact]
    public void Analyze_WhenRedundantHealthyPathBypassesMaintenanceSwitch_UnreachableLeafIsRootCause()
    {
        // GW(1) -> SW2(2)[Maintenance] -> PC1(3)[DOWN]
        // GW(1) -> CoreB(6)[UP]        -> PC1(3)[DOWN]
        var nodes = new[]
        {
            Node(1, isRoot: true, isDown: false),
            Node(2, isDown: false, maint: true),
            Node(6, isDown: false),
            Node(3, isDown: true)
        };
        var edges = new[]
        {
            Edge(1, 1, 2),
            Edge(2, 2, 3),
            Edge(3, 1, 6),
            Edge(4, 6, 3)
        };

        var result = _sut.Analyze(nodes, edges);

        result.ReachableDeviceIds.Should().BeEquivalentTo([1, 2, 6]);
        result.RootCauseDeviceIds.Should().BeEquivalentTo([3]);
        result.SuppressedToRootCauseMap.Should().BeEmpty();
    }
}

