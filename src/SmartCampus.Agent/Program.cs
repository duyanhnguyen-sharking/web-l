using SmartCampus.Agent;
using SmartCampus.Agent.Collectors;

var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings
{
    Args = args,
    ContentRootPath = AppContext.BaseDirectory
});

builder.Services.AddWindowsService(options =>
{
    options.ServiceName = "SmartCampusMonitorAgent";
});
builder.Services.AddSystemd();

builder.Services.Configure<AgentOptions>(builder.Configuration.GetSection(AgentOptions.SectionName));
builder.Services.AddHttpClient("SmartCampusServer", client =>
{
    client.Timeout = TimeSpan.FromSeconds(10);
});
builder.Services.AddSingleton<SystemMetricsCollector>();
builder.Services.AddHostedService<Worker>();

var host = builder.Build();
host.Run();
