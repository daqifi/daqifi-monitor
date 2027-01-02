# For the machines of GitHub: the installer leaves a data folder as it is that is not, or not only, from an installation.
# Before the first installation, or with -AfterRemoval on the folder that the monitor has left.
param([Parameter(Mandatory)][string]$Package, [switch]$AfterRemoval)
$ErrorActionPreference = 'Stop'
$data = Join-Path $env:ProgramData 'DAQiFi Monitor'
$other = Join-Path $env:SystemDrive 'monitor-other'
$source = 'DAQiFi Monitor'

# The rights, the owner and the content of a folder and of all that is in it.
function Get-Picture([string]$folder) {
    $all = @(Get-Item -LiteralPath $folder -Force) + @(Get-ChildItem -LiteralPath $folder -Recurse -Force)
    ($all | ForEach-Object {
        $content = if (-not $_.PSIsContainer) { (Get-FileHash -LiteralPath $_.FullName).Hash }
        "$($_.FullName) $((Get-Acl -LiteralPath $_.FullName).Sddl) $content"
    }) -join "`n"
}

function Test-Refusal([string]$what) {
    $before = (Get-Picture $data) + (Get-Picture $other)
    $run = Start-Process $Package -Wait -PassThru -ArgumentList '/VERYSILENT', '/SUPPRESSMSGBOXES', '/NORESTART', "/LOG=$env:TEMP\monitor-setup.log"
    "${what}: the installer ended with $($run.ExitCode)"
    if ($run.ExitCode -eq 0) { throw 'It installed.' }
    if (-not (Select-String -Path "$env:TEMP\monitor-setup.log" -SimpleMatch 'is there already' -Quiet)) { throw 'The installer does not say why.' }
    if (Get-Service DAQiFiMonitor -ErrorAction SilentlyContinue) { throw 'There is a service.' }
    if (Test-Path "$env:ProgramFiles\DAQiFi Monitor\program") { throw 'It copied its files.' }
    if ((Get-Picture $data) + (Get-Picture $other) -ne $before) { throw 'A folder is not as it was.' }
    if (Get-ChildItem $env:ProgramData | Where-Object Name -Like 'DAQiFi Monitor.*') { throw 'It left a folder.' }
}

function New-Other {
    New-Item -ItemType Directory $other | Out-Null
    Set-Content (Join-Path $other 'note.txt') 'Not of the monitor'
}

function Invoke-Icacls {
    icacls.exe @args | Out-Null
    if ($LASTEXITCODE -ne 0) { throw "icacls ended with $LASTEXITCODE" }
}

New-Other
if ($AfterRemoval) {
    # Each time only this one thing is wrong. After the last one, test.sh installs over the same folder, and that has to work.
    $recordings = Join-Path $data 'recordings'
    if (-not (Get-ChildItem $recordings -Filter *.bin)) { throw 'There is no recording to keep.' }
    $before = Get-Picture $data

    foreach ($parent in $data, $recordings) {
        $link = Join-Path $parent 'link'
        New-Item -ItemType Junction -Path $link -Target $other | Out-Null
        Invoke-Icacls $link /setowner '*S-1-5-32-544' /L
        Test-Refusal "A link in $parent"
        [IO.Directory]::Delete($link)
    }

    $folder = Join-Path $recordings 'more'
    New-Item -ItemType Directory $folder | Out-Null
    $file = Join-Path $folder 'note.txt'
    Set-Content $file 'Not of the monitor'
    Invoke-Icacls $folder /setowner '*S-1-5-32-544' /T
    Invoke-Icacls $folder /grant '*S-1-5-32-545:(OI)(CI)M'
    Test-Refusal 'A folder that the users can change'
    Invoke-Icacls $folder /reset /T
    Invoke-Icacls $file /grant '*S-1-5-32-545:M'
    Test-Refusal 'A file that the users can change'
    Invoke-Icacls $file /reset
    Invoke-Icacls $file /setowner '*S-1-5-32-545'
    Test-Refusal 'A file that belongs to the users'
    Remove-Item $folder -Recurse

    if ((Get-Picture $data) -ne $before) { throw 'The test has changed the folder.' }
    Remove-Item $other -Recurse
    'The folder from before is as it was.'
    exit
}

foreach ($wasHere in $false, $true) {
    $when = if ($wasHere) { 'with an installation before' } else { 'on a new computer' }
    if ($wasHere) { New-EventLog -LogName Application -Source $source }

    New-Item -ItemType Junction -Path $data -Target $other | Out-Null
    Test-Refusal "The data folder leads to another one, $when"
    # Takes away the link, and not what it leads to.
    [IO.Directory]::Delete($data)

    New-Item -ItemType Directory $data | Out-Null
    Set-Content (Join-Path $data 'note.txt') 'Not of the monitor'
    New-Item -ItemType Junction -Path (Join-Path $data 'recordings') -Target $other | Out-Null
    Test-Refusal "A folder in it leads to another one, $when"
    [IO.Directory]::Delete((Join-Path $data 'recordings'))
    Test-Refusal "The data folder has a file, $when"
    Remove-Item $data -Recurse
}

Remove-EventLog -Source $source
Remove-Item $other -Recurse
'Folders that are not of the monitor stay as they are.'
