using SmartCampus.Core.Enums;
using SmartCampus.Core.Interfaces;
using SmartCampus.Core.Models;

namespace SmartCampus.Core.Engines;

public sealed class TriggerEvaluator : ITriggerEvaluator
{
    public TriggerEvaluationOutcome Evaluate(TriggerEvaluationInput input, TriggerCounterState state)
    {
        if (input.IsInMaintenance)
        {
            return new TriggerEvaluationOutcome(TriggerTransition.None, state.ActiveSeverity, false, "Thiết bị đang bảo trì");
        }

        if (!double.IsFinite(input.MetricValue))
        {
            return new TriggerEvaluationOutcome(TriggerTransition.None, state.ActiveSeverity, false, "Giá trị chỉ số không hợp lệ");
        }

        var breachSeverity = GetBreachSeverity(input);
        var isBreaching = breachSeverity is not null;

        // Edge case: Firewall blocks ICMP ping, but SmartCampus.Agent is still sending heartbeats
        if (input.IsIcmpRule && isBreaching && input.IsAgentOnline)
        {
            state.ConsecutiveBreaches = 0;
            state.ConsecutiveRecoveries = 0;
            state.ActiveSeverity = null;
            return new TriggerEvaluationOutcome(
                TriggerTransition.IcmpBlockedAgentOnline,
                null,
                false,
                "ICMP bị chặn (Agent Online)");
        }

        var breachesRequired = Math.Max(1, input.ConsecutiveBreachesRequired);
        var recoveryRequired = Math.Max(1, input.RecoveryCountRequired);

        if (isBreaching)
        {
            state.ConsecutiveBreaches++;
            state.ConsecutiveRecoveries = 0;

            if (state.ConsecutiveBreaches >= breachesRequired)
            {
                var previous = state.ActiveSeverity;
                if (previous is null || breachSeverity!.Value != previous.Value)
                {
                    state.ActiveSeverity = breachSeverity;
                    return new TriggerEvaluationOutcome(TriggerTransition.OpenedOrEscalated, breachSeverity, true);
                }
            }

            return new TriggerEvaluationOutcome(TriggerTransition.None, state.ActiveSeverity, true);
        }

        // Healthy sample
        state.ConsecutiveBreaches = 0;

        if (state.ActiveSeverity is not null)
        {
            state.ConsecutiveRecoveries++;
            if (state.ConsecutiveRecoveries >= recoveryRequired)
            {
                state.ActiveSeverity = null;
                state.ConsecutiveRecoveries = 0;
                return new TriggerEvaluationOutcome(TriggerTransition.Resolved, null, false);
            }
        }

        return new TriggerEvaluationOutcome(TriggerTransition.None, state.ActiveSeverity, false);
    }

    public bool ShouldSendAlertEmail(DateTime? lastEmailSentUtc, int cooldownMinutes, DateTime utcNow)
    {
        if (lastEmailSentUtc is null)
            return true;

        var effectiveCooldown = Math.Max(1, cooldownMinutes);
        return (utcNow - lastEmailSentUtc.Value).TotalMinutes >= effectiveCooldown;
    }

    private static AlertSeverity? GetBreachSeverity(TriggerEvaluationInput input)
    {
        if (input.CriticalThreshold.HasValue && Matches(input.MetricValue, input.Operator, input.CriticalThreshold.Value))
            return AlertSeverity.Critical;

        if (input.WarningThreshold.HasValue && Matches(input.MetricValue, input.Operator, input.WarningThreshold.Value))
            return AlertSeverity.Warning;

        return null;
    }

    private static bool Matches(double value, ComparisonOperator op, double threshold) => op switch
    {
        ComparisonOperator.GreaterThan => value > threshold,
        ComparisonOperator.GreaterThanOrEqual => value >= threshold,
        ComparisonOperator.LessThan => value < threshold,
        ComparisonOperator.LessThanOrEqual => value <= threshold,
        ComparisonOperator.Equal => Math.Abs(value - threshold) < 0.0001,
        _ => false
    };
}

