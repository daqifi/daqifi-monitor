# Sets SIGN_WITH for build.ps1, on a machine of GitHub: DAQiFi's certificate for a tag or a run by hand, after the
# sign-in to Azure, and a new one of this machine for a pull request. So each pull request tests the signing,
# all but Azure.
$ErrorActionPreference = 'Stop'
if ($env:GITHUB_EVENT_NAME -eq 'pull_request') {
    $certificate = New-SelfSignedCertificate -Type CodeSigningCert -Subject 'CN=Package test' -CertStoreLocation Cert:\CurrentUser\My
    "SIGN_WITH=-fd SHA256 -sha1 $($certificate.Thumbprint)", 'SIGNER=Package test' >> $env:GITHUB_ENV
    exit
}

# The test profile makes a signature that Windows doesn't trust. It is for a run by hand.
$isTag = $env:GITHUB_REF -like 'refs/tags/*'
if (-not $env:PROFILE -or ($isTag -and $env:PROFILE -ne 'daqifi-public-trust')) {
    throw "The variable SIGNING_CERT_PROFILE of the environment release is '$env:PROFILE'. A release needs daqifi-public-trust."
}

$library = Join-Path $env:RUNNER_TEMP 'signing'
$version = '1.0.151'
Invoke-WebRequest "https://api.nuget.org/v3-flatcontainer/microsoft.artifactsigning.client/$version/microsoft.artifactsigning.client.$version.nupkg" -OutFile "$library.zip"
if ((Get-FileHash "$library.zip").Hash -ne '35375a4bc4e1102da729fc3d8d9925f774c3baae6b8b7ff6398d948ca9ab0d8a') {
    throw 'The signing library is not the one that was checked.'
}
Expand-Archive "$library.zip" $library
@{
    Endpoint = 'https://wus.codesigning.azure.net/'
    CodeSigningAccountName = 'daqifisigning'
    CertificateProfileName = $env:PROFILE
    # Only the sign-in of the step before is left.
    ExcludeCredentials = @(
        'EnvironmentCredential', 'WorkloadIdentityCredential', 'ManagedIdentityCredential', 'SharedTokenCacheCredential',
        'VisualStudioCredential', 'VisualStudioCodeCredential', 'AzurePowerShellCredential', 'AzureDeveloperCliCredential',
        'InteractiveBrowserCredential')
} | ConvertTo-Json | Set-Content "$library.json"
"SIGN_WITH=-fd SHA256 -tr http://timestamp.acs.microsoft.com -td SHA256 -dlib $library\bin\x64\Azure.CodeSigning.Dlib.dll -dmdf $library.json" >> $env:GITHUB_ENV
"SIGNER=$($env:PROFILE -eq 'daqifi-public-trust' ? 'DAQiFi, LLC' : 'DAQiFi, LLC(TEST ONLY)')" >> $env:GITHUB_ENV
