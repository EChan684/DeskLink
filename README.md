# DeskLink

### [下载 MSI](https://github.com/EChan684/DeskLink/releases/download/v3.1.3/DeskLink-3.1.3-x64.msi)

**Windows 10 / 11 x64** · 双击 MSI 即可安装，内含 TightVNC Viewer 和备用 OpenSSH 客户端，无需编译。

在 Windows 上管理多台云端训练机，打开远程桌面和 SSH 终端，双向传输数据集、模型和训练结果。

**已适配 AutoDL、智星云、恒源云。**

**推荐恒源云用户使用「恒源云专属通道」传输文件。** AutoDL 和智星云用户可选择「SSH 多通道直传」。

![DeskLink 主界面，使用示例训练机展示远程桌面、终端和文件传输入口](docs/desklink.png)

*截图使用示例账号、主机和文件路径。传输进度与速率为演示数据。*

## 第一次连接

1. DeskLink 3.1.3 的 MSI 未签名，请先[核对 SHA-256](https://github.com/EChan684/DeskLink/releases/tag/v3.1.3)，再双击安装并启动 DeskLink。运行客户端需要 .NET Framework 4.8 或更高版本。
2. 在云平台控制台复制实例的 SSH 登录命令。点击 **＋ 添加**，给机器起名，把命令粘贴到「机器地址」。例如 `ssh -p 2222 demo@gpu.example.com` 会自动填入主机、用户名和端口。
3. 需要图形界面时选择 **Linux 远程桌面**。只想查看日志或执行命令时选 **仅 SSH 终端**。私钥和跳板机可在「高级设置」中指定。
4. 首次连接前请通过可信渠道核对主机指纹，并保持「静默连接」关闭。点击 **保存并连接**，按提示完成登录。之后可以双击左侧机器名重新连接。

> Linux 桌面初始化可能安装桌面组件、部署脚本并写入 SSH 公钥。请仅在获授权的机器上操作。图形连接需要实例允许 SSH 端口转发，具体可用性取决于镜像和账户权限。当前版本可能自动接受新主机密钥。

<details>
<summary>查看高级设置截图 · 私钥、跳板机与静默连接</summary>

展开「高级设置」，点击「浏览」选择本机私钥文件。需要通过跳板机连接时，可填写 SSH 别名或 `user@bastion.example.com:22`。确认免交互登录可用后，再开启「静默连接」。

![高级设置中的私钥文件、跳板机、静默连接和重新配置环境入口](docs/advanced.png)

</details>

### 初始化 Linux 桌面

首次保存时，DeskLink 会检查远端已有的桌面和服务，按需补装组件。下图中，训练机已有 GNOME 桌面，正在补装 VNC 组件。想先用终端时，可以点击「跳过，稍后配置」，之后从「高级设置」中选择「重新配置环境」。

<img src="docs/setup.png" width="570" alt="Linux 桌面初始化的四个步骤，当前正在下载缺少的组件">

### 在远程桌面中操作

连接 Linux VNC 桌面后，屏幕顶部会显示悬浮工具栏。

<img src="docs/toolbar.png" width="500" alt="训练机的悬浮工具栏，包含缩放、刷新、全屏、传输、收起和断开按钮">

从左到右依次是自适应缩放、原始比例、刷新、全屏、传输文件、收起和断开。查看图像细节时可以切到 **1:1**，传数据时点击向上箭头即可打开传输窗口。

连接 Windows 电脑时，选择 **Windows 远程桌面**，通过系统自带的 RDP 客户端连接。

## 传输文件

选中机器后点击 **传输文件**，选择上传或下载。两个方向都可以查看进度和速率。

| 通道 | 适用场景 | 默认上传目录 |
| --- | --- | --- |
| 恒源云专属通道 | **恒源云首选**。通过恒源云 OSS 个人数据空间中转，使用无压缩 tar 打包目录，传输完成后可清理中转包 | `/hy-tmp/transbox` |
| SSH 多通道直传 | 适用于 AutoDL、智星云及其他支持 SSH 的 Linux 主机。恒源云用户不便使用 OSS 时也可选用。支持分片并发、断点续传和 SHA-256 分块校验 | `~/transbox` |

### 用恒源云专属通道下载训练结果

选择「恒源云专属通道」→「下载到本机」，点击「浏览远端」选择文件或整个实验目录。填写恒源云账号和密码，选好本机保存目录后点击「开始下载」。勾选「下载后自动解压还原目录」可保留原有目录结构和中文文件名。

<img src="docs/hy-download.png" width="640" alt="恒源云专属通道下载示例，展示远端目录、本机保存位置和中转包清理选项">

### 用 SSH 多通道直传上传数据集

选择「SSH 多通道直传」→「上传到云端」，将数据集文件夹拖入窗口，确认远端保存目录和并发通道数，点击「开始上传」。如果传输中断，重新选择相同的文件和目标目录，DeskLink 可从已完成的分块继续传输。下图底部的「续传」日志显示当前文件已完成 12 个分块，共 45 个。

<img src="docs/ssh-upload.png" width="640" alt="SSH 三通道并发上传示例，展示传输速率、预计剩余时间和分块续传日志">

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
