<div align="center">

# WinPilot

**專為 AI Agent 打造的 Windows 原生 Computer Use 引擎** —— 內建 **20 語系磨砂玻璃懸浮 HUD**（自動跟隨 Antigravity 顯示語言並支援即時熱切換）、柔和虹彩流光邊框、**獨立虛擬 AI 游標**、**Windows.Graphics.Capture (WGC)** GPU 畫面擷取、**UIA + Windows OCR Set-of-Mark** 混合視覺感知、**1:1 局部放大**，以及零相依性的 **MCP Server + CLI + Antigravity 外掛**。

[![CI & Release](https://github.com/KonuriMaki2004/WinPilot/actions/workflows/ci-release.yml/badge.svg)](https://github.com/KonuriMaki2004/WinPilot/actions/workflows/ci-release.yml)
[![Latest Release](https://img.shields.io/github/v/release/KonuriMaki2004/WinPilot?color=6366f1)](https://github.com/KonuriMaki2004/WinPilot/releases/latest)
[![Platform](https://img.shields.io/badge/platform-Windows%2010%20%7C%2011%20(x64)-38bdf8)](#系統需求)
[![.NET 9](https://img.shields.io/badge/.NET-9.0-8b5cf6)](https://dotnet.microsoft.com/download/dotnet/9.0)
[![License](https://img.shields.io/badge/license-MITNC--1.0-ec4899)](LICENSE)

[English](README.md) | [简体中文](README.zh-CN.md) | **繁體中文** | [日本語](README.ja.md) | [한국어](README.ko.md)

<br />

<img src="docs/media/winpilot-demo.gif" alt="WinPilot 懸浮玻璃 HUD、獨立虛擬游標與多語言即時同步展示" width="880" />

</div>

## 視覺效果預覽

<table>
  <tr>
    <td width="58%" align="center">
      <img src="docs/media/winpilot-hud-zh.png" alt="WinPilot 磨砂玻璃 HUD" /><br />
      <sub><b>磨砂玻璃懸浮 HUD 與獨立虛擬 AI 游標</b> —— 透過 <code>WDA_EXCLUDEFROMCAPTURE</code> 對 AI 截圖完全隱形</sub>
    </td>
    <td width="42%" align="center">
      <img src="docs/media/winpilot-som-snapshot.png" alt="WinPilot 實拍 WGC Set-of-Mark 標註快照" /><br />
      <sub><b>真實 WGC + UIA Set-of-Mark 快照</b> —— 邊緣座標尺與去噪後的 <code>e*</code> 控制項編號</sub>
    </td>
  </tr>
</table>

## 核心特色

- **即時磨砂玻璃 HUD（對 AI 截圖隱形 · 20 語系自動跟隨）**：頂部深色玻璃膠囊支援自訂 `--agent-name`、一鍵 **僅背景** 鎖定、**暫停/繼續** 與全域急停快捷鍵 **`Ctrl+Alt+Esc`**；內建 20 種語言並自動監聽 Antigravity 設定檔，切換語言無需重啟。
- **保護前景工作**　以 `winpilot mcp --background-window 0xHWND` 為每個 Agent [綁定一個視窗](plugin/BACKGROUND.md)。不同應用程式可並行操作已驗證的文字方塊與按鈕，同一應用程式的寫入須依序執行。應用程式仍可能自行啟用視窗。一般 `auto` 模式可使用真實鍵盤與滑鼠。
- **WGC GPU 擷取 + UIA 去噪 + 本地 OCR + 1:1 局部放大**：原生支援 DirectX / OpenGL / 3D / Unity 及遭遮擋的 Electron 視窗；內建 Qt5/Qt6 與 Electron 控制項去噪、精簡 UTF-8 摘要（節省 >70% Token）與 6 槽 `snapshotId` 多視窗位移補償快取。
- **原生 MCP 影像回傳 + 批次操作**：透過 `winpilot_batch` 單次呼叫完成多步驟流程（`點擊 -> 輸入 -> 快捷鍵 -> 等待 -> 快照`），並支援 ~70ms 純 UIA 無圖快照。

## 快速開始

### 方式一：下載預編譯 Release Zip（免安裝 .NET SDK）

1. 從 [GitHub Releases](https://github.com/KonuriMaki2004/WinPilot/releases/latest) 下載 **`WinPilot-vX.Y.Z-win-x64-self-contained.zip`**（內建 .NET 9 執行階段）或 **`WinPilot-vX.Y.Z-win-x64.zip`**（輕量版）。
2. 解壓縮後執行一鍵安裝腳本：

```powershell
.\install-plugin.ps1 -AgentName Gemini
```

3. 執行懸浮 HUD 與獨立游標展示：

```powershell
.\bin\winpilot.exe hud demo --agent-name Gemini
```

### 方式二：從原始碼建置

#### 系統需求

- Windows 10 (Build 19041+) 或 Windows 11
- [.NET 9.0 SDK](https://dotnet.microsoft.com/download/dotnet/9.0)

```powershell
dotnet build WinPilot.sln -c Release
dotnet run --project tests\WinPilot.Tests\WinPilot.Tests.csproj -c Release --no-build
.\install-plugin.ps1 -AgentName Gemini
```

### MCP Server 設定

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

## 授權條款

本專案採用 **MIT + NO CLAUDE License (MITNC-1.0)**（`LicenseRef-MITNC-1.0`）授權，完整條款請參閱 [LICENSE](LICENSE)。
