using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Hosting.WindowsServices;
using Microsoft.Extensions.Logging;

namespace AlgoWorker.Services;

/// <summary>
/// Restarts the Worker process (used right after a new Upstox token is generated, so the feed, candle seeding and
/// strategies all start fresh with the new token). Open trades are safe: they are restored from the database on start.
///   * Windows Service : "net stop" + "net start" of the service, run by a detached helper process
///   * console / VS / dotnet run : a detached helper starts the same command line again after the old process has exited
///     (the port must be free first, hence the short delay)
/// </summary>
public sealed class WorkerRestarter
{
    private const string ServiceName = "AlgoWorker";   // same name as AddWindowsService in Program.cs
    private const int RelaunchDelaySeconds = 6;

    private readonly IHostApplicationLifetime _lifetime;
    private readonly ILogger<WorkerRestarter> _logger;
    private int _requested;

    public WorkerRestarter(IHostApplicationLifetime lifetime, ILogger<WorkerRestarter> logger)
    {
        _lifetime = lifetime;
        _logger = logger;
    }

    /// <summary>Restarts after a short pause (lets the HTTP response and the SignalR message go out first). Only the first call counts.</summary>
    public void RestartSoon()
    {
        if (Interlocked.Exchange(ref _requested, 1) == 1) return;
        _ = Task.Run(async () =>
        {
            await Task.Delay(TimeSpan.FromSeconds(2));
            Restart();
        });
    }

    private void Restart()
    {
        try
        {
            var windows = RuntimeInformation.IsOSPlatform(OSPlatform.Windows);
            if (windows && WindowsServiceHelpers.IsWindowsService())
            {
                _logger.LogWarning("Restarting the Windows service '{Service}' (new Upstox token).", ServiceName);
                StartHelper("cmd.exe", $"/c \"ping -n {RelaunchDelaySeconds} 127.0.0.1 >nul & net stop {ServiceName} & net start {ServiceName}\"");
                return;   // net stop ends this process
            }

            var (exe, args) = CurrentCommandLine();
            var cwd = Directory.GetCurrentDirectory();
            _logger.LogWarning("Restarting the Worker process (new Upstox token): {Exe} {Args}", exe, string.Join(' ', args));

            if (windows)
            {
                var cmd = string.Join(' ', new[] { WinQuote(exe) }.Concat(args.Select(WinQuote)));
                StartHelper("cmd.exe", $"/c \"ping -n {RelaunchDelaySeconds} 127.0.0.1 >nul & start \"AlgoWorker\" /D {WinQuote(cwd)} {cmd}\"");
            }
            else
            {
                var cmd = string.Join(' ', new[] { ShQuote(exe) }.Concat(args.Select(ShQuote)));
                StartHelper("/bin/sh", "-c", $"nohup sh -c 'sleep {RelaunchDelaySeconds}; cd {ShQuote(cwd).Replace("'", "'\\''")}; exec {cmd.Replace("'", "'\\''")}' >/dev/null 2>&1 &");
            }

            _lifetime.StopApplication();   // the helper starts the new process once this one has released the port
        }
        catch (Exception ex)
        {
            _requested = 0;
            _logger.LogError(ex, "Automatic Worker restart failed -- please restart the Worker manually to use the new token.");
        }
    }

    private static (string Exe, string[] Args) CurrentCommandLine()
    {
        var exe = Environment.ProcessPath ?? throw new InvalidOperationException("Cannot find the Worker executable.");
        var all = Environment.GetCommandLineArgs();   // [0] is the dll when started as "dotnet AlgoWorker.dll"
        var viaDotnet = string.Equals(Path.GetFileNameWithoutExtension(exe), "dotnet", StringComparison.OrdinalIgnoreCase);
        return (exe, viaDotnet ? all : all.Skip(1).ToArray());
    }

    private static void StartHelper(string file, params string[] args)
    {
        var psi = new ProcessStartInfo(file) { UseShellExecute = false, CreateNoWindow = true };
        if (args.Length == 1) psi.Arguments = args[0];
        else foreach (var a in args) psi.ArgumentList.Add(a);
        Process.Start(psi);
    }

    private static string WinQuote(string s) => "\"" + s.Replace("\"", "\\\"") + "\"";
    private static string ShQuote(string s) => "'" + s.Replace("'", "'\\''") + "'";
}