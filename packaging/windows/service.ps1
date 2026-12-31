# Called by the installer: stop, install or remove the service of DAQiFi Monitor.
param([Parameter(Mandatory)][ValidateSet('stop', 'install', 'remove')][string]$Action)
$ErrorActionPreference = 'Stop'
$name = 'DAQiFiMonitor'
$data = Join-Path $env:ProgramData 'DAQiFi Monitor'
$rule = 'DAQiFi Monitor (find boards)'

function Invoke-Tool([string]$file, [string[]]$arguments) {
    & $file @arguments | Out-Null
    if ($LASTEXITCODE -ne 0) { throw "$file ended with $LASTEXITCODE" }
}

$service = Get-Service $name -ErrorAction SilentlyContinue
if ($service -and $service.Status -ne 'Stopped') {
    Stop-Service $name -Force
    $service.WaitForStatus('Stopped', '00:01:30')
}

if ($Action -eq 'remove') {
    if ($service) { Invoke-Tool sc.exe @('delete', $name) }
    Get-NetFirewallRule -DisplayName $rule -ErrorAction SilentlyContinue | Remove-NetFirewallRule
}

if ($Action -eq 'install') {
    $program = Join-Path $PSScriptRoot 'program\Daqifi.Monitor.exe'
    New-Item -ItemType Directory -Force $data, (Join-Path $data 'recordings') | Out-Null
    # The settings can hold the address for alerts and a key. Everybody here may read the recordings, as on the page.
    # S-1-5-18 is the system, 32-544 the administrators, 19 the account of the service and 32-545 the users.
    Invoke-Tool icacls.exe @($data, '/inheritance:r', '/grant:r', '*S-1-5-18:(OI)(CI)F', '*S-1-5-32-544:(OI)(CI)F', '*S-1-5-19:(OI)(CI)M')
    Invoke-Tool icacls.exe @((Join-Path $data 'recordings'), '/grant:r', '*S-1-5-32-545:(OI)(CI)RX')

    if (-not $service) {
        $account = New-Object System.Management.Automation.PSCredential('NT AUTHORITY\LocalService', (New-Object System.Security.SecureString))
        New-Service $name -DisplayName 'DAQiFi Monitor' -Credential $account -StartupType Automatic `
            -Description 'Records on a DAQiFi board and collects the recordings. Its page is at http://localhost:8787' `
            -BinaryPathName "`"$program`" --data `"$data`"" | Out-Null
        # Nobody is there to start it again.
        Invoke-Tool sc.exe @('failure', $name, 'reset=', '86400', 'actions=', 'restart/10000/restart/10000/restart/60000')
    }

    if (-not [System.Diagnostics.EventLog]::SourceExists('DAQiFi Monitor')) {
        New-EventLog -LogName Application -Source 'DAQiFi Monitor'
    }

    # The boards answer the search with a message that the firewall can hold back.
    Get-NetFirewallRule -DisplayName $rule -ErrorAction SilentlyContinue | Remove-NetFirewallRule
    New-NetFirewallRule -DisplayName $rule -Direction Inbound -Program $program -Protocol UDP -RemoteAddress LocalSubnet -Action Allow | Out-Null

    # After an update, one that the owner has switched off stays off.
    if ((Get-Service $name).StartType -ne 'Disabled') { Start-Service $name }
}
