param(
    [Parameter(Mandatory = $true)]
    [string]$AppDir
)

$ErrorActionPreference = 'Stop'
$logDir = Join-Path $env:ProgramData 'HWShare'
$logPath = Join-Path $logDir 'install-menu.log'
New-Item -ItemType Directory -Path $logDir -Force | Out-Null

function Write-Log([string]$text) {
    try {
        Add-Content -LiteralPath $logPath -Value "$(Get-Date -Format 'yyyy-MM-dd HH:mm:ss') $text" -Encoding UTF8
    } catch { }
}

try {
    $packaging = Join-Path $AppDir 'packaging'
    $dllSource = Join-Path $packaging 'HuaweiShareShell.dll'
    $dllDest = Join-Path $AppDir 'HuaweiShareShell.dll'
    $msix = Join-Path $packaging 'HWShareShell.msix'
    $cer = Join-Path $packaging 'HWShare.cer'
    if (-not (Test-Path -LiteralPath $msix)) { throw "MSIX 不存在: $msix" }
    if (-not (Test-Path -LiteralPath $cer)) { throw "证书不存在: $cer" }
    if (-not (Test-Path -LiteralPath $dllSource)) { throw "Shell DLL 不存在: $dllSource" }

    # 停掉可能加载旧 Shell DLL 的代理进程，避免文件占用。
    Get-Process dllhost -ErrorAction SilentlyContinue | ForEach-Object {
        try {
            $modules = $_.Modules
            if ($modules | Where-Object { $_.FileName -like '*HuaweiShareShell.dll' }) {
                $_ | Stop-Process -Force -ErrorAction SilentlyContinue
            }
        } catch { }
    }
    Start-Sleep -Milliseconds 500

    Copy-Item -LiteralPath $dllSource -Destination $dllDest -Force
    Write-Log 'Shell DLL 已更新'
    & certutil.exe -addstore -f Root $cer 2>&1 | Out-Null
    if ($LASTEXITCODE -ne 0) { throw 'certutil 添加 Root 失败' }
    & certutil.exe -addstore -f TrustedPeople $cer 2>&1 | Out-Null
    if ($LASTEXITCODE -ne 0) { throw 'certutil 添加 TrustedPeople 失败' }

    $existing = Get-AppxPackage -Name 'HWShareShell' -ErrorAction SilentlyContinue
    if ($existing) {
        Add-AppxPackage -Path $msix -ExternalLocation $AppDir -ForceUpdateFromAnyVersion -ForceApplicationShutdown
    } else {
        Add-AppxPackage -Path $msix -ExternalLocation $AppDir
    }
    Write-Log 'MSIX 安装/更新完成'

    $preferences = 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Explorer\ContextMenu\Preferences'
    New-Item -Path $preferences -Force | Out-Null
    $showExtensions = Join-Path $preferences 'ShowExtensions'
    New-Item -Path $showExtensions -Force | Out-Null
    New-ItemProperty -Path $showExtensions -Name 'Enabled' -PropertyType DWord -Value 1 -Force | Out-Null

    $extensionKey = Join-Path $preferences 'extensions\HWShareShell_88s3p82ws8qc0'
    New-Item -Path $extensionKey -Force | Out-Null
    New-ItemProperty -Path $extensionKey -Name 'Enabled' -PropertyType DWord -Value 1 -Force | Out-Null
    Write-Log '一级菜单偏好已写入'

    $classic = 'HKCU:\Software\Classes\*\shell\HuaweiShare'
    if (Test-Path -LiteralPath $classic) {
        Remove-Item -LiteralPath $classic -Recurse -Force -ErrorAction SilentlyContinue
        Write-Log '经典二级菜单已移除'
    }

    Start-Process -FilePath 'ie4uinit.exe' -ArgumentList '-show' -WindowStyle Hidden -Wait -ErrorAction SilentlyContinue
    Write-Log '安装成功'
    exit 0
}
catch {
    Write-Log ('安装失败: ' + $_.Exception.Message)
    exit 1
}
