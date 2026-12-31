# Checks that SIGNER signed the installer, the program and the uninstaller. It installs the package to see the last two,
# so it is for the machines of GitHub.
param([Parameter(Mandatory)][string]$Installer)
$ErrorActionPreference = 'Stop'
$app = Join-Path $env:ProgramFiles 'DAQiFi Monitor'
Start-Process $Installer '/VERYSILENT /SUPPRESSMSGBOXES /NORESTART' -Wait
$files = $Installer, "$app\program\Daqifi.Monitor.exe", "$app\program\Daqifi.Monitor.dll", "$app\unins000.exe"
$wrong = 0
foreach ($file in $files) {
    $signature = Get-AuthenticodeSignature -LiteralPath $file
    $signer = $signature.SignerCertificate ? $signature.SignerCertificate.GetNameInfo('SimpleName', $false) : ''
    "$($signature.Status), signer '$signer': $file"
    # Windows doesn't trust the certificate of a test, but the file must be as it was signed.
    $allowed = $env:SIGNER -eq 'DAQiFi, LLC' ? @('Valid') : @('Valid', 'UnknownError', 'NotTrusted')
    if ($signer -ne $env:SIGNER -or $signature.Status -notin $allowed) { $wrong++ }
}
Start-Process "$app\unins000.exe" '/VERYSILENT /SUPPRESSMSGBOXES /NORESTART' -Wait
if ($wrong) { throw "$wrong of $($files.Count) files are not signed by '$env:SIGNER'." }
