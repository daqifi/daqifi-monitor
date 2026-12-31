# For packaging/test.sh: what an ordinary user of the computer can read. With -AsGuest, it runs as that user.
param([switch]$AsGuest)
$ErrorActionPreference = 'Stop'
$data = Join-Path $env:ProgramData 'DAQiFi Monitor'
$out = Join-Path $env:PUBLIC 'monitor-rights.txt'

if ($AsGuest) {
    $(
        try { [IO.File]::ReadAllText("$data\monitor.json") | Out-Null; 'can read the settings' } catch { "settings: $_" }
        try { [IO.Directory]::GetFiles("$data\recordings") | Out-Null; 'can read the recordings' } catch { "recordings: $_" }
    ) | Set-Content $out
    exit
}

$password = "Aa1!$([guid]::NewGuid())"
$secret = ConvertTo-SecureString $password -AsPlainText -Force
New-LocalUser monitor-guest -Password $secret | Out-Null
Add-LocalGroupMember -SID S-1-5-32-545 -Member monitor-guest
$guest = New-Object System.Management.Automation.PSCredential("$env:COMPUTERNAME\monitor-guest", $secret)

# Windows takes a command of 1,024 characters at most for another user, so this script goes where that user can read it.
$copy = Join-Path $env:PUBLIC 'test-rights.ps1'
Copy-Item $PSCommandPath $copy
Start-Process powershell.exe -Credential $guest -WorkingDirectory $env:PUBLIC -Wait -ArgumentList '-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', $copy, '-AsGuest'
Remove-LocalUser monitor-guest

$result = Get-Content $out
$result
icacls $data
icacls (Join-Path $data 'monitor.json')
if (($result -contains 'can read the settings') -or ($result -notcontains 'can read the recordings')) { exit 1 }
