# For the machines of GitHub: the program that build.ps1 left in out\windows works with a data folder on another computer.
$ErrorActionPreference = 'Stop'
$here = Join-Path $env:SystemDrive 'monitor-network'
New-Item -ItemType Directory $here | Out-Null
$data = '\\localhost\' + $here.Replace(':', '$')
$port = 8795
$page = "http://localhost:$port"
$log = Join-Path $env:TEMP 'monitor-network.log'
$monitor = Start-Process out\windows\Daqifi.Monitor.exe -PassThru -NoNewWindow -ArgumentList '--demo', '--data', $data, '--port', $port -RedirectStandardOutput $log

try {
    $seen = 'nothing'
    foreach ($try in 1..60) {
        Start-Sleep 1
        if ($monitor.HasExited) { Get-Content $log -Tail 40; throw 'The monitor ended.' }
        try {
            $state = Invoke-RestMethod "$page/api/state"
            $seen = "$($state.freeSpace) bytes free, board: $($state.monitor.host), problem: $($state.monitor.problem)"
            if ($state.freeSpace -gt 0 -and $state.monitor.host -and -not $state.monitor.problem) { break }
        } catch {
            $seen = $_.Exception.Message
        }
        if ($try -eq 60) { Get-Content $log -Tail 40; throw "The monitor does not work with $data. Last seen: $seen" }
    }

    $request = @{ Method = 'Post'; Headers = @{ 'X-DAQiFi-Monitor' = '1' }; ContentType = 'application/json' }
    Invoke-RestMethod "$page/api/start" @request -Body '{"channels":[0],"rateHz":10,"label":"Network test"}' | Out-Null
    Start-Sleep 5
    Invoke-RestMethod "$page/api/collect" @request -Body '{}' | Out-Null
    Invoke-RestMethod "$page/api/stop" @request -Body '{}' | Out-Null
    if (-not (Get-ChildItem (Join-Path $here 'recordings') -Filter *.bin)) { throw 'No recording arrived.' }
    "With ${data}: $seen"
} finally {
    Stop-Process $monitor -ErrorAction SilentlyContinue
    $monitor.WaitForExit()
}

Remove-Item $here -Recurse
