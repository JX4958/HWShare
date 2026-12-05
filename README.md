# HWShare

Windows 上的华为分享（Huawei Share）局域网发现与双向文件传输实现。协议层为原生 C#，不依赖华为电脑管家、华为账号、Python 或任何外部运行时。

版本：1.2.1  
平台：Windows 10 1809+ / Windows 11，x64  
许可：GPL-3.0-only

## 功能

- 局域网发现华为手机 / 平板，电脑与设备互传文件。
- 手机向电脑发送时，电脑出现在华为分享面板；电脑可接收、拒绝，支持 45 秒超时与自动接收。
- 电脑向手机发送时，可直接选文件、拖入窗口，或右键“发送到华为设备”。
- 后台常驻托盘，开机自启；关闭窗口只退出界面，不影响后台收发。
- 固定 RSA-2048 身份，重启应用或电脑后身份不变；设置、身份、日志保存在 `%LOCALAPPDATA%\HuaweiShare`。
- 原生 WPF 界面，无控制台窗口；自包含 .NET 发布。

## 协议链路

一次完整互传分为四段：

1. **广播发现**：UDP 多播 `239.255.255.250:5684`，发送华为分享发现报文；设备回包携带设备名、型号、IP、端口与能力位。
2. **建立连接**：TCP 连接设备广告的分享端口（华为设备通常为随机高位端口），按帧格式交换 JSON 报文。
3. **身份握手**：交换 RSA 公钥与随机挑战，双方各自用固定身份私钥签名；校验通过后派生会话密钥，后续报文 AES-GCM 加密。
4. **文件传输**：发送方发 `dfile` 请求，接收方确认后按块传输；每块带序号与校验，完成后校验整文件 SHA-256。

详细字段、字节序、超时与状态机见 [`docs/02_协议实现说明.md`](docs/02_协议实现说明.md)。

## 目录

```text
src/HuaweiShare/          主程序（WPF + 协议实现）
src/HuaweiShare/Protocol/ 广播、CoAP、握手、加密、DFile、收发会话
tests/ProtocolHarness/    协议测试工具
shell/                    MSIX 上下文菜单壳
installer/                Inno Setup 安装脚本
docs/                     功能架构、协议、身份密钥、构建发布、设备兼容性
```

## 构建

前置：

- .NET 10 SDK
- Visual Studio 2022/2026（含“使用 C++ 的桌面开发”与 Windows SDK）
- Inno Setup 6（`ISCC.exe`）
- Windows SDK 的 `signtool.exe`、`makeappx.exe`

```powershell
$env:HWSHARE_PFX = "$env:LOCALAPPDATA\HWShareBuild\HWShare.pfx"
$env:HWSHARE_PFX_PASSWORD = "<证书密码>"
.\build.ps1
```

`build.ps1` 会发布自包含主程序、编译并签名 MSIX 壳、调用 Inno Setup 生成安装包。签名证书和密码不进入仓库，读取顺序：

1. 环境变量 `HWSHARE_PFX`
2. `%LOCALAPPDATA%\HWShareBuild\HWShare.pfx`
3. 本地归档 `D:\HWShare experiment\04_参考资料\签名证书\HWShare\HWShare.pfx`

只编译主程序：

```powershell
dotnet build .\src\HuaweiShare\HuaweiShare.csproj -c Release
```

## 已知边界

- 只传普通文件，不支持直接发送文件夹、链接或同名文件批量发送；文件夹请先压缩。
- 固定身份保证电脑身份稳定，但不能强制手机绕过自身的可见性与信任策略。
- 不包含华为电脑管家、华为账号或登录态；不依赖系统 Python。
- 手机型号、系统版本差异见 [`docs/05_设备兼容性与实验.md`](docs/05_设备兼容性与实验.md)。

## 文档

- [功能与架构](docs/01_功能与架构.md)
- [协议实现说明](docs/02_协议实现说明.md)
- [身份与密钥说明](docs/03_身份与密钥说明.md)
- [构建与发布](docs/04_构建与发布.md)
- [设备兼容性与实验](docs/05_设备兼容性与实验.md)

## 开源与许可

协议实现参考 anDrop / NekoDrop（GPL-3.0-only）的华为分享流程，重写为 C#。许可全文见 [`LICENSE_GPL-3.0.txt`](LICENSE_GPL-3.0.txt)，第三方组件见 [`第三方组件说明.md`](第三方组件说明.md)。
