# DeskLink

<p align="center">
  <a href="https://github.com/EChan684/DeskLink/releases/download/v3.1.3/DeskLink-3.1.3-x64.msi"><img src="docs/download-windows.svg" width="510" alt="立即下载 DeskLink 3.1.3 安装包（Windows x64）"></a>
</p>

<p align="center">
  <strong><a href="https://github.com/EChan684/DeskLink/releases/download/v3.1.3/DeskLink-3.1.3-x64.msi">⬇ 点击直接下载 MSI 安装包（3.25 MiB）</a></strong> · <a href="https://github.com/EChan684/DeskLink/releases/tag/v3.1.3">版本说明与 SHA-256 校验</a>
</p>

**Windows 10 / 11 x64** · 双击 MSI 即可安装，内含 TightVNC Viewer 和备用 OpenSSH 客户端，无需编译。

在 Windows 上管理多台云端训练机，打开远程桌面和 SSH 终端，双向传输数据集、模型和训练结果。

**已适配 AutoDL、智星云、恒源云。** 三个平台都可以使用 SSH 多通道直传，恒源云还支持通过个人数据空间中转文件。

![DeskLink 主界面，使用示例训练机展示远程桌面、终端和文件传输入口](docs/desklink.png)

## 第一次连接

1. [下载 DeskLink 3.1.3 安装包](https://github.com/EChan684/DeskLink/releases/download/v3.1.3/DeskLink-3.1.3-x64.msi)。该 MSI 未签名，请先[核对 SHA-256](https://github.com/EChan684/DeskLink/releases/tag/v3.1.3)，再双击安装并启动 DeskLink。运行客户端需要 .NET Framework 4.8 或更高版本。
2. 在云平台控制台复制实例的 SSH 登录命令。点击 **＋ 添加**，给机器起名，把命令粘贴到「机器地址」。例如 `ssh -p 2222 demo@gpu.example.com` 会自动填入主机、用户名和端口。
3. 需要图形界面时选择 **Linux 远程桌面**。只想查看日志或执行命令时选 **仅 SSH 终端**。私钥和跳板机可在「高级设置」中指定。
4. 首次连接前请通过可信渠道核对主机指纹，并保持「静默连接」关闭。点击 **保存并连接**，按提示完成登录。之后可以双击左侧机器名重新连接。

> Linux 桌面初始化可能安装桌面组件、部署脚本并写入 SSH 公钥。请仅在获授权的机器上操作。图形连接需要实例允许 SSH 端口转发，具体可用性取决于镜像和账户权限。当前版本可能自动接受新主机密钥。

## 传输文件

选中机器后点击 **传输文件**，选择上传或下载。两个方向都可以查看进度和速率。

| 通道 | 适用场景 | 默认上传目录 |
| --- | --- | --- |
| SSH 多通道直传 | AutoDL、智星云、恒源云及其他支持 SSH 的 Linux 主机。支持分片并发、断点续传和 SHA-256 分块校验 | `~/transbox` |
| 恒源云专属通道 | 通过恒源云 OSS 个人数据空间中转。使用无压缩 tar 打包目录，可在完成后清理中转包 | `/hy-tmp/transbox` |

远程桌面的悬浮工具栏支持缩放、全屏、刷新和文件传输。连接 Windows 电脑时，选择 **Windows 远程桌面**，通过系统自带的 RDP 客户端连接。

## 从源码构建

在 Windows x64 上安装 .NET Framework 4.8，在仓库根目录打开 PowerShell。编译脚本会生成主程序、密码提示助手和本地检查程序。

```powershell
# 先审阅 compile.ps1。下面的执行策略只作用于本次编译进程。
powershell.exe -NoProfile -ExecutionPolicy Bypass -File .\compile.ps1
```

**仅自行编译时需要此步骤。** 如需使用 VNC 桌面或制作安装包，请从 [TightVNC 官网](https://www.tightvnc.com/download.php) 获取 Windows 版 TightVNC Viewer，将 `tvnviewer.exe` 放在 `payload\DeskLink.exe` 旁边。3.1.3 的 MSI 已包含 Viewer 2.8.85。

```powershell
# 直接运行
.\payload\DeskLink.exe
```

### 本地检查与 MSI 打包

使用 64 位 Python 3.10（含 `msilib`）和 `pywin32`。运行检查需要桌面会话，检查程序使用示例配置和本机回环连接。

```powershell
python -m pip install pywin32
.\checks\Checks.exe
python .\msi.py
```

安装包输出到 `dist\DeskLink-3.1.3-x64.msi`。安装时可自选目录，升级时可沿用原目录。安装后的客户端无需本机 Python。

客户端优先使用系统 OpenSSH。备用组件来自 [Win32-OpenSSH 10.4.0.0p1-Preview](https://github.com/PowerShell/Win32-OpenSSH/releases/tag/10.4.0.0p1-Preview)，许可和声明见 [LICENSE.txt](vendor/LICENSE.txt) 与 [NOTICE.txt](vendor/NOTICE.txt)。打包时会根据 [SshHashes.cs](src/SshHashes.cs) 核对备用组件的 SHA-256。

## 配置与迁移

按 `Ctrl+N` 添加机器，`Ctrl+F` 搜索，`Ctrl+S` 保存，`Ctrl+Enter` 保存并连接。换电脑时可导出再导入机器列表。导出的 XML 包含主机地址、账号和私钥路径，请妥善保管。密码、私钥文件和已验证的主机指纹不会随配置迁移。

更多选项见[使用与迁移说明](payload/使用说明.txt)。

## 3.1.3 更新

修复恒源云专属通道下载时内嵌 Python 脚本的语法错误，并为传输接收端、恒源云上传及下载脚本增加语法检查。
