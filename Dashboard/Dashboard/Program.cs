using AlgoData.Data;
using Microsoft.Extensions.Hosting.WindowsServices;

// Hosting as a Windows Service: the service starts in C:\Windows\System32, so pin the working directory and
// content root to the exe's folder (appsettings.json, Views, wwwroot are found there). Harmless under Visual Studio.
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
builder.Services.AddWindowsService(o => o.ServiceName = "AlgoDashboard");

// ---- MVC ----
builder.Services.AddControllersWithViews();

// ---- Shared database (NiftyBot.Shared) -- same connection string as the
// Worker Service, both apps must point at the SAME database. Not queried yet
// in this task (History/Signals Log/CPR pages come in Tasks 10/11), but wired
// up now since it's part of this task's scope ("NiftyBot.Shared reference").
builder.Services.AddNiftyBotDatabase(builder.Configuration["NiftyBot:ConnectionString"]!);

// ---- Worker Service base URL -- everything the Dashboard needs from the
// Worker (SignalR hub for live updates, Command API for manual close,
// token-status/generate endpoints) lives at this one base address. Read
// via configuration (not hardcoded) so it survives moving off localhost later.
// Task 8 (Live page) is what actually calls this; registered here since this
// task also covers "Configuration: Worker Service ka base URL".
var workerBaseUrl = builder.Configuration["NiftyBot:WorkerBaseUrl"]
    ?? throw new InvalidOperationException("NiftyBot:WorkerBaseUrl is not configured in appsettings.json.");

builder.Services.AddHttpClient("WorkerApi", client =>
{
    client.BaseAddress = new Uri(workerBaseUrl);
    // Short timeout so a stopped Worker shows an error banner quickly instead of hanging the page load.
    client.Timeout = TimeSpan.FromSeconds(5);
});

// URLs the BROWSER uses (SignalR hub, token status, "Generate token"). The server-side "WorkerApi" client above keeps
// using WorkerBaseUrl (localhost is fine for PC-to-PC calls), but a phone on the WiFi can't reach "localhost:5050" --
// so unless NiftyBot:WorkerPublicUrl is set, the browser URL is built from the host the page was opened with
// (localhost on the PC, 192.168.x.x on the phone) plus the Worker's port. Survives a DHCP IP change too.
builder.Services.AddHttpContextAccessor();
builder.Services.AddScoped(sp =>
{
    var publicUrl = builder.Configuration["NiftyBot:WorkerPublicUrl"];
    if (string.IsNullOrWhiteSpace(publicUrl))
    {
        var request = sp.GetRequiredService<IHttpContextAccessor>().HttpContext?.Request;
        if (request is not null)
        {
            var worker = new Uri(workerBaseUrl);
            publicUrl = $"{worker.Scheme}://{request.Host.Host}:{worker.Port}";
        }
    }
    return new WorkerEndpoints(string.IsNullOrWhiteSpace(publicUrl) ? workerBaseUrl : publicUrl);
});

var app = builder.Build();

if (!app.Environment.IsDevelopment())
{
    app.UseExceptionHandler("/Home/Error");
}

// No HTTPS redirect / HSTS: on the home LAN the Dashboard is served over plain http (no certificate on the PC).
app.UseStaticFiles();
app.UseRouting();
app.UseAuthorization();

app.MapControllerRoute(
    name: "default",
    pattern: "{controller=Live}/{action=Index}/{id?}"); // Live Dashboard is the landing page

app.Run();

/// <summary>
/// Just the handful of Worker URLs the views/JS need directly (the SignalR
/// hub, mainly). The Command API and token endpoints are called from
/// controllers via the "WorkerApi" named HttpClient above, not from here.
/// </summary>
public sealed record WorkerEndpoints(string BaseUrl)
{
    public string PositionsHubUrl => $"{BaseUrl.TrimEnd('/')}/hubs/positions";

    // >>> NEW (Task 9): token generation is a full Worker-owned OAuth flow (it holds the
    // Upstox ApiKey/ApiSecret), so the Dashboard only ever needs these two URLs -- one to
    // check today's status, one to open in a new tab for the actual login/OTP.
    public string TokenStatusUrl => $"{BaseUrl.TrimEnd('/')}/api/token/status";
    public string TokenAuthorizeUrl => $"{BaseUrl.TrimEnd('/')}/auth/upstox/authorize";
}