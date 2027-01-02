# Called by the installer: stop, install or remove the service of DAQiFi Monitor.
# It ends with 2 and changes nothing if the data folder is there, but it or something in it is not as an installation leaves it.
param([Parameter(Mandatory)][ValidateSet('stop', 'install', 'remove')][string]$Action)
$ErrorActionPreference = 'Stop'
$name = 'DAQiFiMonitor'
$data = Join-Path $env:ProgramData 'DAQiFi Monitor'
$rule = 'DAQiFi Monitor (find boards)'
$system = 'S-1-5-18'
$administrators = 'S-1-5-32-544'
$trusted = $system, $administrators, 'S-1-5-19'

function Invoke-Tool([string]$file, [string[]]$arguments) {
    & $file @arguments | Out-Null
    if ($LASTEXITCODE -ne 0) { throw "$file ended with $LASTEXITCODE" }
}

# Whether only administrators, the system and the account of the service can change this file or folder, and it is no link.
function Test-Closed([IO.FileSystemInfo]$item, [string[]]$owners) {
    if ($item.Attributes -band [IO.FileAttributes]::ReparsePoint) { return $false }
    $sid = [System.Security.Principal.SecurityIdentifier]
    $acl = $item.GetAccessControl('Owner, Access')
    if ($acl.GetOwner($sid).Value -notin $owners) { return $false }
    $reading = [System.Security.AccessControl.FileSystemRights]'ReadAndExecute, Synchronize'
    foreach ($entry in $acl.GetAccessRules($true, $true, $sid)) {
        if ($entry.AccessControlType -eq 'Allow' -and $entry.IdentityReference.Value -notin $trusted `
            -and ($entry.FileSystemRights -band -bnot $reading)) { return $false }
    }

    $true
}

# An installation leaves the source of its events on the computer, also when the monitor is removed. Only administrators
# can make one. And only administrators, the system and the service can write into the folder that it leaves, and into
# all that is in it. This looks into a folder only after the folder itself has passed, and changes nothing.
function Test-OwnData {
    try {
        if (-not [System.Diagnostics.EventLog]::SourceExists('DAQiFi Monitor')) { return $false }
        $root = [IO.DirectoryInfo]$data
        if (-not (Test-Closed $root ($administrators, $system)) -or -not $root.GetAccessControl('Access').AreAccessRulesProtected) { return $false }
        $folders = New-Object 'System.Collections.Generic.Queue[System.IO.DirectoryInfo]'
        $folders.Enqueue($root)
        while ($folders.Count) {
            foreach ($item in $folders.Dequeue().EnumerateFileSystemInfos()) {
                if (-not (Test-Closed $item $trusted)) { return $false }
                if ($item -is [IO.DirectoryInfo]) { $folders.Enqueue($item) }
            }
        }

        $true
    } catch {
        # What can't be looked at is not known to be from an installation.
        $false
    }
}

$service = Get-Service $name -ErrorAction SilentlyContinue
$isThere = Test-Path -LiteralPath $data
if ($Action -ne 'remove' -and -not $service -and $isThere -and -not (Test-OwnData)) { exit 2 }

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
    # The settings can hold the address for alerts and a key. Everybody here may read the recordings, as on the page.
    # S-1-5-18 is the system, 32-544 the administrators, 19 the account of the service and 32-545 the users.
    # Whatever was allowed on the folder or on a file in it before is gone after this.
    $rights = New-Object System.Security.AccessControl.DirectorySecurity
    $rights.SetSecurityDescriptorSddlForm('O:BAG:BAD:P(A;OICI;FA;;;SY)(A;OICI;FA;;;BA)(A;OICI;0x1301bf;;;LS)')
    # First, so that an installation that breaks off can be started again.
    if (-not [System.Diagnostics.EventLog]::SourceExists('DAQiFi Monitor')) {
        New-EventLog -LogName Application -Source 'DAQiFi Monitor'
    }

    if (-not $isThere) {
        # It gets its rights before its name. If another folder has that name by now, the move fails.
        $new = "$data.$([guid]::NewGuid())"
        [IO.Directory]::CreateDirectory($new, $rights) | Out-Null
        try { [IO.Directory]::Move($new, $data) } catch { Remove-Item -LiteralPath $new -Recurse; throw }
    }

    Set-Acl -LiteralPath $data -AclObject $rights
    New-Item -ItemType Directory -Force $recordings | Out-Null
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
