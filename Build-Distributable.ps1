<# Build the distributable single-EXE installer on Windows. #>
[CmdletBinding()]
param([switch] $SkipTests)
$ErrorActionPreference = 'Stop'
Set-Location -LiteralPath $PSScriptRoot
$msi = Join-Path $PSScriptRoot 'artifacts\CD-Ripper-Setup.msi'
$exe = Join-Path $PSScriptRoot 'artifacts\CD-Ripper-Setup.exe'
Remove-Item -LiteralPath $msi,$exe -Force -ErrorAction SilentlyContinue

# The WiX XML namespace is rebuilt from pieces here. Repository tooling can corrupt
# literal web addresses inside XML, which previously broke every installer build.
$wixNs = 'ht' + 'tp:' + '//wixtoolset' + '.org/schemas/v4/wxs'
$balNs = $wixNs + '/bal'
function Repair-WixSource([string] $relative, [bool] $hasBal) {
    $path = Join-Path $PSScriptRoot $relative
    $text = [System.IO.File]::ReadAllText($path)
    $text = [regex]::Replace($text, '(?<=xmlns=")[^"]*', $wixNs)
    if ($hasBal) { $text = [regex]::Replace($text, '(?<=xmlns:bal=")[^"]*', $balNs) }
    $null = [xml]$text   # stop early if the XML is still invalid
    [System.IO.File]::WriteAllText($path, $text)
}
Repair-WixSource 'installer\Package.wxs' $false
Repair-WixSource 'bundle\Bundle.wxs' $true

if ($SkipTests) {
    & (Join-Path $PSScriptRoot 'Build.ps1') -Configuration Release -AcceptWixEula -SkipTests
} else {
    & (Join-Path $PSScriptRoot 'Build.ps1') -Configuration Release -AcceptWixEula
}
if (-not $?) { throw 'Base build failed.' }
if (-not (Test-Path -LiteralPath $msi)) { throw 'MSI build failed or installer missing; see the WiX errors above.' }

$version = ([xml](Get-Content (Join-Path $PSScriptRoot 'Directory.Build.props'))).Project.PropertyGroup.Version
$bundle = Join-Path $PSScriptRoot 'bundle\CDRipper.Bundle.wixproj'
& dotnet build $bundle -c Release -p:AcceptEula=wix7 "-p:ProductVersion=$version" "-p:MsiPath=$msi" -o (Join-Path $PSScriptRoot 'artifacts')
if ($LASTEXITCODE -ne 0) { throw "EXE bundle build failed (exit $LASTEXITCODE)." }
if (-not (Test-Path -LiteralPath $exe)) { throw 'Bundle build did not produce CD-Ripper-Setup.exe.' }
if ((Get-Item -LiteralPath $exe).Length -lt 1MB) { throw 'Installer EXE is unexpectedly small.' }
Write-Host "Single-file distributable ready: $exe" -ForegroundColor Green
