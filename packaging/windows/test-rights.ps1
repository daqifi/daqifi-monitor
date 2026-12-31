# For packaging/test.sh: what an ordinary user of the computer can read.
$ErrorActionPreference = 'Stop'
$data = Join-Path $env:ProgramData 'DAQiFi Monitor'
$out = Join-Path $env:PUBLIC 'monitor-rights.txt'
$password = "Aa1!$([guid]::NewGuid())"
$secret = ConvertTo-SecureString $password -AsPlainText -Force
New-LocalUser monitor-guest -Password $secret | Out-Null
Add-LocalGroupMember -SID S-1-5-32-545 -Member monitor-guest
$guest = New-Object System.Management.Automation.PSCredential("$env:COMPUTERNAME\monitor-guest", $secret)
$script = "foreach (`$p in '$data\monitor.json', '$data\recordings') { try { if (Test-Path `$p -PathType Leaf) { [IO.File]::ReadAllText(`$p) | Out-Null } else { [IO.Directory]::GetFiles(`$p) | Out-Null }; 'can read ' + (Split-Path `$p -Leaf) } catch { 'refused ' + (Split-Path `$p -Leaf) } }"
$encoded = [Convert]::ToBase64String([Text.Encoding]::Unicode.GetBytes("& { $script } | Set-Content '$out'"))
Start-Process powershell.exe -Credential $guest -WorkingDirectory $env:PUBLIC -Wait -ArgumentList '-NoProfile', '-EncodedCommand', $encoded
Remove-LocalUser monitor-guest
$result = Get-Content $out
$result
icacls $data
icacls (Join-Path $data 'monitor.json')
# Test-Path is false for what a user can't see, so a refusal of the settings shows as either.
if (($result -contains 'can read monitor.json') -or ($result -notcontains 'can read recordings')) { exit 1 }
