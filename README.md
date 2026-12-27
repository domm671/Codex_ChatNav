# Codex_ChatNav

Codex_ChatNav 为 Windows 版 ChatGPT 的普通对话和 Codex 对话提供两级导航。

- **从第一轮就显示导航栏。** 即使对话只有 1～3 轮，官方导航栏尚未出现，Codex_ChatNav 也会在正文左侧为每轮提问显示一条短线。悬停即可预览提问。
- **点击提问，展开该轮回答的目录。** 点击导航栏上的节点即可跳到对应提问，并在右侧查看该轮回答的小标题。点击小标题可直接跳到对应段落。

| 仅 3 轮对话时的导航栏 | 点击第 3 轮后展开的回答目录 |
| :---: | :---: |
| ![左侧三条短线分别对应三轮提问，悬停在第三条上预览提问](docs/images/timeline-light.png) | ![第 3 轮回答的目录，默认展开两级标题](docs/images/directory-light.png) |

## 下载与运行

Codex_ChatNav 是独立运行的非官方托盘程序。它通过 Windows UI Automation 读取聊天界面，无需安装 Codex 插件或修改 ChatGPT 客户端。

[**下载 Windows x64 便携版 v1.0.2（ZIP，约 73 MiB）**](https://github.com/domm671/Codex_ChatNav/releases/download/v1.0.2/Codex_ChatNav-v1.0.2-win-x64.zip) · [最新版本](https://github.com/domm671/Codex_ChatNav/releases/latest) · [SHA-256 校验文件](https://github.com/domm671/Codex_ChatNav/releases/download/v1.0.2/Codex_ChatNav-v1.0.2-win-x64.zip.sha256)

**不希望 ChatGPT 打开新窗口时，请使用[当前源码构建](#从源码运行)。** 上方 v1.0.2 便携版仍可能为普通长对话打开临时窗口。切换版本前请先从托盘退出旧版。

便携版已包含 .NET 运行时，无需安装 SDK 或单独安装 .NET。

1. 下载上面的 ZIP，右键选择“全部解压”，保留文件夹内的所有文件。如果从 Release 页面下载，请选择文件名以 `win-x64.zip` 结尾的附件。
2. 双击解压目录中的 **`ChatNav.Desktop.exe`**。程序在系统托盘运行，启动时不会弹出主窗口。
3. 切回已登录的 Windows 版 ChatGPT，打开普通对话或 Codex 对话。点击左侧导航节点即可跳转并查看该轮目录。
4. 要退出或更新，请右键单击托盘图标，选择“退出 ChatNav”。更新时将新版解压到新文件夹，再启动其中的程序。

如需校验下载，在 ZIP 所在目录打开 PowerShell，运行 `Get-FileHash .\Codex_ChatNav-v1.0.2-win-x64.zip -Algorithm SHA256`，与校验文件中的哈希值比对。

## 从源码运行

需要 Windows x64、已登录的 ChatGPT 桌面客户端和 .NET 10 SDK。首次完整构建还需要 .NET Framework SDK 工具中的 x64 `TlbImp.exe`，用于生成 UI Automation 互操作程序集。

在项目根目录打开 PowerShell，运行构建和离线测试。通过后启动桌面程序。

```powershell
.\build.ps1
.\artifacts\desktop\ChatNav.Desktop.exe
```

重新构建前，请先从系统托盘选择“退出 ChatNav”。上述脚本生成的 `artifacts\desktop` 目录依赖系统安装的 .NET 10 桌面运行时。直接使用的用户可下载上方自带运行时的便携版。

## 使用导航

切换对话时，程序会稍等片刻再扫描，以减少加载时的闪烁。点击官方导航节点后，能确定轮次时会先显示目录。出现“核对中”时可先阅读标题，提示消失后即可跳转或折叠。

- **找提问**　官方导航栏可用时沿用官方跳转。否则，正文左侧会显示短线，每条对应一轮提问。悬停可预览，点击可跳转并打开右侧的回答目录。目录完整时，右键短线可返回第一轮。
- **找标题**　点击目录中的标题跳转到原文，或选择“回答开头”。默认展开两级，可单独折叠分支，也可展开或收起本轮全部标题。
- **调整设置**　双击托盘图标暂停或恢复导航。右键可切换主题、关闭官方导航栏优先模式、查看缓存数量或清空普通对话目录。

## 历史目录与隐私

| 对话类型 | 当前源码版如何读取历史 |
| --- | --- |
| Codex | 读取本机 `CODEX_HOME`（默认 `%USERPROFILE%\.codex`）下的会话索引和匹配的 JSONL 记录。 |
| 普通 ChatGPT | 读取当前窗口已加载的轮次。正常翻阅时，程序会合并能够确认重叠的片段，跨屏拼成的完整目录可在本次运行中复用。 |

当前源码版不会为聊天打开新窗口，也不会为收集历史自动滚动正文。点击导航目标时才会按需定位。普通对话目录仅保存在进程内存中，退出即释放。清空目录不会删除原始聊天。

当前源码版最多缓存 64 份普通对话目录，缓存文本合计最多 200 万个 UTF-16 码元。达到限额会优先移除最久未使用的相关目录，再次打开时可能需要重新翻阅。连续暂停或离开聊天窗口 60 秒后会释放当前页面的控件和读取器，返回时重新扫描。

Codex_ChatNav 使用当前用户可访问的界面和本地记录。加载历史时，ChatGPT 客户端本身可能联网。悬停预览、目录和诊断输出可能含有聊天内容，分享前请检查。

## 常见问题

- **只有部分历史**　普通长对话首次打开时可能只加载了部分轮次。可逐段向前翻阅，让相邻片段保留共同的提问。滚动跨度过大、重复提问或缺少文字的附件消息都可能导致无法确认重叠，此时只显示能核实的片段。托盘的“查看普通对话目录数量”统计可复用的缓存，短对话直接读取当前窗口，不计入缓存。
- **没有悬浮短线**　先检查官方导航栏是否已经出现，以及托盘是否暂停。可取消“优先使用官方导航条”来检查 WPF 导航栏。
- **构建找不到 TlbImp.exe**　检查 .NET Framework SDK 工具是否已安装。仅验证核心逻辑时可运行 `.\build.ps1 -CoreOnly`，此模式不会生成桌面程序。

## 开发资料

[实现原理与诊断](IMPLEMENTATION.md) · [核心索引](src/ChatNav.Core/) · [Windows 适配](src/ChatNav.Windows/) · [桌面界面](src/ChatNav.Desktop/) · [测试](test/) · [实机验证记录](test/desktop-observations.txt)
