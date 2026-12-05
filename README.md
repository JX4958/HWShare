# HWShare

非官方声明：本项目是开源社区维护的华为分享（Huawei Share）兼容协议实现方案，不是华为官方产品，也不是华为分享的官方客户端或组件，与华为技术有限公司及其关联公司没有隶属、合作、授权或背书关系。“华为”“华为分享”“Huawei Share”等名称与商标归华为所有，此处仅用于说明本实现兼容的协议与功能，不代表华为官方认可或支持。项目不包含华为官方 SDK、专有二进制或反编译代码；协议实现基于公开资料和开源项目 anDrop（GPL-3.0-only）。

Windows上的华为分享（Huawei Share）兼容协议实现。

协议实现来自 anDrop（GPL-3.0-only）

版本：1.2.1  
平台：Windows 10 1809+ / Windows 11，x64（当前安装包按 Windows 11 22000+ 打包，见“安装与使用注意”）  
许可：GPL-3.0-only

当前版本已经实现**电脑 → 手机、手机 → 电脑双向传输**

## 功能

- 局域网发现华为手机 / 平板，电脑与设备互传文件。
- 手机向电脑发送时，电脑出现在华为分享面板；电脑可接收、拒绝，支持 45 秒超时与自动接收。
- 电脑向手机发送时，可直接选文件、拖入窗口，或右键“发送到华为设备”。
- 后台常驻托盘，开机自启；关闭窗口只退出界面，不影响后台收发。
- 固定 RSA-2048 身份，重启应用或电脑后身份不变；设置、身份、日志保存在 `%LOCALAPPDATA%\HuaweiShare`。
- 原生 WPF 界面，无控制台窗口；自包含 .NET 发布。

## 手机端为什么显示为 Mac

华为分享发现报文里的 `type:12` 只表示“这是电脑”，并不携带 Windows/macOS 类型。HWShare 在 `extendServiceData` 中固定发送 `osType:2`；Nova 等设备会把 `osType:2` 映射为 Apple/Mac，所以分享面板把它显示成 Mac。

这是协议兼容值，不是读取了本机硬件，也不是伪装成 Mac 绕过认证。当前实测这个值能让 Nova 显示电脑；改成其他值可能导致部分设备不显示。手机向电脑发送时，Nova 会按 Apple 生态走 `IShareEcologyAuthSession`，1.2.1 的接收端已经实现这条路径，因此“显示为 Mac”不影响双向传输。

## 安装与使用注意

- **系统与目录**：安装包当前按 Windows 11 22000+ 打包（`installer/HuaweiShare.iss` 的 `MinVersion`），默认安装到 `D:\HWShare`；没有 D 盘或想换位置，在安装向导里改。主程序代码目标 Windows 10 1809+，但安装器和 Win11 一级右键菜单按 Win11 验证。
- **管理员权限与证书**：安装需要管理员权限；会写 `HKLM\Software\HWShare`、开机启动项，并注册 MSIX 右键菜单。MSIX 壳使用项目自签名证书，安装脚本会把 `HWShare.cer` 加入本机“受信任的根证书颁发机构”和 `TrustedPeople`；只在你信任安装包来源时继续。安装包没有公共 CA 代码签名，SmartScreen 可能提示“未知发布者”，需要“更多信息 → 仍要运行”。
- **防火墙**：首次启动允许 Windows 防火墙的“专用网络”；需要放行 **UDP 5684 入站** 和 **TCP 38790–38819 入站**。没有弹窗时手动在防火墙允许 `HuaweiShare.exe`。
- **网络**：手机和电脑同一局域网/同一网段；路由器关闭 AP 隔离/客户端隔离；Windows 网络配置为“专用”。手机端打开华为分享，允许“所有人可见”或把电脑加入信任设备。
- **首次接收**：手机向电脑发送时，电脑会弹出接收确认，45 秒未确认会超时；可在设置中开启自动接收。
- **端口冲突**：华为电脑管家或其他华为分享服务占用 `5684` 时，电脑可能无法被发现；先退出这些程序。
- **数据位置**：设置、身份、日志在 `%LOCALAPPDATA%\HuaweiShare`；删除 `identity.pem` 会让手机把电脑当成新设备。卸载时安装器会询问是否删除这些数据，已接收文件不会删除。

## 协议链路

一次完整互传分为四段：

1. **广播发现**：UDP 5684，向子网广播地址和 `224.0.0.1` 组播发送华为分享发现报文；设备回包携带设备名、型号、IP、端口与能力位。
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
- 手机端显示为 Mac 是 `osType:2` 的预期兼容表现，不是故障；原因见“手机端为什么显示为 Mac”。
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
