using FluentAssertions;
using SmartCampus.Core.Engines;
using SmartCampus.Core.Enums;
using SmartCampus.Core.Models;

namespace SmartCampus.Tests.Core;

public class TriggerEvaluatorTests
{
    private readonly TriggerEvaluator _sut = new();

    [Fact]
    public void Evaluate_AntiFlapping_RequiresThreeConsecutiveBreachesToOpenAndTwoHealthyToResolve()
    {
        var state = new TriggerCounterState();
        TriggerEvaluationInput Sample(double v) => new(v, ComparisonOperator.GreaterThanOrEqual, 80, 95, 3, 2, false);

        // 2 breaches then 1 healthy -> never opens (flapping filtered)
        _sut.Evaluate(Sample(96), state).Transition.Should().Be(TriggerTransition.None);
        _sut.Evaluate(Sample(97), state).Transition.Should().Be(TriggerTransition.None);
        _sut.Evaluate(Sample(40), state).Transition.Should().Be(TriggerTransition.None);
        state.ConsecutiveBreaches.Should().Be(0);

        // 3 consecutive breaches -> opens Critical
        _sut.Evaluate(Sample(96), state).Transition.Should().Be(TriggerTransition.None);
        _sut.Evaluate(Sample(97), state).Transition.Should().Be(TriggerTransition.None);
        var opened = _sut.Evaluate(Sample(98), state);
        opened.Transition.Should().Be(TriggerTransition.OpenedOrEscalated);
        opened.Severity.Should().Be(AlertSeverity.Critical);

        // 1 healthy -> not resolved yet; 2nd healthy -> Resolved
        _sut.Evaluate(Sample(30), state).Transition.Should().Be(TriggerTransition.None);
        var resolved = _sut.Evaluate(Sample(28), state);
        resolved.Transition.Should().Be(TriggerTransition.Resolved);
        state.ActiveSeverity.Should().BeNull();
    }

    [Fact]
    public void Evaluate_WhenFirewallBlocksIcmpButAgentOnline_ReturnsIcmpBlockedInsteadOfCriticalOutage()
    {
        var state = new TriggerCounterState();
        var input = new TriggerEvaluationInput(
            MetricValue: 100,
            Operator: ComparisonOperator.GreaterThanOrEqual,
            WarningThreshold: 50,
            CriticalThreshold: 100,
            ConsecutiveBreachesRequired: 1,
            RecoveryCountRequired: 2,
            IsInMaintenance: false,
            IsIcmpRule: true,
            IsAgentOnline: true);

        var outcome = _sut.Evaluate(input, state);

        outcome.Transition.Should().Be(TriggerTransition.IcmpBlockedAgentOnline);
        outcome.Note.Should().Contain("Agent Online");
        state.ActiveSeverity.Should().BeNull();
    }

    [Fact]
    public void Evaluate_WhenInMaintenanceMode_SuppressesAllTriggerTransitions()
    {
        var state = new TriggerCounterState();
        var input = new TriggerEvaluationInput(100, ComparisonOperator.GreaterThanOrEqual, 50, 100, 1, 1, IsInMaintenance: true);

        var outcome = _sut.Evaluate(input, state);

        outcome.Transition.Should().Be(TriggerTransition.None);
        state.ActiveSeverity.Should().BeNull();
    }

    [Fact]
    public void ShouldSendAlertEmail_EnforcesCooldownPeriod()
    {
        var now = new DateTime(2026, 12, 14, 12, 0, 0, DateTimeKind.Utc);

        _sut.ShouldSendAlertEmail(null, 30, now).Should().BeTrue();
        _sut.ShouldSendAlertEmail(now.AddMinutes(-15), 30, now).Should().BeFalse();
        _sut.ShouldSendAlertEmail(now.AddMinutes(-30), 30, now).Should().BeTrue();
    }

    [Fact]
    public void Evaluate_IcmpBlockedAgentOnline_ClearsActiveSeverity_SoSubsequentOutageReopensAlert()
    {
        var state = new TriggerCounterState();
        TriggerEvaluationInput IcmpSample(double loss, bool agentOnline) => new(
            MetricValue: loss,
            Operator: ComparisonOperator.GreaterThanOrEqual,
            WarningThreshold: 50,
            CriticalThreshold: 100,
            ConsecutiveBreachesRequired: 2,
            RecoveryCountRequired: 2,
            IsInMaintenance: false,
            IsIcmpRule: true,
            IsAgentOnline: agentOnline);

        // 1. Real outage (Agent offline, ICMP 100%) -> opens Critical
        _sut.Evaluate(IcmpSample(100, agentOnline: false), state).Transition.Should().Be(TriggerTransition.None);
        var opened1 = _sut.Evaluate(IcmpSample(100, agentOnline: false), state);
        opened1.Transition.Should().Be(TriggerTransition.OpenedOrEscalated);
        opened1.Severity.Should().Be(AlertSeverity.Critical);
        state.ActiveSeverity.Should().Be(AlertSeverity.Critical);

        // 2. Agent comes back online while Firewall still blocks ICMP -> clears ActiveSeverity
        var blocked = _sut.Evaluate(IcmpSample(100, agentOnline: true), state);
        blocked.Transition.Should().Be(TriggerTransition.IcmpBlockedAgentOnline);
        state.ActiveSeverity.Should().BeNull();
        state.ConsecutiveBreaches.Should().Be(0);
        state.ConsecutiveRecoveries.Should().Be(0);

        // 3. Subsequent real outage (Agent offline again, ICMP 100%) -> MUST reopen Critical alert
        _sut.Evaluate(IcmpSample(100, agentOnline: false), state).Transition.Should().Be(TriggerTransition.None);
        var opened2 = _sut.Evaluate(IcmpSample(100, agentOnline: false), state);
        opened2.Transition.Should().Be(TriggerTransition.OpenedOrEscalated);
        opened2.Severity.Should().Be(AlertSeverity.Critical);
    }

    [Theory]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    [InlineData(double.NegativeInfinity)]
    public void Evaluate_NonFiniteMetricValues_DoNotFalselyResolveActiveAlert(double badValue)
    {
        var state = new TriggerCounterState { ActiveSeverity = AlertSeverity.Critical, ConsecutiveBreaches = 3 };
        var input = new TriggerEvaluationInput(badValue, ComparisonOperator.GreaterThanOrEqual, 80, 95, 3, 1, false);

        var outcome = _sut.Evaluate(input, state);

        outcome.Transition.Should().Be(TriggerTransition.None);
        state.ActiveSeverity.Should().Be(AlertSeverity.Critical);
        state.ConsecutiveRecoveries.Should().Be(0);
    }
}

