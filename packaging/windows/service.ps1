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
    $recordings = Join-Path $data 'recordings'
    New-Item -ItemType Directory -Force $recordings | Out-Null
    # The settings can hold the address for alerts and a key. Everybody here may read the recordings, as on the page.
    # S-1-5-18 is the system, 32-544 the administrators, 19 the account of the service and 32-545 the users.
    # Whatever was allowed on the folder or on a file in it before is gone after this.
    $rights = New-Object System.Security.AccessControl.DirectorySecurity
    $rights.SetSecurityDescriptorSddlForm('O:BAG:BAD:P(A;OICI;FA;;;SY)(A;OICI;FA;;;BA)(A;OICI;0x1301bf;;;LS)')
    Set-Acl -LiteralPath $data -AclObject $rights
    Invoke-Tool icacls.exe @("$data\*", '/setowner', '*S-1-5-32-544', '/T', '/L', '/Q')
    Invoke-Tool icacls.exe @("$data\*", '/reset', '/T', '/L', '/Q')
    Invoke-Tool icacls.exe @($recordings, '/grant:r', '*S-1-5-32-545:(OI)(CI)RX')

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
    if ((Get-Service $name).StartType -ne 'Disabled') {
        Start-Service $name
        $until = (Get-Date).AddMinutes(1)
        do {
            Start-Sleep 1
            try { $page = (Invoke-WebRequest 'http://localhost:8787/' -UseBasicParsing -TimeoutSec 5).Content } catch { $page = '' }
        } until ($page -like '*<title>DAQiFi Monitor</title>*' -or (Get-Date) -gt $until)
        if ($page -notlike '*<title>DAQiFi Monitor</title>*') { throw 'The page does not come.' }
    }
}
