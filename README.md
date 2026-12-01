<div align="center">

# RemoteHub

**Windows 平台的多标签内嵌式远程桌面工作台**

把远程画面直接嵌进程序窗口，而不是弹出一个独立的系统远程桌面窗口。

![License](https://img.shields.io/badge/license-MIT-blue.svg)
![.NET](https://img.shields.io/badge/.NET-Framework%204.x-512BD4.svg)
![Windows](https://img.shields.io/badge/Windows-x64%20%2F%20x86-0078D4.svg)
![Build](https://github.com/pishipeng123/RemoteHub-Windows/actions/workflows/build.yml/badge.svg)
[![Release](https://img.shields.io/github/v/release/pishipeng123/RemoteHub-Windows?label=下载)](https://github.com/pishipeng123/RemoteHub-Windows/releases/latest)

</div>

---

## 直接下载

| 包 | 大小 | 说明 |
| --- | --- | --- |
| [**RemoteHub-1.10.1-Setup.exe**](https://github.com/pishipeng123/RemoteHub-Windows/releases/download/v1.10.1/RemoteHub-1.10.1-Setup.exe) | 2.1 MB | 安装版：开始菜单、桌面快捷方式、可选开机自启、「应用和功能」中可卸载 |
| [**RemoteHub-1.10.1-Portable.zip**](https://github.com/pishipeng123/RemoteHub-Windows/releases/download/v1.10.1/RemoteHub-1.10.1-Portable.zip) | 151 KB | 绿色版：解压即用，不写注册表、不装服务，整个目录可拷到 U 盘 |

需要其他版本见 [Releases 页面](https://github.com/pishipeng123/RemoteHub-Windows/releases)。

## 这是什么

市面上的远程工具大多分两类：调用系统 `mstsc.exe`（弹窗、要来回切窗口），或者自研私有协议客户端（被控端必须装 Agent）。

RemoteHub 走第三条路：**直接用 Windows 自带的 RDP ActiveX 控件（`mstscax.dll`），以进程内方式嵌在自己的窗体里**。

由此带来的直接结果：

- 远程画面就是程序窗口的一部分，**不弹第二个窗口**，切标签即可在多台主机之间切换；
- 被控端**不需要安装任何 Agent**，只要 Windows 系统里开着「远程桌面」就能连；
- 不引入私有协议、不联网、不采集任何数据，安全模型就是 Windows 自己的 RDP。

## 效果

### 主界面

主机台账在左侧，会话在工作区，顶部是一条 48px 的单行顶栏：品牌 · 命令图标 · 快速连接 · 主题 / 帮助 · 窗口按钮。原先的三层（标题栏 / 菜单栏 / 工具栏）已经压成一层。

![主界面](docs/screenshot-main.png)

### 命令面板（Ctrl K）

菜单栏里的全部命令和台账里的全部主机都在同一个搜索框里：输入命令名或主机名即时过滤，Enter 执行。

![命令面板](docs/screenshot-palette.png)

### 会话与标签页

每个远程连接占一个标签页。圆点是协议色：靛蓝 = RDP 桌面，青绿 = SSH 终端；颜色变淡表示未连接。

![会话标签](docs/screenshot-session.png)

### 多画面宫格

把前 2–4 个会话铺成网格，用于同时盯多台机器。

![多画面宫格](docs/screenshot-grid.png)

### 深色主题

![深色主题](docs/screenshot-dark.png)

### 新建连接

![新建连接](docs/screenshot-connection.png)

### 文件共享助手

![文件共享](docs/screenshot-transfer.png)

### 局域网扫描

![局域网扫描](docs/screenshot-scan.png)

### SSH 标签：终端与文件列表同屏，和 Windows 远程同一排标签

双击台账里的 Linux 主机，**和 Windows 远程桌面一样，就地在主窗口新开一个标签**（不再另开窗口）：标签内上方是内嵌终端、下方是 Linux 文件列表，同时可见，不用切视图；默认文件列表在下方一栏（整行宽度足够铺开「名称 / 大小 / 修改时间」三列），点顶部「切换布局」可移到左侧，中间分隔条可拖动。标签左侧小圆点区分状态：绿色 = 远程桌面已连上，蓝色 = Linux 终端在线，灰色 = 未连接；同一台 Linux 主机重复点开只切回已有标签。文件列表支持密码登录（含 Win10 自带 OpenSSH 8.1p1），无需先配密钥。**1.9.0 起只登录一次并保持会话**，双击文件夹、刷新、跳转、上传下载都复用同一条连接，不再重新握手，实测每次列目录约 50–100 毫秒。**1.9.1 起切目录跟随正确**：双击进入子目录后地址栏、每一行路径、拖拽上传目标都跟着当前目录走。**1.10.0 起 SSH 与 RDP 合并到同一个窗口的同一排标签**，关标签即回收内嵌 `ssh.exe` 与常驻 sftp 会话。

> 截图来自真实 Linux 服务器（`--unifiedtest`），文件列表是真实 SFTP 目录内容，不是演示数据。左图：一个 SSH 标签内部（左文件、右终端）；右图：同一排标签里同时开着 Windows 远程标签与 Linux 标签（圆点绿 = 远程桌面在线，蓝 = Linux 终端在线）。

![SSH 标签 · 终端与文件列表同屏](docs/screenshot-ssh-tab.png)

![同一排标签里 RDP 与 SSH 并存](docs/screenshot-ssh-tabs-mixed.png)

### 连接历史

![连接历史](docs/screenshot-history.png)

### 台账主密码 / 自动锁定

![锁定](docs/screenshot-lock.png)

> 截图使用示例数据生成，与任何真实主机无关。

## 功能

| 类别 | 能力 |
| --- | --- |
| 会话管理 | 多标签并行、标签状态点（在线 / 离线 / 当前）、关闭标签、重连、快速连接栏（输 IP 回车即连） |
| 画面尺寸 | **跟随窗口**自动铺满（在线改分辨率，不掉线）、固定分辨率模式、全屏时分辨率同步、退出全屏自动还原 |
| 文件共享 | 映射本机磁盘到远程（`\\tsclient\C`）、共享剪贴板传文件、从远程取回文件、内置传文件助手 |
| 音频重定向 | 每台主机可选「本机播放 / 远程播放 / 静音」 |
| 安全键 | 一键向远程发送 `Ctrl+Alt+Del`（SAS） |
| 主机管理 | 分组台账、搜索、批量导入 / 导出 CSV、复制连接、在线状态探测 |
| 局域网扫描 | IP 段并发扫描 3389 端口，批量加入台账 |
| 多画面 | 2–4 会话宫格，双击标题返回标签视图 |
| 记录 | 连接历史（时长 / 结果 / 原因码），可导出 CSV |
| 隐私 | 台账主密码、空闲自动锁定、启动锁定遮罩 |
| SSH / Linux | **内嵌 SSH 终端**（ConPTY + 系统 `ssh.exe`，彩色 / 中文 / 全屏程序 / 选中即复制 / 调字号）与**常驻 Linux 文件列表**同屏显示：默认在终端下方、可一键切到左侧，分隔条可拖动；打开即自动列目录，资源管理器拖入=上传、拖出=下载；**1.9.0 起一次登录常驻会话**，切目录不再重连；**1.9.1 起子目录跟随正确、1.10.0 起与 RDP 同排标签**，双击进入、路径显示与上传落点都跟当前目录；文件列表支持密码认证（含 Win10 自带 OpenSSH 8.1p1，在 ConPTY 中自动填密码），也可一键生成密钥并复制部署命令 |
| 界面 | 浅色 / 深色主题、可拖动侧栏宽度、纯图标工具栏、完整菜单栏 |

完整操作说明见 [`UserGuide.txt`](UserGuide.txt)。

## 系统要求

| | 要求 |
| --- | --- |
| 操作系统 | Windows 7 SP1 / Windows 10 / Windows 11（需启用「远程桌面客户端」可选功能） |
| 运行时 | .NET Framework 4.x（Windows 10/11 自带，无需安装） |
| 编译环境 | 无需 Visual Studio、.NET SDK、NuGet |
| 被控端（RDP） | Windows + 系统远程桌面服务，**无需安装 RemoteHub 或任何 Agent** |
| SSH 功能（本机） | Windows 10 1809 / Windows 11 自带的 OpenSSH 客户端（`sftp.exe` / `ssh.exe`）；内嵌终端还需 ConPTY（同版本系统自带）。Windows 7 需另行安装微软官方 OpenSSH 客户端，且无 ConPTY，终端不可用 |
| 被控端（SSH） | Linux + 系统 `sshd`，**无需安装任何 Agent**。终端与文件列表都可直接用密码登录（含 Win10 自带 OpenSSH 8.1p1）；也可填私钥或走 ssh-agent 免密 |

## 快速开始

### 方式一：直接下载成品

在仓库的 [Releases](https://github.com/pishipeng123/RemoteHub-Windows/releases) 页面下载，或直接用上方的直链。

| 包 | 说明 |
| --- | --- |
| `RemoteHub-1.4.2-Setup.exe` | 安装版：开始菜单、桌面快捷方式、可选开机自启、「应用和功能」中可卸载 |
| `RemoteHub-1.4.2-Portable.zip` | 绿色版：解压即用，不写注册表、不装服务，整个目录可拷到 U 盘 |

### 方式二：从源码编译（不需要 Visual Studio）

仓库自带 `build.bat`，直接调用 Windows 自带的 .NET Framework 编译器：

```bat
git clone https://github.com/pishipeng123/RemoteHub-Windows.git
cd RemoteHub-Windows
build.bat anycpu
```

产物是根目录下的 `RemoteHub.exe`（双击即可运行）。

`build.bat` 参数：

| 参数 | 作用 |
| --- | --- |
| `build.bat` | 构建 AnyCPU（64 位 Windows 上推荐） |
| `build.bat x86` | 构建 32 位（本机缺少 64 位 RDP 控件时使用） |
| `build.bat anycpu silent` | 不暂停等待，用于自动化构建 |

打包安装版与绿色版（**需要预先安装 Inno Setup 6/7**）：

```bat
build-release.bat
```

产物输出到 `dist/`：安装包 `RemoteHub-1.11.0-Setup.exe` 与绿色版 `RemoteHub-1.11.0-Portable.zip`。

### 方式三：用 Visual Studio 打开

仓库附带 `RemoteHub.csproj`（.NET Framework 4.8），可直接用 Visual Studio 2019/2022 打开。
若本机没有 .NET Framework 4.8 目标包，Visual Studio 会提示安装。

> 官方验证过的构建路径是 `build.bat`——它不依赖任何第三方工具。`.csproj` 是为了方便 IDE 浏览和调试而提供的等价工程文件。

## 使用

1. 双击 `RemoteHub.exe`；
2. 点工具栏「新建连接」填写主机，或用「批量导入」粘贴 CSV 建立台账；
3. 双击左侧主机即可连接，每个连接占一个标签页；
4. 菜单「帮助 → 环境自检」可查看本机 RDP 控件版本、密码注入、动态分辨率、文件重定向、音频重定向与安全键是否可用。

### 常用快捷键

| 快捷键 | 作用 | 快捷键 | 作用 |
| --- | --- | --- | --- |
| `Ctrl+N` | 新建连接 | `Ctrl+T` | 文件共享 |
| `Ctrl+F` | 搜索主机 | `Ctrl+Q` | 聚焦快速连接栏 |
| `Ctrl+W` | 关闭标签 | `Ctrl+Shift+S` | 会话截图 |
| `F5` | 刷新列表 | `Ctrl+Shift+G` | 多画面宫格 |
| `F11` | 全屏切换 | `Ctrl+Shift+L` | 锁定台账 |

> 会话建立后键盘输入会优先发给远端，此时请用工具栏或右键菜单操作。
> 远程机需要 `Ctrl+Alt+Del` 时用工具栏「安全键」，或在远程窗口内按 `Ctrl+Alt+End`。

## 数据存放位置

| 模式 | 主机台账 | 连接历史 | 截图 |
| --- | --- | --- | --- |
| 安装版 | `%APPDATA%\RemoteHub\connections.xml` | 同目录 `history.xml` | 同目录 `Screenshots\` |
| 绿色版 | 程序目录下 `Data\connections.xml` | 同目录 `Data\history.xml` | 同目录 `Data\Screenshots\` |

绿色版靠程序目录下的 `portable.flag` 切换模式；删除该文件即回到安装版的配置路径。

## 安全模型

- **密码落盘前用 DPAPI 加密**（`ProtectedData`，作用域为当前 Windows 账户）。明文只在内存中，换用户或换机器后已保存的密码无法解密，需要重新输入。
- **连接历史不记录密码**，只记录主机、账号、时间、时长与断开原因。
- **台账主密码**只保存加盐 SHA-256 摘要。它是**界面锁**，用来防止别人打开本程序查看台账与已保存密码，**不替代** DPAPI 对密码本身的加密。
- 磁盘映射会把本机磁盘暴露给远程会话，连接不可信主机时建议在「高级设置」中关掉「映射本机磁盘到远程」。
- 卸载安装版默认**保留**台账与历史；需要彻底清理请手动删除 `%APPDATA%\RemoteHub`。绿色版直接删除整个文件夹即可，不留注册表项。

更多细节见 [`SECURITY.md`](SECURITY.md)。

## 已知限制

| 现象 | 原因 |
| --- | --- |
| 同一台 Windows 主机连第二次显示「未连接」 | Windows 本身只允许一个交互式会话，第二次连接会被系统拒绝。宫格里显示的是真实的连接结果。 |
| 远程听不到声音 | 被控端组策略禁止了音频重定向。用「帮助 → 环境自检」确认 `AudioRedirectionMode` 是否可写。 |
| 远程里看不到本机磁盘 | 检查被控端组策略「不允许驱动器重定向」是否被启用，并确认已重连会话。 |
| 剪贴板传文件失败 | 远程机 `rdpclip.exe` 未运行，或系统太老（Win2003/XP）不支持文件级剪贴板传输，改用磁盘映射。 |
| 老系统不支持在线改分辨率 | Windows 7 以前的被控端会自动退回等比缩放显示，不会断线。 |
| SSH 文件列表提示「认证失败」 | 先确认台账里的用户名与密码；也可在旁边的终端里用同一账号登录一次，验证账号是否被锁定、服务端是否禁止密码认证。1.8.0 起文件列表在 ConPTY 中启动交互式 sftp 并自动填入密码，旧版 OpenSSH 8.1p1 不再需要改密钥。1.9.0 起登录一次即保持会话，后续操作不再重新认证。首次加载失败不会弹框挡住终端，状态栏给出原因后点「刷新」即可重试。 |
| Windows 7 上 SSH 终端不可用 | 系统没有内置 OpenSSH 客户端，也没有 ConPTY；需自行安装微软官方 OpenSSH，终端视图不可用，RDP 功能不受影响。 |

## 命令行

程序自带若干诊断与截图参数，便于排查问题：

```bat
RemoteHub.exe --selftest              :: 生成 selftest.log（环境自检）
RemoteHub.exe --smoke                 :: 生成 smoke.log（连接链路自检）
RemoteHub.exe --layouttest            :: 生成 layouttest.log（标题栏按钮贴边回归）
RemoteHub.exe --dialogtest            :: 生成 dialogtest.log（新建连接协议切换）
RemoteHub.exe --sshtermtest           :: 生成 sshtermtest.log（ConPTY 终端链路）
RemoteHub.exe --shot=预览.png          :: 打开界面后截图退出
RemoteHub.exe --shotopen=预览.png      :: 自动连接第一台主机后截图
RemoteHub.exe --shotdialog=预览.png    :: 截图「新建连接」对话框
RemoteHub.exe --shottransfer=预览.png  :: 截图「文件共享」对话框
RemoteHub.exe --shothistory=预览.png   :: 截图「连接历史」窗口
RemoteHub.exe --shotscan=预览.png     :: 截图「局域网扫描」对话框
RemoteHub.exe --shotgrid=预览.png      :: 截图多画面宫格
RemoteHub.exe --shotlock=预览.png      :: 截图主密码锁定遮罩
RemoteHub.exe --shotssh=预览.png       :: 截图独立 SSH 文件管理器（配合 RH_SSH_* 环境变量）
RemoteHub.exe --shotsshterm=预览.png   :: 截图 SSH 工作台（文件列表在左）
RemoteHub.exe --shotsshfiles=预览.png  :: 截图 SSH 工作台（文件列表在下）
RemoteHub.exe --sshtest                :: SFTP 端到端自检，写 sshtest.log
                                      :: 默认走常驻会话，含「连续列目录」耗时验证
RemoteHub.exe --sshuitest               :: SSH 文件列表 UI 自检，写 sshuitest.log
                                      :: 真实连服务器并模拟双击进子目录
RemoteHub.exe --unifiedtest             :: SSH 与 RDP 同窗口标签自检，写 unifiedtest.log
                                      :: 校验标签内终端/文件列表、自动登录、同排并存
:: 设 RH_SSH_NOSESSION=1 可对比原一次性路径（每次重新连接）
:: 设 RH_SSH_LIVE_FILES=1 可让两个 SSH 截图从真实 SFTP 服务器取文件列表
```

`--sshtest` 用环境变量指向任意 SSH 服务器，依次验证列目录、上传、远程可见、
下载内容比对、逐级进入子目录与清理，退出码非 0 表示有失败项：

```bat
set RH_SSH_HOST=192.168.1.20
set RH_SSH_PORT=22
set RH_SSH_USER=ops
set RH_SSH_PASSWORD=your-password    :: 或改用 RH_SSH_KEY=私钥路径
RemoteHub.exe --sshtest
type sshtest.log
```

`--sshuitest` 驱动真实的文件栏控件：连上服务器后模拟双击进入两级子目录，
校验地址栏路径是否跟随、每一行条目的完整路径是否都在当前目录下、以及最终
的上传目标目录（见 `sshuitest.log`）。

## 目录结构

```
RemoteHub-Windows/
├── MainForm.cs            主窗体、菜单 / 工具栏、台账树、会话标签、宫格、锁屏
├── RdpHost.cs              RDP ActiveX 承载、连接 / 断开、重定向、音频、安全键、分辨率
├── UiTheme.cs              主题、配色、自绘控件（按钮 / 下拉 / 标签条 / 进度条）
├── Dialogs.cs              连接、音频、安全键、历史等对话框
├── FileTransferDialog.cs   磁盘映射与剪贴板传输入口
├── LanScanDialog.cs        局域网 IP 段扫描
├── SessionGrid.cs          多画面宫格
├── NetProbe.cs             异步 ping + TCP 3389 在线探测
├── Vault.cs                主密码、锁定遮罩、空闲锁定
├── ConnectionStore.cs      主机台账（XML）、DPAPI、CSV 导入导出
├── SessionHistory.cs       连接历史
├── SshBackend.cs           SFTP 传输（常驻交互式 sftp 会话 + sftp -b 批处理回退）、列目录解析、自检
├── SshFileManager.cs       SSH 文件列表（独立双栏 / 工作台单栏紧凑两种模式）与双向拖拽
├── ConPty.cs               Windows ConPTY 封装（伪控制台 + 子进程）
├── VtTerminal.cs           内嵌终端控件：ANSI / VT 渲染与键盘输入
├── SshWorkbench.cs         SSH 工作台：终端与 Linux 文件列表同屏分栏
├── AskPass.cs              SSH_ASKPASS 辅助程序（ConPTY 不可用时的回退路径）
├── Program.cs              入口、自检 / smoke / 截图模式
├── build.bat               一键编译（免 Visual Studio）
├── build-release.bat       打包安装版与绿色版
├── RemoteHub.iss           Inno Setup 安装脚本
├── RemoteHub.csproj        Visual Studio 工程文件
└── docs/                   README 用图
```

## 版本历史

见 [`CHANGELOG.md`](CHANGELOG.md)。上方下载链接对应最新发布的 **1.10.1**（SSH / Linux 文件管理 + 内嵌 SSH 终端 + 终端与文件列表同屏 + 文件列表密码认证 + 常驻会话提速 + 子目录跟随修复 + SSH 与远程桌面合并到同一窗口标签 + **SSH 标签默认把文件列表放到终端下方**）。

## 参与贡献

欢迎提交 Issue 和 Pull Request，详见 [`CONTRIBUTING.md`](CONTRIBUTING.md)。
仓库配置了 GitHub Actions，每次推送会在 Windows 环境跑一遍编译与自检。

## 许可证

[MIT](LICENSE) © 2026 RemoteHub contributors

## 免责声明

本项目是个人开发的实用工具，与 Microsoft 无任何隶属关系。
RDP 协议、Windows 与 `mstscax.dll` 的知识产权归微软所有，本项目仅以进程内方式调用系统自带的公开控件。
请仅在获得授权的设备上使用远程桌面功能，并遵守所在组织的IT 管理规定。
