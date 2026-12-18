using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Dashboard.Services;

/// <summary>
/// Start / stop / restart of the Worker's Windows service (default name "AlgoWorker", set by deploy\install-services.ps1).
/// The Dashboard has to do this itself: a stopped Worker cannot start itself. It uses sc.exe, so the Dashboard service needs the right
/// to control services (it has it when it runs as Local System, which is what install-services.ps1 sets up).
/// Not available when the Worker runs as a plain console program: the status then says so.
/// </summary>
public sealed class WorkerControl
{
    public sealed record State(string Code, string Text, bool CanStart, bool CanStop, string? Error = null);

    private readonly string _name;
    private readonly ILogger<WorkerControl> _log;
    private readonly SemaphoreSlim _busy = new(1, 1);
    private volatile string? _lastError;   // why the last start/stop did not work (shown on the Live page)

    public WorkerControl(IConfiguration config, ILogger<WorkerControl> log)
    {
        _name = config["NiftyBot:WorkerServiceName"] is { Length: > 0 } n ? n : "AlgoWorker";
        _log = log;
    }

    public async Task<State> GetStateAsync(CancellationToken ct = default)
    {
        var s = await QueryAsync(ct);
        return _busy.CurrentCount == 0 || _lastError is null ? s : s with { Error = _lastError };
    }

    private async Task<State> QueryAsync(CancellationToken ct)
    {
        if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
            return new("unsupported", "Only available when the Dashboard runs on Windows", false, false);
        var (exit, output) = await RunScAsync($"query {_name}", ct);
        if (exit == 1060) return new("missing", $"Worker is not installed as a Windows service ('{_name}')", false, false);
        if (exit == 5) return new("denied", "Dashboard may not control services (run it as Local System)", false, false);
        if (exit != 0) return new("unknown", "Worker status unknown", false, false);
        if (output.Contains("RUNNING")) return new("running", "Running", false, true);
        if (output.Contains("STOPPED")) return new("stopped", "Stopped", true, false);
        if (output.Contains("START_PENDING")) return new("starting", "Starting...", false, false);
        if (output.Contains("STOP_PENDING")) return new("stopping", "Stopping...", false, false);
        return new("unknown", "Worker status unknown", false, false);
    }

    /// <summary>Returns null when accepted, otherwise the reason it was not.</summary>
    public async Task<string?> RequestAsync(string action, CancellationToken ct)
    {
        var state = await GetStateAsync(ct);
        switch (action)
        {
            case "start" when !state.CanStart: return state.Code == "running" ? "Worker is already running." : state.Text;
            case "stop" when !state.CanStop: return state.Code == "stopped" ? "Worker is already stopped." : state.Text;
            case "restart" when !state.CanStop: return state.Code == "stopped" ? "Worker is stopped: use Start." : state.Text;
            case "start" or "stop" or "restart": break;
            default: return "Unknown action.";
        }
        if (!await _busy.WaitAsync(0, ct)) return "Another start/stop is already in progress.";
        _lastError = null;

        _ = Task.Run(async () =>
        {
            try
            {
                if (action is "stop" or "restart")
                {
                    var (e1, o1) = await RunScAsync($"stop {_name}", CancellationToken.None);
                    if (e1 != 0) { Fail(action, e1, o1); return; }
                    if (!await WaitForAsync("stopped", TimeSpan.FromSeconds(90)))
                    { _lastError = $"{action} did not finish: the Worker is still stopping after 90 seconds."; _log.LogError("Worker service '{Name}': {Err}", _name, _lastError); return; }
                }
                if (action is "start" or "restart")
                {
                    var (e2, o2) = await RunScAsync($"start {_name}", CancellationToken.None);
                    if (e2 != 0) { Fail(action, e2, o2); return; }
                }
                _log.LogWarning("Worker service '{Name}': {Action} done.", _name, action);
            }
            catch (Exception ex) { _log.LogError(ex, "Worker {Action} failed.", action); }
            finally { _busy.Release(); }
        });
        return null;
    }

    private void Fail(string action, int exit, string output)
    {
        var line = output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).LastOrDefault(l => !l.StartsWith("[SC]") || l.Contains("FAILED")) ?? "";
        _lastError = exit == 5
            ? $"{action} failed: Windows denied access. The Dashboard must run as the Local System service (or as Administrator) to control the Worker."
            : $"{action} failed (sc.exe code {exit}). {line}";
        _log.LogError("Worker service '{Name}': {Err} | {Out}", _name, _lastError, output.Trim());
    }

    private async Task<bool> WaitForAsync(string code, TimeSpan max)
    {
        var until = DateTime.UtcNow + max;
        while (DateTime.UtcNow < until)
        {
            if ((await QueryAsync(CancellationToken.None)).Code == code) return true;
            await Task.Delay(1000);
        }
        return false;
    }

    private static async Task<(int Exit, string Output)> RunScAsync(string args, CancellationToken ct)
    {
        var psi = new ProcessStartInfo("sc.exe", args) { RedirectStandardOutput = true, UseShellExecute = false, CreateNoWindow = true };
        psi.Environment["LANG"] = "en_US";
        using var p = Process.Start(psi)!;
        var text = await p.StandardOutput.ReadToEndAsync(ct);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        await p.WaitForExitAsync(timeout.Token);
        return (p.ExitCode, text);
    }
}