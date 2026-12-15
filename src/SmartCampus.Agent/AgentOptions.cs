namespace SmartCampus.Agent;

public sealed class AgentOptions
{
    public const string SectionName = "SmartCampusAgent";

    public string ServerUrl { get; set; } = "http://localhost:5080";
    public string ApiKey { get; set; } = string.Empty;
    public int IntervalSeconds { get; set; } = 20;
    public List<string> MonitoredServices { get; set; } = [];
    public bool AutoUpdateEnabled { get; set; } = true;
    public int UpdateCheckIntervalMinutes { get; set; } = 30;
}
