param(
    [Parameter(Mandatory = $true)]
    [string]$AppDir
)

$ErrorActionPreference = 'SilentlyContinue'
$logDir = Join-Path $env:ProgramData 'HWShare'
$logPath = Join-Path $logDir 'install-menu.log'
New-Item -ItemType Directory -Path $logDir -Force | Out-Null

function Write-Log([string]$text) {
    try {
        Add-Content -LiteralPath $logPath -Value "$(Get-Date -Format 'yyyy-MM-dd HH:mm:ss') $text" -Encoding UTF8
    } catch { }
}

Get-Process dllhost -ErrorAction SilentlyContinue | ForEach-Object {
    try {
        $modules = $_.Modules
        if ($modules | Where-Object { $_.FileName -like '*HuaweiShareShell.dll' }) {
            $_ | Stop-Process -Force -ErrorAction SilentlyContinue
        }
    } catch { }
}

$pkg = Get-AppxPackage -Name 'HWShareShell' -ErrorAction SilentlyContinue
if ($pkg) {
    Remove-AppxPackage -Package $pkg.PackageFullName -ErrorAction SilentlyContinue
    Write-Log 'MSIX 已移除'
}

$preferences = 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Explorer\ContextMenu\Preferences'
$extensionKey = Join-Path $preferences 'extensions\HWShareShell_88s3p82ws8qc0'
if (Test-Path -LiteralPath $extensionKey) {
    Remove-Item -LiteralPath $extensionKey -Recurse -Force -ErrorAction SilentlyContinue
}

$classic = 'HKCU:\Software\Classes\*\shell\HuaweiShare'
if (Test-Path -LiteralPath $classic) {
    Remove-Item -LiteralPath $classic -Recurse -Force -ErrorAction SilentlyContinue
}

Start-Process -FilePath 'ie4uinit.exe' -ArgumentList '-show' -WindowStyle Hidden -Wait -ErrorAction SilentlyContinue
Write-Log '卸载完成'
exit 0
