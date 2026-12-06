<#
.SYNOPSIS
  Builds, tests, publishes, optionally signs, and packages SafeFrame into an MSI.

.DESCRIPTION
  Nothing here changes the build machine: it only compiles, runs the unit tests and writes files
  under -OutDir. It never installs the MSI.

  Signing is optional. Without -CertThumbprint you get an unsigned build. Unsigned builds work, but:
    * the in-app updater refuses to install anything, since it requires the update to carry the
      same publisher signature as the running app, and
    * the broker accepts clients from its own folder by path only.

  Release builds that should be able to update themselves also pass -UpdateManifestUrl,
  -UpdatePublicKey (base64 SubjectPublicKeyInfo from New-UpdateManifest.ps1 -NewKey) and
  -UpdateHosts. These values are baked into the app; leaving them empty disables updates.

.EXAMPLE
  ./scripts/Build-Release.ps1 -Version 0.2.0
.EXAMPLE
  ./scripts/Build-Release.ps1 -Version 0.2.0 -CertThumbprint 0123...ABCD `
      -UpdateManifestUrl https://github.com/me/safeframe/releases/latest/download/manifest.json `
      -UpdatePublicKey MFkwEwYH... -UpdateHosts github.com,objects.githubusercontent.com
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)][ValidatePattern('^\d+\.\d+\.\d+$')][string]$Version,
    [string]$OutDir = (Join-Path $PSScriptRoot '..\artifacts\release'),
    [ValidatePattern('^[0-9A-Fa-f]{40}$')][string]$CertThumbprint,
    [string]$TimestampUrl = 'http://timestamp.digicert.com',
    [string]$UpdateManifestUrl = '',
    [string]$UpdatePublicKey = '',
    [string]$UpdateHosts = '',
    [switch]$SkipTests
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$root = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path

function Invoke-Checked([string]$exe, [string[]]$arguments) {
    & $exe @arguments
    if ($LASTEXITCODE -ne 0) { throw "$exe failed with exit code $LASTEXITCODE" }
}

if ($UpdateManifestUrl -and -not $UpdateManifestUrl.StartsWith('https://')) { throw 'UpdateManifestUrl must be HTTPS.' }
if (($UpdateManifestUrl -or $UpdatePublicKey -or $UpdateHosts) -and -not ($UpdateManifestUrl -and $UpdatePublicKey -and $UpdateHosts)) {
    throw 'Pass all of -UpdateManifestUrl, -UpdatePublicKey and -UpdateHosts, or none of them.'
}
if ($UpdatePublicKey -and -not $CertThumbprint) {
    Write-Warning 'Update metadata without code signing: the app will find updates but refuse to install them.'
}

$OutDir = [IO.Path]::GetFullPath($OutDir)
$publish = Join-Path $OutDir 'publish\'
if (Test-Path $publish) {
    # Only ever clear our own publish folder, and only if it looks like one.
    $unexpected = Get-ChildItem $publish -Recurse -File | Where-Object { $_.Extension -notin '.exe', '.dll', '.json', '.pdb', '.xml', '.config' }
    if ($unexpected) { throw "Refusing to clear $publish; it contains unexpected files: $($unexpected[0].FullName)" }
    Remove-Item $publish -Recurse -Force
}
New-Item -ItemType Directory -Force $publish | Out-Null

$common = @(
    '-c', 'Release', '-r', 'win-x64', '--self-contained', 'true',
    "-p:Version=$Version",
    "-p:SafeFrameUpdateManifestUrl=$UpdateManifestUrl",
    "-p:SafeFrameUpdatePublicKey=$UpdatePublicKey",
    "-p:SafeFrameUpdateHosts=$UpdateHosts",
    '-p:ContinuousIntegrationBuild=true',
    '-nologo'
)

if (-not $SkipTests) {
    Write-Host '== Tests' -ForegroundColor Cyan
    Invoke-Checked dotnet (@('test', (Join-Path $root 'SafeFrame.sln'), '-c', 'Release', '-nologo', '--filter', 'Category!=UI'))
}

Write-Host '== Publish' -ForegroundColor Cyan
foreach ($proj in 'SafeFrame.App', 'SafeFrame.Cli', 'SafeFrame.Broker') {
    Invoke-Checked dotnet (@('publish', (Join-Path $root "src\$proj\$proj.csproj"), '-o', $publish) + $common)
}

$exes = 'SafeFrame.exe', 'safeframe-cli.exe', 'SafeFrame.Broker.exe' | ForEach-Object { Join-Path $publish $_ }
foreach ($e in $exes) { if (-not (Test-Path $e)) { throw "Missing $e after publish." } }

function Find-SignTool {
    $cmd = Get-Command signtool.exe -ErrorAction SilentlyContinue
    if ($cmd) { return $cmd.Source }
    $kits = Join-Path ${env:ProgramFiles(x86)} 'Windows Kits\10\bin'
    $found = Get-ChildItem $kits -Recurse -Filter signtool.exe -ErrorAction SilentlyContinue |
        Where-Object { $_.FullName -match '\\x64\\' } | Sort-Object FullName -Descending | Select-Object -First 1
    if (-not $found) { throw 'signtool.exe not found. Install the Windows SDK signing tools.' }
    return $found.FullName
}

function Invoke-Sign([string[]]$files) {
    $signtool = Find-SignTool
    Invoke-Checked $signtool (@('sign', '/sha1', $CertThumbprint, '/fd', 'SHA256', '/tr', $TimestampUrl, '/td', 'SHA256', '/d', 'SafeFrame') + $files)
}

function Assert-OneSigner([string[]]$files) {
    $thumbs = foreach ($f in $files) {
        $sig = Get-AuthenticodeSignature $f
        if ($sig.Status -ne 'Valid') { throw "$f signature is $($sig.Status): $($sig.StatusMessage)" }
        $sig.SignerCertificate.Thumbprint
    }
    if (@($thumbs | Sort-Object -Unique).Count -ne 1) { throw 'Executables are signed by different certificates.' }
}

if ($CertThumbprint) {
    Write-Host '== Sign binaries' -ForegroundColor Cyan
    # Sign our own assemblies too, not just the three executables.
    $ours = Get-ChildItem $publish -File | Where-Object { $_.Name -like 'SafeFrame*.dll' } | ForEach-Object FullName
    Invoke-Sign ($exes + $ours)
    Assert-OneSigner $exes
}

Write-Host '== MSI' -ForegroundColor Cyan
Invoke-Checked dotnet @('build', (Join-Path $root 'installer\SafeFrame.Installer\SafeFrame.Installer.wixproj'),
    '-c', 'Release', '-nologo', "-p:PublishDir=$publish", "-p:ProductVersion=$Version")

$msiSource = Get-ChildItem -Path $(if ($env:SAFEFRAME_ARTIFACTS) { Join-Path $env:SAFEFRAME_ARTIFACTS 'installer\bin' } else { Join-Path $root 'artifacts\installer\bin' }) `
    -Recurse -Filter SafeFrame.msi | Sort-Object LastWriteTime -Descending | Select-Object -First 1
if (-not $msiSource) { throw 'SafeFrame.msi was not produced.' }
$msi = Join-Path $OutDir "SafeFrame-$Version-x64.msi"
Copy-Item $msiSource.FullName $msi -Force

if ($CertThumbprint) {
    Write-Host '== Sign MSI' -ForegroundColor Cyan
    Invoke-Sign @($msi)
    Assert-OneSigner ($exes + $msi)
}

$hash = (Get-FileHash $msi -Algorithm SHA256).Hash
$size = (Get-Item $msi).Length
"$hash  $(Split-Path $msi -Leaf)" | Set-Content -Encoding ascii (Join-Path $OutDir 'SHA256SUMS.txt')

Write-Host ''
Write-Host "MSI:    $msi"
Write-Host "SHA256: $hash"
Write-Host "Size:   $size bytes"
Write-Host "Signed: $([bool]$CertThumbprint)"
Write-Host "Next (optional): dotnet run --project tools/SafeFrame.ReleaseTool -- sign --key <key.pem> --version $Version --url <https url of the uploaded .msi> --msi `"$msi`" --out manifest.json"
