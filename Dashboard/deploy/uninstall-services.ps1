# Removes both services and firewall rules (published files in C:\Apps are left alone). Admin PowerShell.
foreach ($name in "AlgoDashboard", "AlgoWorker") {
    sc.exe stop $name | Out-Null
    sc.exe delete $name
}
Get-NetFirewallRule -DisplayName "AlgoWorker TCP 5050", "AlgoDashboard TCP 5080" -ErrorAction SilentlyContinue | Remove-NetFirewallRule
