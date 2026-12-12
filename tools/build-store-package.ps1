# Builds artifacts\MyRGB-<version>.msix for the Microsoft Store.
#   1. Stages the same app as the installer (tools\build-installer.ps1 -StageOnly).
#   2. Adds the Store manifest and tile pictures from tools\store.
#   3. Packs it with MakeAppx from the Windows SDK.
# Upload the .msix in Partner Center as it is: the Store signs it. To try it on this PC first,
# add -TestSign: it makes a certificate just for this PC and signs with it (one Windows prompt to
# trust the certificate, the first time).
# The identity values are on Partner Center's Product identity page for MyRGB.
param(
    [Parameter(Mandatory)] [string]$IdentityName,
    [Parameter(Mandatory)] [string]$Publisher,
    [Parameter(Mandatory)] [string]$PublisherDisplayName,
    [switch]$SkipPublish,
    [switch]$TestSign
)

$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
$artifacts = Join-Path $root 'artifacts'
$stage = Join-Path $artifacts 'stage'
$layout = Join-Path $artifacts 'store-layout'

function Find-SdkTool([string]$name) {
    $kits = Join-Path ${env:ProgramFiles(x86)} 'Windows Kits\10\bin'
    $found = Get-ChildItem $kits -Recurse -Filter $name -ErrorAction SilentlyContinue |
        Where-Object { $_.DirectoryName -like '*\x64' } | Sort-Object FullName -Descending | Select-Object -First 1
    if (-not $found) { throw "$name not found. Install the Windows SDK (winget install Microsoft.WindowsSDK.10.0.26100)." }
    $found.FullName
}
$makeAppx = Find-SdkTool 'makeappx.exe'

& (Join-Path $PSScriptRoot 'build-installer.ps1') -StageOnly -SkipPublish:$SkipPublish
if (-not $?) { throw 'Staging failed.' }

# The Store wants four parts with the last one 0: 0.10.0 becomes 0.10.0.0.
$version = ([xml](Get-Content (Join-Path $root 'Directory.Build.props'))).Project.PropertyGroup.Version
$parts = @($version.Split('-')[0].Split('.')) + @('0', '0', '0')
$storeVersion = ($parts[0..2] -join '.') + '.0'

if (Test-Path $layout) { Remove-Item $layout -Recurse -Force }
Copy-Item (Join-Path $stage 'app') $layout -Recurse
Copy-Item (Join-Path $PSScriptRoot 'store\Assets') (Join-Path $layout 'Assets') -Recurse

$manifest = Get-Content (Join-Path $PSScriptRoot 'store\Package.appxmanifest') -Raw
$manifest = $manifest.Replace('{IdentityName}', [Security.SecurityElement]::Escape($IdentityName)).
    Replace('{Publisher}', [Security.SecurityElement]::Escape($Publisher)).
    Replace('{PublisherDisplayName}', [Security.SecurityElement]::Escape($PublisherDisplayName)).
    Replace('{Version}', $storeVersion)
Set-Content (Join-Path $layout 'AppxManifest.xml') $manifest -Encoding UTF8

$msix = Join-Path $artifacts "MyRGB-$version.msix"
& $makeAppx pack /o /h SHA256 /d $layout /p $msix
if ($LASTEXITCODE -ne 0) { throw 'MakeAppx failed.' }

if ($TestSign) {
    $signTool = Find-SdkTool 'signtool.exe'
    $cert = Get-ChildItem Cert:\CurrentUser\My | Where-Object { $_.Subject -eq $Publisher } | Select-Object -First 1
    if (-not $cert) {
        $cert = New-SelfSignedCertificate -Type Custom -Subject $Publisher -KeyUsage DigitalSignature `
            -FriendlyName 'MyRGB Store test' -CertStoreLocation Cert:\CurrentUser\My `
            -TextExtension @('2.5.29.37={text}1.3.6.1.5.5.7.3.3', '2.5.29.19={text}')
        $cer = Join-Path $artifacts 'store-test.cer'
        Export-Certificate -Cert $cert -FilePath $cer | Out-Null
        Write-Output "Trust $cer once (as administrator): Import-Certificate -FilePath `"$cer`" -CertStoreLocation Cert:\LocalMachine\TrustedPeople"
    }
    & $signTool sign /fd SHA256 /sha1 $cert.Thumbprint $msix
    if ($LASTEXITCODE -ne 0) { throw 'SignTool failed.' }
}

Write-Output ("Built {0} ({1:N1} MB), version {2}" -f $msix, ((Get-Item $msix).Length / 1MB), $storeVersion)
