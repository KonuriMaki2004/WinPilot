<div align="center">

# WinPilot

**面向 AI Agent 的 Windows 原生 Computer Use 引擎** —— 内置 **20 语种磨砂玻璃悬浮 HUD**（自动跟随 Antigravity 显示语言并支持热切换）、柔和虹彩流光边框、**独立虚拟 AI 光标**、**Windows.Graphics.Capture (WGC)** GPU 画面捕获、**UIA + Windows OCR Set-of-Mark** 混合视觉感知、**1:1 局部放大**，以及零依赖的 **MCP Server + CLI + Antigravity 插件**。

[![CI & Release](https://github.com/KonuriMaki2004/WinPilot/actions/workflows/ci-release.yml/badge.svg)](https://github.com/KonuriMaki2004/WinPilot/actions/workflows/ci-release.yml)
[![Latest Release](https://img.shields.io/github/v/release/KonuriMaki2004/WinPilot?color=6366f1)](https://github.com/KonuriMaki2004/WinPilot/releases/latest)
[![Platform](https://img.shields.io/badge/platform-Windows%2010%20%7C%2011%20(x64)-38bdf8)](#系统要求)
[![.NET 9](https://img.shields.io/badge/.NET-9.0-8b5cf6)](https://dotnet.microsoft.com/download/dotnet/9.0)
[![License](https://img.shields.io/badge/license-MITNC--1.0-ec4899)](LICENSE)

[English](README.md) | **简体中文** | [繁體中文](README.zh-TW.md) | [日本語](README.ja.md) | [한국어](README.ko.md)

<br />

<img src="docs/media/winpilot-demo.gif" alt="WinPilot 悬浮玻璃 HUD、独立虚拟光标与多语言实时同步演示" width="880" />

</div>

## 界面与视觉效果预览

<table>
  <tr>
    <td width="58%" align="center">
      <img src="docs/media/winpilot-hud-zh.png" alt="WinPilot 磨砂玻璃 HUD（简体中文）" /><br />
      <sub><b>磨砂玻璃悬浮 HUD 与独立虚拟 AI 光标</b> —— 通过 <code>WDA_EXCLUDEFROMCAPTURE</code> 对 AI 截屏完全隐身</sub>
    </td>
    <td width="42%" align="center">
      <img src="docs/media/winpilot-som-snapshot.png" alt="WinPilot 真实 WGC Set-of-Mark 标注快照" /><br />
      <sub><b>真实 WGC + UIA Set-of-Mark 快照</b> —— 四周坐标标尺与去噪后的 <code>e*</code> 控件编号</sub>
    </td>
  </tr>
</table>

## 为什么做 WinPilot？

市面上的 Windows 桌面自动化工具往往非此即彼：要么遇到非标准控件直接摆烂，要么在 3D / Electron / 遮挡窗口下抓出黑屏，或者用缓慢的 Python 截图循环频繁抢夺你的实体鼠标。**WinPilot** 基于 **.NET 9 / WPF / Win32** 原生打造，专为 Windows 10 & 11 设计：

- **实时磨砂玻璃 HUD（对 AI 截屏完全不可见 · 20 语种自动跟随）**：
  - 屏幕顶部悬浮深色玻璃胶囊（`Gemini 正在使用你的电脑`，支持 `--agent-name` 自定义），实时播报当前动作，内置一键 **仅后台** 锁、**暂停/继续** 及全局急停快捷键 **`Ctrl+Alt+Esc`**。
  - 内置 **20 种显示语言**（简中、繁中、英、日、韩、西、法、德、葡、俄、意、越、泰、印尼、土、波、荷、乌、阿含 RTL、印地），默认**自动跟随 Antigravity 的语言设置**，并实时监听配置文件变更，切换语言无需重启。
  - 屏幕边缘环绕柔和慢速流动的蓝紫粉虹彩流光边框，搭配目标高亮框、星尘轨迹与点击波纹。
  - 通过 Win32 `SetWindowDisplayAffinity(WDA_EXCLUDEFROMCAPTURE)` 让悬浮提示**仅对人类肉眼可见，AI 看到的画面始终 100% 纯净无遮挡**。
- **双光标独立输入引擎（零鼠标劫持优先）**：
  - 在覆盖层绘制专属的**独立虚拟 AI 光标**，视觉上与你的实体鼠标完全解耦。
  - **第一层（纯后台独立操作）**：优先使用 UI Automation 语义模式（`Invoke`、`Toggle`、`Select`、`Expand`、`Value`、`Scroll`）与子窗口 `HWND` 直发 `PostMessage`（`WM_LBUTTONDOWN`、`WM_MOUSEWHEEL`、`WM_CHAR`），**完全不移动你的实体鼠标、不抢焦点**。
  - **第二层（原子级微接管）**：仅当 Chromium / Electron / Qt / DirectX 等自绘控件忽略后台消息（且未开启 `仅后台` 锁）时，自动记录实体鼠标位置，在 50ms 内完成硬件 `SendInput`（绕开中英文输入法干扰的 `KEYEVENTF_UNICODE` / 保留原剪贴板粘贴）并立刻归位鼠标。
- **混合视觉感知（WGC GPU 捕获 + Qt6/Electron 去噪 + 本地 OCR + 1:1 局部放大）**：
  - 面对 OpenGL / DirectX / 3D / Unity 或被遮挡的窗口时，自动升级到原生 **`Windows.Graphics.Capture` (WGC)**（Windows 11 下自动隐藏黄色捕获框）。
  - `CacheRequest` 加速的 UIA 遍历（`e1`、`e2`...），专门针对 Qt5/Qt6 与 Electron 做了布局容器去噪；当可交互控件稀少时自动启用系统离线 `Windows.Media.Ocr` 兜底（`o1`、`o2`...）。
  - 原生 UTF-8 精简控件摘要（密集表单 Token 载荷缩减 >70%）、Set-of-Mark 标注、边缘坐标标尺，以及 **1:1 局部裁剪放大**（`cropX/Y/Width/Height`）。
  - **6 槽 `snapshotId` 多窗口缓存环**：自动补偿窗口拖拽位移，并在窗口被缩放时安全提示重拍。
- **原生 MCP 图像 + 多 Agent Broker 协调器 + Batch 焦点租约 + 脱敏审计（v0.3.0）**：
  - 截图直接以原生 MCP `image` 块返回，内置单所有者 WGC **`CaptureSessionPool`**（热命中 ~3ms，并支持 `freshness: "after_action"` 确保动作后新鲜帧），亦支持纯 UIA 无图快照（`includeScreenshot: false`）。
  - 常驻 **`WinPilot.Broker.v2`** 长连接多 Agent 协调器：内核校验客户端 PID、单调 `LeaseEpoch` 桌面互斥租约（硬上限 3000ms）、管道断连/进程退出四重孤儿回收、独立线程低级输入归属监视器（`WH_KEYBOARD_LL`/`WH_MOUSE_LL` + `dwExtraInfo` 标记，主人动键鼠瞬间 `user_interrupted` 让位不回拉）、`gemini` / `dragon` 双主题虚拟光标、`focusPolicy` 批处理焦点租约、分阶段 `ValuePattern` 自愈与 `Shift+Enter` 防误发多行保护，以及严格白名单脱敏 JSONL 审计日志（`%LOCALAPPDATA%\WinPilot\audit.jsonl`）。

## 快速开始

### 方式一：直接下载预编译 Release Zip（无需安装 .NET SDK）

1. 前往 [GitHub Releases](https://github.com/KonuriMaki2004/WinPilot/releases/latest) 下载：
   - **`WinPilot-vX.Y.Z-win-x64-self-contained.zip`**：独立绿色版，已内置 .NET 9 运行时，解压即用；
   - **`WinPilot-vX.Y.Z-win-x64.zip`**：轻量版（需本机已安装 [.NET 9 Desktop Runtime](https://dotnet.microsoft.com/download/dotnet/9.0)）。
2. 解压后运行一键安装脚本，自动部署为 Antigravity 插件：

```powershell
.\install-plugin.ps1 -AgentName Gemini
```

3. 体验悬浮玻璃 HUD 与独立虚拟光标演示：

```powershell
.\bin\winpilot.exe hud demo --agent-name Gemini
```

### 方式二：从源码编译

#### 系统要求

- Windows 10 (Build 19041+) 或 Windows 11
- [.NET 9.0 SDK](https://dotnet.microsoft.com/download/dotnet/9.0)

```powershell
# 编译 Release 并运行自动化测试套件
dotnet build WinPilot.sln -c Release
dotnet run --project tests\WinPilot.Tests\WinPilot.Tests.csproj -c Release --no-build

# 一键编译并安装为 Antigravity 插件
.\install-plugin.ps1 -AgentName Gemini
```

演示或执行过程中随时可按 **`Ctrl+Alt+Esc`**（或点击顶部胶囊上的 **停止** 按钮）立即急停。也可通过 `--lang en`、`--lang ja`、`--lang zh-CN` 临时切换显示语言，或使用 `--lang auto` 恢复自动跟随 Antigravity 设置。

### CLI 常用命令

```powershell
# 列出所有可见窗口、弹窗及显示器（含 WGC 支持状态与 DPI）
winpilot windows

# 截取带 Set-of-Mark 标注与坐标尺的窗口快照（UIA + 自动 OCR + WGC 回退）
winpilot snapshot --window Notepad --out snap.jpg

# 极速纯 UIA 读取（不截屏，~70ms）
winpilot snapshot --window Notepad --no-screenshot

# 按编号或图像坐标点击（自动处理多屏 DPI 与窗口位移补偿）
winpilot click --ref e4
winpilot click --x 320 --y 180 --button right

# 无视中英文输入法状态安全输入文字
winpilot type --text "你好 WinPilot！" --enter

# 单次调用串行执行多步批量操作
winpilot batch --window Notepad --json '[{"action":"click","refId":"e3"},{"action":"type","text":"你好 WinPilot！","pressEnter":true},{"action":"wait"}]'
```

### MCP Server 配置（Antigravity / Codex / Cursor 等任意 MCP 客户端）

```json
{
  "mcpServers": {
    "winpilot": {
      "command": "C:\\path\\to\\winpilot.exe",
      "args": ["mcp", "--agent-name", "Gemini"]
    }
  }
}
```

## 项目结构

```text
WinPilot/
├── src/
│   ├── WinPilot.Core/   # Win32 P/Invoke、Per-Monitor V2 DPI、WGC GPU 捕获、PrintWindow、
│   │                    # UIA CacheRequest 与 Qt6/Electron 去噪、WinRT OCR、Set-of-Mark 标注、
│   │                    # 双光标输入引擎、Antigravity 多语言解析器、Named Pipe IPC
│   ├── WinPilot.Hud/    # 单实例 WPF 磨砂玻璃 HUD + 虹彩流光边框 + 专属星翼虚拟光标
│   │                    # (WDA_EXCLUDEFROMCAPTURE + 全局 Ctrl+Alt+Esc + 配置热监听)
│   └── WinPilot/        # 统一 CLI + 零依赖 JSON-RPC 2.0 stdio MCP Server（11 个工具）
├── tests/
│   └── WinPilot.Tests/  # 自动化测试套件（WGC、Qt6 去噪、快照缓存、20 语种解析全覆盖）
├── plugin/              # 开箱即用的 Antigravity 插件目录（plugin.json、SKILL.md、规则等）
├── docs/media/          # 主页演示 GIF 与高清截图
├── .github/workflows/   # GitHub Actions 自动编译测试与 Release Zip 打包发布
└── install-plugin.ps1   # 源码编译 / 预编译包双模式一键安装脚本
```

## 开源协议

本项目采用 **MIT + NO CLAUDE License (MITNC-1.0)**（`LicenseRef-MITNC-1.0`）协议开源，完整条款请查看 [LICENSE](LICENSE)。
