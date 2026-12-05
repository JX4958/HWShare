$ErrorActionPreference = 'Continue'
$build = Join-Path $PSScriptRoot 'build'
$install = if ($env:HWSHARE_INSTALL) { $env:HWSHARE_INSTALL } else { 'D:\HWShare' }
$log = Join-Path $build 'elevate-test.log'
New-Item -ItemType Directory -Path $build -Force | Out-Null
Start-Transcript -Path $log -Force | Out-Null
try {
    certutil -addstore TrustedPeople (Join-Path $build 'HWShare.cer')
    certutil -addstore Root (Join-Path $build 'HWShare.cer')
    Add-AppxPackage -Path (Join-Path $build 'HWShareShell.msix') -ExternalLocation $install -ForceApplicationShutdown
    'ELEVATED_INSTALL_OK'
    Get-AppxPackage -Name HWShareShell | Format-List Name,PackageFullName,InstallLocation,Publisher,Version
} catch {
    'ELEVATED_FAILED'
    $_ | Format-List * -Force
}
Stop-Transcript | Out-Null
