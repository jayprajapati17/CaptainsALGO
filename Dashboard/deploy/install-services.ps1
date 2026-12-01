<#
  One-time setup: publishes AlgoWorker + Dashboard, installs both as Windows Services,
  sets auto-restart on crash, and opens the firewall for the home WiFi (Private profile).

  Run from an ADMIN PowerShell, from the solution folder:
      powershell -ExecutionPolicy Bypass -File .\deploy\install-services.ps1
#>
param(
    [string]$InstallRoot = "C:\Apps"
)

$ErrorActionPreference = "Stop"
$solution = Split-Path $PSScriptRoot -Parent

if (-not ([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole(
        [Security.Principal.WindowsBuiltInRole]::Administrator)) {
    throw "Run this script from an Administrator PowerShell."
}

$apps = @(
    @{ Name = "AlgoWorker";    Project = "AlgoWorker\AlgoWorker.csproj"; Exe = "AlgoWorker.exe"; Out = "AlgoWorker"; Port = 5050; Display = "Algo - Worker (signals)" },
    @{ Name = "AlgoDashboard"; Project = "Dashboard\Dashboard.csproj";   Exe = "Dashboard.exe";  Out = "Dashboard";  Port = 5080; Display = "Algo - Dashboard (web)" }
)

# SQL Server must be up before the Worker seeds settings / restores positions.
$sqlDependency = if (Get-Service -Name "MSSQLSERVER" -ErrorAction SilentlyContinue) { "MSSQLSERVER" } else { $null }

foreach ($app in $apps) {
    $out = Join-Path $InstallRoot $app.Out

    Write-Host "`n=== $($app.Name): publishing to $out" -ForegroundColor Cyan
    if (Get-Service -Name $app.Name -ErrorAction SilentlyContinue) {
        sc.exe stop $app.Name | Out-Null
        Start-Sleep -Seconds 3
    }
    dotnet publish (Join-Path $solution $app.Project) -c Release -r win-x64 --self-contained false -o $out
    if ($LASTEXITCODE -ne 0) { throw "Publish failed for $($app.Name)" }

    $bin = Join-Path $out $app.Exe
    if (-not (Get-Service -Name $app.Name -ErrorAction SilentlyContinue)) {
        Write-Host "Creating service $($app.Name)"
        sc.exe create $app.Name binPath= "`"$bin`"" start= delayed-auto DisplayName= "$($app.Display)" | Out-Null
    } else {
        sc.exe config $app.Name binPath= "`"$bin`"" start= delayed-auto | Out-Null
    }
    if ($sqlDependency) { sc.exe config $app.Name depend= $sqlDependency | Out-Null }

    # Restart 1 minute after a crash (3 attempts, counter resets daily).
    sc.exe failure $app.Name reset= 86400 actions= restart/60000/restart/60000/restart/60000 | Out-Null

    $rule = "$($app.Name) TCP $($app.Port)"
    if (-not (Get-NetFirewallRule -DisplayName $rule -ErrorAction SilentlyContinue)) {
        New-NetFirewallRule -DisplayName $rule -Direction Inbound -Protocol TCP -LocalPort $app.Port `
            -Action Allow -Profile Private | Out-Null
        Write-Host "Firewall rule added: $rule (Private networks only)"
    }
}

Write-Host "`n=== Starting services" -ForegroundColor Cyan
sc.exe start AlgoWorker | Out-Null
Start-Sleep -Seconds 5
sc.exe start AlgoDashboard | Out-Null
Start-Sleep -Seconds 3
Get-Service AlgoWorker, AlgoDashboard | Format-Table Name, Status, StartType

$ip = (Get-NetIPAddress -AddressFamily IPv4 |
       Where-Object { $_.IPAddress -match '^(192\.168|10\.|172\.(1[6-9]|2\d|3[01]))' -and $_.PrefixOrigin -ne 'WellKnown' } |
       Select-Object -First 1).IPAddress
Write-Host "`nDashboard on this PC : http://localhost:5080"
if ($ip) { Write-Host "Dashboard on WiFi    : http://${ip}:5080" -ForegroundColor Green }
Write-Host "Worker health        : http://localhost:5050/health"
Write-Host "Worker logs          : $InstallRoot\AlgoWorker\logs"

$net = (Get-NetConnectionProfile | Select-Object -First 1)
if ($net -and $net.NetworkCategory -ne 'Private') {
    Write-Warning "Network '$($net.Name)' is '$($net.NetworkCategory)'. The firewall rules only apply on Private networks."
    Write-Warning "Fix: Set-NetConnectionProfile -InterfaceIndex $($net.InterfaceIndex) -NetworkCategory Private"
}
