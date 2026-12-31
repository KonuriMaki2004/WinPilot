<div align="center">

# WinPilot

**AI エージェント向け Windows ネイティブ Computer Use エンジン** —— **20 言語対応すりガラス HUD**（Antigravity の表示言語に自動追従＆リアルタイム切替）、穏やかに流れるオーラ枠、**独立仮想 AI カーソル**、**Windows.Graphics.Capture (WGC)** GPU キャプチャ、**UIA + Windows OCR Set-of-Mark** 視覚認識、**1:1 部分ズーム**、ゼロ依存の **MCP Server + CLI + Antigravity プラグイン** を統合。

[![CI & Release](https://github.com/KonuriMaki2004/WinPilot/actions/workflows/ci-release.yml/badge.svg)](https://github.com/KonuriMaki2004/WinPilot/actions/workflows/ci-release.yml)
[![Latest Release](https://img.shields.io/github/v/release/KonuriMaki2004/WinPilot?color=6366f1)](https://github.com/KonuriMaki2004/WinPilot/releases/latest)
[![Platform](https://img.shields.io/badge/platform-Windows%2010%20%7C%2011%20(x64)-38bdf8)](#動作要件)
[![.NET 9](https://img.shields.io/badge/.NET-9.0-8b5cf6)](https://dotnet.microsoft.com/download/dotnet/9.0)
[![License](https://img.shields.io/badge/license-MITNC--1.0-ec4899)](LICENSE)

[English](README.md) | [简体中文](README.zh-CN.md) | [繁體中文](README.zh-TW.md) | **日本語** | [한국어](README.ko.md)

<br />

<img src="docs/media/winpilot-demo.gif" alt="WinPilot ガラス HUD・仮想カーソル・多言語自動追従デモ" width="880" />

</div>

## プレビュー

<table>
  <tr>
    <td width="58%" align="center">
      <img src="docs/media/winpilot-hud-en.png" alt="WinPilot すりガラス HUD と独立仮想カーソル" /><br />
      <sub><b>すりガラス HUD & 独立仮想 AI カーソル</b> —— <code>WDA_EXCLUDEFROMCAPTURE</code> により AI スクリーンショットには一切映り込みません</sub>
    </td>
    <td width="42%" align="center">
      <img src="docs/media/winpilot-som-snapshot.png" alt="WinPilot WGC Set-of-Mark スナップショット" /><br />
      <sub><b>WGC + UIA Set-of-Mark スナップショット</b> —— 座標ルーラーとノイズ除去済み <code>e*</code> 要素ラベル</sub>
    </td>
  </tr>
</table>

## 主な特徴

- **すりガラス HUD（AI 画面取得から完全除外・20 言語自動同期）**：画面上部のフロートカプセルに操作状況をリアルタイム表示。**背景のみ** ロック、**一時停止**、グローバル緊急停止 **`Ctrl+Alt+Esc`** を装備。Antigravity の表示言語設定を監視し、再起動なしで即座に言語を切り替えます。
- **デュアルカーソル独立入力エンジン**：第 1 層では UI Automation（`Invoke` / `Toggle` / `Value` / `Scroll`）と子 `HWND` への `PostMessage` により**実マウスを一切動かさず・フォーカスも奪わずに操作**。第 2 層では Electron / Qt / DirectX 等の独自描画 UI に対し 50ms 未満の原子的入力（IME 非依存 Unicode 入力）を行い、即座に実カーソルを元の位置へ戻します。
- **WGC GPU キャプチャ + UIA ノイズ除去 + オフライン OCR + 1:1 ズーム**：OpenGL / DirectX / 3D / Unity や背面に隠れたウィンドウもネイティブ WGC で鮮明に取得。Qt5/Qt6・Electron 向けノイズ除去、トークン圧縮（>70% 削減）、6 スロットの `snapshotId` マルチウィンドウ移動補正キャッシュを搭載。
- **MCP ネイティブ画像出力 & バッチ実行**：`winpilot_batch` で複数操作（クリック → 入力 → ショートカット → 待機 → スナップショット）を 1 回のツール呼び出しで完結できます。

## クイックスタート

### 方法 A：ビルド済み Release Zip をダウンロード（.NET SDK 不要）

1. [GitHub Releases](https://github.com/KonuriMaki2004/WinPilot/releases/latest) から **`WinPilot-vX.Y.Z-win-x64-self-contained.zip`**（.NET 9 ランタイム同梱）または **`WinPilot-vX.Y.Z-win-x64.zip`**（軽量版）をダウンロードします。
2. 展開後、ワンコマンドで Antigravity プラグインをインストールします：

```powershell
.\install-plugin.ps1 -AgentName Gemini
```

3. HUD と仮想カーソルのデモを確認：

```powershell
.\bin\winpilot.exe hud demo --agent-name Gemini
```

### 方法 B：ソースからビルド

#### 動作要件

- Windows 10 (Build 19041+) または Windows 11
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

## ライセンス

本プロジェクトは **MIT + NO CLAUDE License (MITNC-1.0)**（`LicenseRef-MITNC-1.0`）の下で公開されています。詳細は [LICENSE](LICENSE) をご覧ください。
