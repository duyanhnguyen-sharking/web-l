using Microsoft.Extensions.Hosting.WindowsServices;
using SmartCampus.Agent;
using SmartCampus.Agent.Collectors;
using SmartCampus.Agent.Installer;
using SmartCampus.Agent.Services;
using SmartCampus.Core.Engines;

if (OperatingSystem.IsWindows())
{
    // 1. Self-Update swap mode: SmartCampusAgent-update.exe --apply-update "<targetExe>" "<serviceName>"
    if (args.Length >= 3 && args[0].Equals("--apply-update", StringComparison.OrdinalIgnoreCase))
    {
        return await AgentSelfInstaller.RunApplyUpdateAsync(args[1], args[2]);
    }

    // 2. Self-Uninstall mode: SmartCampus.Agent.exe --uninstall [/silent]
    if (args.Any(a => a.Equals("--uninstall", StringComparison.OrdinalIgnoreCase)
                   || a.Equals("/uninstall", StringComparison.OrdinalIgnoreCase)))
    {
        return AgentSelfInstaller.RunUninstall(args);
    }

    // 3. Single-file Self-Install mode (triggered automatically when double-clicking a Web-downloaded .exe
    //    with embedded config trailer, or explicitly via --install)
    var isService = WindowsServiceHelpers.IsWindowsService()
                 || args.Any(a => a.Equals("--run-service", StringComparison.OrdinalIgnoreCase));
    var isConsole = args.Any(a => a.Equals("--console", StringComparison.OrdinalIgnoreCase));
    var forceInstall = args.Any(a => a.Equals("--install", StringComparison.OrdinalIgnoreCase)
                                  || a.Equals("/install", StringComparison.OrdinalIgnoreCase));

    if (!isService && !isConsole)
    {
        var embedded = AgentConfigTrailer.TryReadFromFile(Environment.ProcessPath);
        if (forceInstall || embedded is not null)
        {
            return await AgentSelfInstaller.RunInstallAsync(args, embedded);
        }
    }
}

var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings
{
    Args = args,
    ContentRootPath = AppContext.BaseDirectory
});

builder.Services.AddWindowsService(options =>
{
    options.ServiceName = AgentSelfInstaller.ServiceName;
});
builder.Services.AddSystemd();

builder.Services.Configure<AgentOptions>(builder.Configuration.GetSection(AgentOptions.SectionName));
builder.Services.AddHttpClient("SmartCampusServer", client =>
{
    client.Timeout = TimeSpan.FromSeconds(15);
});
builder.Services.AddHttpClient("SmartCampusUpdate", client =>
{
    client.Timeout = TimeSpan.FromMinutes(3);
});
builder.Services.AddSingleton<SystemMetricsCollector>();
builder.Services.AddSingleton<LocalLanProbeCollector>();
builder.Services.AddSingleton<LocalWebActivityCollector>();
builder.Services.AddSingleton<AgentSelfUpdater>();
builder.Services.AddHostedService<Worker>();

var host = builder.Build();
host.Run();
return 0;
