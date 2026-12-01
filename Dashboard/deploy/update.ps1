<#
  Redeploy after a code change: stop -> publish -> start. Admin PowerShell, from the solution folder:
      powershell -ExecutionPolicy Bypass -File .\deploy\update.ps1
      powershell -ExecutionPolicy Bypass -File .\deploy\update.ps1 -Only Dashboard
  Note: restarting the Worker closes OPEN intraday positions (EMA 9/21 carry-forward legs are restored).
  Prefer to update after market hours.
#>
param(
    [ValidateSet("All", "Worker", "Dashboard")] [string]$Only = "All",
    [string]$InstallRoot = "C:\Apps"
)
$ErrorActionPreference = "Stop"
$solution = Split-Path $PSScriptRoot -Parent

$apps = @()
if ($Only -in "All", "Worker")    { $apps += @{ Name = "AlgoWorker";    Project = "AlgoWorker\AlgoWorker.csproj"; Out = "$InstallRoot\AlgoWorker" } }
if ($Only -in "All", "Dashboard") { $apps += @{ Name = "AlgoDashboard"; Project = "Dashboard\Dashboard.csproj";   Out = "$InstallRoot\Dashboard" } }

foreach ($app in $apps) {
    Write-Host "=== $($app.Name)" -ForegroundColor Cyan
    sc.exe stop $app.Name | Out-Null
    # wait until the exe has really exited, otherwise publish can't overwrite the dll
    $svc = Get-Service $app.Name
    $svc.WaitForStatus('Stopped', [TimeSpan]::FromSeconds(30))
    dotnet publish (Join-Path $solution $app.Project) -c Release -r win-x64 --self-contained false -o $app.Out
    if ($LASTEXITCODE -ne 0) { throw "Publish failed for $($app.Name)" }
    sc.exe start $app.Name | Out-Null
}
Get-Service AlgoWorker, AlgoDashboard | Format-Table Name, Status
