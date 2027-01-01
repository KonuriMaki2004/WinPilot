<div align="center">

# WinPilot

**AI 에이전트를 위한 Windows 네이티브 Computer Use 엔진** — **20개 언어 반투명 글래스 HUD**(Antigravity 표시 언어 자동 연동 및 실시간 전환), 부드러운 오로라 테두리, **독립 가상 AI 커서**, **Windows.Graphics.Capture (WGC)** GPU 캡처, **UIA + Windows OCR Set-of-Mark** 하이브리드 인식, **1:1 영역 확대**, 그리고 무의존성 **MCP Server + CLI + Antigravity 플러그인**을 제공합니다.

[![CI & Release](https://github.com/KonuriMaki2004/WinPilot/actions/workflows/ci-release.yml/badge.svg)](https://github.com/KonuriMaki2004/WinPilot/actions/workflows/ci-release.yml)
[![Latest Release](https://img.shields.io/github/v/release/KonuriMaki2004/WinPilot?color=6366f1)](https://github.com/KonuriMaki2004/WinPilot/releases/latest)
[![Platform](https://img.shields.io/badge/platform-Windows%2010%20%7C%2011%20(x64)-38bdf8)](#요구-사항)
[![.NET 9](https://img.shields.io/badge/.NET-9.0-8b5cf6)](https://dotnet.microsoft.com/download/dotnet/9.0)
[![License](https://img.shields.io/badge/license-MITNC--1.0-ec4899)](LICENSE)

[English](README.md) | [简体中文](README.zh-CN.md) | [繁體中文](README.zh-TW.md) | [日本語](README.ja.md) | **한국어**

<br />

<img src="docs/media/winpilot-demo.gif" alt="WinPilot 글래스 HUD, 독립 가상 AI 커서 및 다국어 실시간 동기화 데모" width="880" />

</div>

## 미리보기

<table>
  <tr>
    <td width="58%" align="center">
      <img src="docs/media/winpilot-hud-en.png" alt="WinPilot 반투명 글래스 HUD 및 독립 가상 AI 커서" /><br />
      <sub><b>반투명 글래스 HUD & 독립 가상 AI 커서</b> — <code>WDA_EXCLUDEFROMCAPTURE</code>로 AI 스크린샷에는 보이지 않습니다</sub>
    </td>
    <td width="42%" align="center">
      <img src="docs/media/winpilot-som-snapshot.png" alt="WinPilot WGC Set-of-Mark 스냅샷" /><br />
      <sub><b>실제 WGC + UIA Set-of-Mark 스냅샷</b> — 좌표 눈금자와 노이즈 제거된 <code>e*</code> 컨트롤 배지</sub>
    </td>
  </tr>
</table>

## 주요 기능

- **실시간 글래스 HUD (AI 캡처 제외 · 20개 언어 자동 동기화)**: 상단 플로팅 캡슐에서 실시간 동작 표시, **백그라운드 전용** 잠금, **일시 중지**, 전역 긴급 중지 단축키 **`Ctrl+Alt+Esc`** 를 지원합니다. Antigravity 설정 파일을 실시간 감시하여 재시작 없이 언어를 자동 전환합니다.
- **포그라운드 작업 보호**　`winpilot mcp --background-window 0xHWND`로 에이전트마다 [대상 창을 지정합니다](plugin/BACKGROUND.md). 서로 다른 앱에서 검증된 텍스트 상자와 버튼을 동시에 조작할 수 있습니다. 같은 앱에는 순서대로 씁니다. 앱이 스스로 포커스를 가져갈 수 있으며 일반 `auto` 모드에서는 실제 마우스와 키보드 입력도 사용할 수 있습니다.
- **WGC GPU 캡처 + UIA 노이즈 제거 + 오프라인 OCR + 1:1 확대**: OpenGL/DirectX/3D/Unity 및 가려진 창도 네이티브 WGC로 선명하게 캡처하며, Qt5/Qt6·Electron 노이즈 필터링, 토큰 절감(>70%), 6슬롯 `snapshotId` 멀티 윈도우 이동 보정 캐시를 제공합니다.
- **네이티브 MCP 이미지 & 배치 실행**: `winpilot_batch`로 여러 UI 단계(클릭 → 입력 → 단축키 → 대기 → 스냅샷)를 단일 도구 호출로 처리합니다.

## 빠른 시작

### 방법 A: 사전 빌드된 Release Zip 다운로드 (.NET SDK 불필요)

1. [GitHub Releases](https://github.com/KonuriMaki2004/WinPilot/releases/latest)에서 **`WinPilot-vX.Y.Z-win-x64-self-contained.zip`**(.NET 9 런타임 포함) 또는 **`WinPilot-vX.Y.Z-win-x64.zip`**(경량 버전)을 다운로드합니다.
2. 압축 해제 후 원클릭 설치 스크립트를 실행합니다:

```powershell
.\install-plugin.ps1 -AgentName Gemini
```

3. 플로팅 HUD 및 가상 커서 데모 실행:

```powershell
.\bin\winpilot.exe hud demo --agent-name Gemini
```

### 방법 B: 소스에서 빌드

#### 요구 사항

- Windows 10 (Build 19041+) 또는 Windows 11
- [.NET 9.0 SDK](https://dotnet.microsoft.com/download/dotnet/9.0)

```powershell
dotnet build WinPilot.sln -c Release
dotnet run --project tests\WinPilot.Tests\WinPilot.Tests.csproj -c Release --no-build
.\install-plugin.ps1 -AgentName Gemini
```

### MCP Server 설정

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

## 라이선스

본 프로젝트는 **MIT + NO CLAUDE License (MITNC-1.0)** (`LicenseRef-MITNC-1.0`) 하에 배포됩니다. 자세한 내용은 [LICENSE](LICENSE)를 참조하세요.
