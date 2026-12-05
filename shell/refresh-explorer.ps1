$ErrorActionPreference = 'SilentlyContinue'

# 以当前登录用户身份重启资源管理器，使 Windows 11 一级右键菜单偏好立即生效。
Get-Process explorer | Stop-Process -Force
Start-Sleep -Seconds 1
Start-Process -FilePath (Join-Path $env:WINDIR 'explorer.exe')
