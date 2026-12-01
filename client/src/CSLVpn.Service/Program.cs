using CSLVpn.Service;

var builder = Host.CreateApplicationBuilder(args);
var settingsPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "CSL VPN", "clientsettings.json");
builder.Configuration.AddJsonFile(settingsPath, optional: true, reloadOnChange: true);
builder.Configuration.AddEnvironmentVariables();
builder.Services.AddWindowsService(options =>
{
    options.ServiceName = "CSL VPN Client";
});
builder.Services.AddSingleton<SoftEtherVpnClient>();
builder.Services.AddHostedService<VpnWorker>();

await builder.Build().RunAsync();
