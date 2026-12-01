using CSL.Vpn.WindowsService;
using Microsoft.Extensions.Hosting.WindowsServices;

var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings
{
    Args = args,
    // Windows services start with System32 as their working directory.
    // Load appsettings.json beside the installed executable instead.
    ContentRootPath = AppContext.BaseDirectory,
});
builder.Services.AddWindowsService(options =>
{
    options.ServiceName = "CSL VPN Agent";
});

var baseUrl = builder.Configuration["ControlPlane:BaseUrl"] ?? "https://v.csl.by";
builder.Services.AddHttpClient<ControlPlaneClient>(client =>
{
    client.BaseAddress = new Uri(baseUrl);
    client.Timeout = TimeSpan.FromSeconds(15);
});

builder.Services.AddHttpClient("github-updates", client =>
{
    client.DefaultRequestHeaders.UserAgent.ParseAdd("CSL-VPN-Updater/1.0");
    client.Timeout = TimeSpan.FromMinutes(10);
});
builder.Services.AddSingleton<ClientIdentityStore>();
builder.Services.AddSingleton<ClientState>();
builder.Services.AddSingleton<CSL.Vpn.WindowsService.Tunnel.SoftEtherTunnelManager>();
builder.Services.AddHostedService<Worker>();
builder.Services.AddHostedService<ClientUpdateService>();

await builder.Build().RunAsync();
