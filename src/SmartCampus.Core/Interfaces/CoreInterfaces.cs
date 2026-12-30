using SmartCampus.Core.Enums;
using SmartCampus.Core.Models;

namespace SmartCampus.Core.Interfaces;

public interface ISecretProtector
{
    string Protect(string plainText);
    string? Unprotect(string? protectedText);
}

public interface IApiKeyHasher
{
    string GeneratePlainKey();
    string ComputeSha256(string plainKey);
    bool Verify(string plainKey, string storedHash);
}

public interface IAuditService
{
    Task LogAsync(string userName, string? userRole, string action, string entityType, string? entityId, string? details = null, string? ipAddress = null, CancellationToken ct = default);
}

public interface IMonitoringEventBus
{
    event Action<MonitoringUpdateEvent>? OnEvent;
    void Publish(MonitoringUpdateEvent evt);
}

public interface IEmailQueue
{
    ValueTask EnqueueAsync(EmailMessage message, CancellationToken ct = default);
    IAsyncEnumerable<EmailMessage> ReadAllAsync(CancellationToken ct = default);
}

public interface IEmailSender
{
    Task<(bool Success, string? Error)> SendAsync(EmailMessage message, CancellationToken ct = default);
    Task<(bool Success, string? Error)> SendTestEmailAsync(SmtpConfig config, string recipient, CancellationToken ct = default);
}

public interface ITopologyAnalyzer
{
    TopologyAnalysisResult Analyze(
        IEnumerable<TopologyNodeInput> nodes,
        IEnumerable<TopologyEdgeInput> edges);
}

public interface ISnmpBandwidthCalculator
{
    double? CalculateMbps(ulong previousOctets, ulong currentOctets, TimeSpan elapsed, bool is64BitCounter = true);
}

public interface ITriggerEvaluator
{
    TriggerEvaluationOutcome Evaluate(TriggerEvaluationInput input, TriggerCounterState state);
    bool ShouldSendAlertEmail(DateTime? lastEmailSentUtc, int cooldownMinutes, DateTime utcNow);
}

public sealed record MonitoringSessionSnapshot(
    MonitoringEnvironment Environment,
    Guid SessionId,
    CancellationToken SessionToken);

public interface IMonitoringModeController
{
    MonitoringEnvironment CurrentEnvironment { get; }
    Guid CurrentSessionId { get; }
    event Action<MonitoringEnvironment, Guid>? OnModeTransitioned;
    MonitoringSessionSnapshot GetSnapshot();
    Task<MonitoringSessionSnapshot> EnsureInitializedAsync(CancellationToken ct = default);
    bool CanRunRealNetworkTasks();
    bool CanRunSimulationTasks();
    bool IsSessionCurrent(Guid sessionId, MonitoringEnvironment expectedEnvironment);
    IDisposable? TryBeginWorkScope(MonitoringEnvironment expectedEnvironment, out MonitoringSessionSnapshot snapshot);
    Task<MonitoringSessionSnapshot> TransitionToAsync(MonitoringEnvironment target, string actorName, CancellationToken ct = default);
}

public interface ISimulationController
{
    Task<bool> IsEnabledAsync(CancellationToken ct = default);
    Task SetEnabledAsync(bool enabled, string actorName, CancellationToken ct = default);
    IReadOnlySet<int> GetForcedDownDeviceIds();
    IReadOnlyDictionary<int, double> GetForcedCpuSpikes();
    Task InjectDeviceOutageAsync(int deviceId, bool isDown, CancellationToken ct = default);
    Task InjectCpuSpikeAsync(int deviceId, double? cpuPercent, CancellationToken ct = default);
    Task ResetAllFaultsAsync(CancellationToken ct = default);
}

public interface ISnmpExternalTargetsProvider
{
    IReadOnlyList<ExternalSnmpRouterTarget> GetExternalSnmpRouters();
}

public interface IDiscoveryRunner
{
    Task<DiscoveryScanResult> RunScanAsync(string triggeredBy, CancellationToken ct = default);
    Task<DiscoveryScanResult> RunZonesScanAsync(IReadOnlyCollection<string>? zoneIds, string triggeredBy, CancellationToken ct = default);
    Task<List<DiscoveredSubnetDto>> DiscoverSubnetsFromSnmpRoutersAsync(CancellationToken ct = default);
}

public interface IRetentionRunner
{
    Task<RetentionRunResult> RunRetentionAsync(CancellationToken ct = default);
}

public interface IAlertEvaluationProcessor
{
    Task ProcessMetricAsync(int deviceId, string metricKey, double value, string unit, DateTime timestampUtc, CancellationToken ct = default);
    Task EvaluateTopologyAndSuppressionAsync(CancellationToken ct = default);
    Task EvaluateAgentHeartbeatsAsync(CancellationToken ct = default);
    Task EvaluateDataFreshnessAsync(CancellationToken ct = default);
}

public interface INetworkAccessEnforcer
{
    Task<NacEnforcementResult> EnforceBlockAsync(NacEnforceRequest request, CancellationToken ct = default);
    Task<NacEnforcementResult> EnforceUnblockAsync(NacEnforceRequest request, CancellationToken ct = default);
    Task<(bool Ok, string Message)> TestConnectionAsync(NacConfig config, CancellationToken ct = default);
}

public interface ITelegramAlertSender
{
    Task<(bool Success, string? Error)> SendMessageAsync(TelegramConfig config, string text, CancellationToken ct = default);
    Task<(bool Success, string? Error)> SendAlertAsync(string title, string body, bool isResolved = false, CancellationToken ct = default);
}

public interface IServiceProbeRunner
{
    Task<int> RunAllChecksAsync(CancellationToken ct = default);
    Task<(bool Success, double LatencyMs, int? StatusCode, string? ResolvedIp, string? Error)> CheckSingleAsync(int targetId, CancellationToken ct = default);
}

