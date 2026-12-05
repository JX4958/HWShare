$ErrorActionPreference = 'Stop'
$Root = Split-Path -Parent $MyInvocation.MyCommand.Path
$Project = Join-Path $Root 'src\HuaweiShare\HuaweiShare.csproj'
$Payload = Join-Path $Root 'build\payload'
$Release = Join-Path $Root 'release'
$Shell = Join-Path $Root 'shell'
$Signtool = (Get-Command signtool.exe -ErrorAction SilentlyContinue).Source
if (-not $Signtool) { $Signtool = 'D:\Windows Kits\10\bin\10.0.26100.0\x64\signtool.exe' }
$MakeAppx = (Get-Command makeappx.exe -ErrorAction SilentlyContinue).Source
if (-not $MakeAppx) { $MakeAppx = 'D:\Windows Kits\10\bin\10.0.26100.0\x64\makeappx.exe' }
$PfxCandidates = @(
    $env:HWSHARE_PFX,
    (Join-Path $env:LOCALAPPDATA 'HWShareBuild\HWShare.pfx'),
    'D:\HWShare experiment\04_参考资料\签名证书\HWShare\HWShare.pfx'
)
$Pfx = $PfxCandidates | Where-Object { $_ -and (Test-Path -LiteralPath $_) } | Select-Object -First 1
if (-not $Pfx) { throw '找不到签名证书 HWShare.pfx；请设置 HWSHARE_PFX。' }
$PfxPassword = $env:HWSHARE_PFX_PASSWORD
if (-not $PfxPassword) { throw '请设置环境变量 HWSHARE_PFX_PASSWORD 后重试。' }
$ShellDll = Join-Path $Shell 'build\HuaweiShareShell.dll'
$ShellMsix = Join-Path $Shell 'build\HWShareShell.msix'
$ShellPackage = Join-Path $Shell 'package'

if (Test-Path -LiteralPath $Payload) { Remove-Item -LiteralPath $Payload -Recurse -Force }
New-Item -ItemType Directory -Path $Payload -Force | Out-Null
New-Item -ItemType Directory -Path $Release -Force | Out-Null

dotnet publish $Project -c Release -r win-x64 --self-contained true -o $Payload
if ($LASTEXITCODE -ne 0) { throw 'dotnet publish failed' }
Copy-Item -LiteralPath (Join-Path $Root 'README.md'),(Join-Path $Root 'LICENSE_GPL-3.0.txt'),(Join-Path $Root '第三方组件说明.md') -Destination $Payload -Force
$LicenseDir = Join-Path $Payload 'licenses'
New-Item -ItemType Directory -Path $LicenseDir -Force | Out-Null
$SourceFiles = Get-ChildItem -LiteralPath (Join-Path $Root 'src\HuaweiShare\Protocol') -Filter '*.cs' | Select-Object -ExpandProperty FullName
Compress-Archive -LiteralPath ($SourceFiles + (Join-Path $Root 'LICENSE_GPL-3.0.txt')) -DestinationPath (Join-Path $LicenseDir 'protocol-source.zip') -Force

Copy-Item -LiteralPath (Join-Path $Payload 'HuaweiShare.exe') -Destination (Join-Path $ShellPackage 'HuaweiShare.exe') -Force

cmd /c "`"$(Join-Path $Shell 'build-shell.cmd')`""
if ($LASTEXITCODE -ne 0) { throw 'shell DLL build failed' }

& $Signtool sign /f $Pfx /p $PfxPassword /fd SHA256 /tr 'http://timestamp.digicert.com' /td SHA256 $ShellDll
if ($LASTEXITCODE -ne 0) { throw 'shell DLL signing failed' }
Copy-Item -LiteralPath $ShellDll -Destination (Join-Path $ShellPackage 'HuaweiShareShell.dll') -Force

& $MakeAppx pack /d $ShellPackage /p $ShellMsix /o /nv
if ($LASTEXITCODE -ne 0) { throw 'MakeAppx packaging failed' }

& $Signtool sign /f $Pfx /p $PfxPassword /fd SHA256 /tr 'http://timestamp.digicert.com' /td SHA256 $ShellMsix
if ($LASTEXITCODE -ne 0) { throw 'MSIX signing failed' }

$CerCandidates = @(
    [IO.Path]::ChangeExtension($Pfx, '.cer'),
    'D:\HWShare experiment\04_参考资料\签名证书\HWShare\HWShare.cer'
)
$Cer = $CerCandidates | Where-Object { $_ -and (Test-Path -LiteralPath $_) } | Select-Object -First 1
if (-not $Cer) { throw '找不到 HWShare.cer；请和 HWShare.pfx 放在同一目录。' }
New-Item -ItemType Directory -Path (Join-Path $Shell 'build') -Force | Out-Null
Copy-Item -LiteralPath $Cer -Destination (Join-Path $Shell 'build\HWShare.cer') -Force

$IsccCandidates = @(
    $env:ISCC,
    (Join-Path $Root 'build\tools\InnoSetup\ISCC.exe'),
    'D:\HWShare experiment\06_工具与环境\源码构建工具\InnoSetup\ISCC.exe'
)
$ISCC = $IsccCandidates | Where-Object { Test-Path -LiteralPath $_ } | Select-Object -First 1
if (-not $ISCC) { throw '找不到 Inno Setup ISCC.exe；请安装 Inno Setup 6 或设置 build\tools。' }
& $ISCC (Join-Path $Root 'installer\HuaweiShare.iss')
if ($LASTEXITCODE -ne 0) { throw 'Inno Setup compilation failed' }
Get-ChildItem -LiteralPath $Release -Filter '*.exe' | Select-Object FullName,Length,LastWriteTime
