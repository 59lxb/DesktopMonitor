# 桌面监控（DesktopMonitor）

桌面监控是基于 .NET 9 和 Windows Forms 的 Windows 悬浮窗程序。它显示 CPU 和显卡的温度与使用率、内存占用、硬盘读写速度、网络上传和下载速度，以及前台应用的 FPS。

## 在 Windows x64 电脑上运行

1. 将整个 `publish` 文件夹复制到目标电脑的固定位置，保留其中的 DLL、配置文件和子目录。只有源码时，先按下方步骤打包。
2. 如果电脑尚未安装 **.NET 9 桌面运行时**，在微软下载页找到 **.NET Desktop Runtime 9.0**，选择 Windows **x64** 安装包。[下载 .NET 9](https://dotnet.microsoft.com/zh-cn/download/dotnet/9.0)
3. 双击 `publish\DesktopMonitor.exe`。如果更换了电脑或安装路径，请为这个 EXE 重新创建快捷方式。项目中的 `桌面监控.lnk` 使用绝对路径。

当前发布包依赖电脑上安装的桌面运行时。只复制 EXE 会缺少程序所需的文件。

## 使用悬浮窗

- 按住鼠标左键拖动悬浮窗。右键单击悬浮窗或系统托盘图标，打开设置菜单。
- 在「显示项目」中选择要显示的指标。重新勾选的项目会追加到末尾。全部隐藏后，可从托盘菜单恢复显示。
- 通过「排列方向」和「排数」选择横排、竖排、一排或两排。还可以设置窗口层级、贴边折叠和开机启动。
- 左键单击内存占用区域，可尝试回收当前用户会话中可访问进程的工作集。

如果温度或 FPS 显示 `--`，可以退出程序后尝试以管理员身份运行。温度读数取决于硬件传感器支持情况。FPS 依赖 Windows 事件跟踪权限，以及前台应用是否产生可识别的 DXGI 或 D3D9 呈现事件。

## 从源码打包

在 Windows x64 上双击项目根目录的 [打包程序.bat](./打包程序.bat)。首次联网打包时，脚本会通过 [Get-Sdk.ps1](./Get-Sdk.ps1) 下载并校验 .NET SDK 9.0.305，解压到项目内的 `.dotnet` 目录。

脚本按 [packages.lock.json](./packages.lock.json) 锁定的版本还原依赖，再以 Release 配置发布。默认输出为 `publish\DesktopMonitor.exe`。

如果运行中的程序占用了 `publish\DesktopMonitor.dll`，脚本会改用 `publish-随机数-随机数` 目录。请以打包窗口最后显示的 `Published` 路径为准。原快捷方式仍指向原来的目录。

### 为什么会有多个 EXE

| 文件 | 用途 |
| --- | --- |
| `obj\Release\net9.0-windows\apphost.exe` | 构建过程中生成的启动程序 |
| `bin\Release\net9.0-windows\DesktopMonitor.exe` | Release 编译输出 |
| `publish\DesktopMonitor.exe` | 发布包的启动入口 |

分发时只需要复制本次打包生成的整个发布目录。

## 迁移开发环境

联网开发时，克隆仓库或复制以下文件到新电脑，再运行 `打包程序.bat`。

- 项目根目录下的所有 `*.cs`、`DesktopMonitor.csproj` 和 `DesktopMonitor.ico`
- `packages.lock.json`、`打包程序.bat` 和 `Get-Sdk.ps1`

手动复制时，如果要保留 Git 历史，请一并复制隐藏的 `.git` 目录。构建时会重新生成 `bin`、`obj` 和 `.nuget-packages`。

离线打包还需要从原电脑复制以下两个目录，放在新电脑的项目根目录中。它们由 `.gitignore` 忽略，需要单独传输。

| 目录 | 内容 |
| --- | --- |
| `.dotnet` | 已解压的 Windows x64 SDK，包含 `dotnet.exe` |
| `.nuget-feed` | 锁定依赖及其传递依赖所需的全部 `.nupkg` 文件 |

只要 `.nuget-feed` 中有 `.nupkg` 文件，脚本就会使用该目录作为唯一的 NuGet 源。离线迁移前请确认包齐全。普通联网打包会将依赖缓存到 `.nuget-packages`，需要另行准备本地包源。

## 迁移显示设置

显示项目及顺序、窗口层级、贴边折叠和排列方式保存在当前 Windows 用户的注册表中。需要保留这些设置时，可以按以下步骤迁移。

1. 在旧电脑上退出桌面监控，打开注册表编辑器 `regedit`。
2. 选中 `HKEY_CURRENT_USER\Software\DesktopMonitor`，右键导出为 `.reg` 文件。
3. 在新电脑上登录要使用桌面监控的账号，退出正在运行的桌面监控，导入该文件后重新启动程序。
4. 如需开机启动，在新电脑的托盘菜单中重新勾选「开机启动」。启动项单独保存了 EXE 的完整路径。
