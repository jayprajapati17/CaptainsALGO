using AlgoWorker.Startup;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.Hosting.WindowsServices;

// The Worker process: the Nifty pipelines (BackgroundServices) plus Kestrel for the SignalR hub,
// the command API and the Upstox OAuth callback. Each concern lives in /Startup.

// Hosting as a Windows Service: the service starts in C:\Windows\System32, so pin the working directory and
// content root to the exe's folder -- otherwise appsettings.json isn't found and Serilog's relative "logs/" path
// lands in System32. Harmless when run from Visual Studio / dotnet run.
// Only when started by the Service Control Manager -- under Visual Studio / dotnet run nothing changes.
var runningAsService = WindowsServiceHelpers.IsWindowsService();
if (runningAsService)
    Directory.SetCurrentDirectory(AppContext.BaseDirectory);

var builder = WebApplication.CreateBuilder(new WebApplicationOptions
{
    Args = args,
    ContentRootPath = runningAsService ? AppContext.BaseDirectory : default
});

// Runs as a Windows Service when started by the SCM; a no-op as a console app.
builder.Services.AddWindowsService(o => o.ServiceName = "AlgoWorker");

var dbConfigSource = builder.AddWorkerConfiguration();   // files, env, secrets, then the DB-backed AppSettings layer
builder.ConfigureSerilog();

builder.Services
    .AddWorkerOptions(builder.Configuration)
    .AddSharedInfrastructure(builder.Configuration)
    .AddStrategies(builder.Configuration)
    .AddDashboardChannel(builder.Configuration);

var app = builder.Build();

app.UseCors("DashboardCors");   // must come before endpoint mapping
app.UseServiceKey(app.Configuration, app.Logger);
app.MapWorkerEndpoints(dbConfigSource);

await app.SeedSettingsAsync(dbConfigSource);
await app.CloseOrphanedPositionsAsync();
await app.RestoreCarriedPositionsAsync();

await app.RunAsync();