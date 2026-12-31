param(
    [string]$AgentName = "Gemini",
    [string]$Configuration = "Release",
    [switch]$ForceBuild
)

$ErrorActionPreference = "Stop"
$RepoRoot = Split-Path -Parent $MyInvocation.MyCommand.Path

$PrebuiltBinDir = Join-Path $RepoRoot "bin"
$SolutionPath = Join-Path $RepoRoot "WinPilot.sln"
$UsePrebuilt = (-not $ForceBuild) -and (Test-Path (Join-Path $PrebuiltBinDir "winpilot.exe"))

if ($UsePrebuilt) {
    Write-Host "[1/4] Detected prebuilt WinPilot binaries in $PrebuiltBinDir (skipping dotnet build)..." -ForegroundColor Cyan
    $BuildOutDir = $PrebuiltBinDir
} else {
    if (-not (Test-Path $SolutionPath)) {
        throw "Neither prebuilt bin\winpilot.exe nor WinPilot.sln was found in $RepoRoot"
    }
    Write-Host "[1/4] Building WinPilot ($Configuration)..." -ForegroundColor Cyan
    dotnet build $SolutionPath -c $Configuration
    if ($LASTEXITCODE -ne 0) { throw "dotnet build failed with exit code $LASTEXITCODE" }

    $BuildOutDir = Join-Path $RepoRoot "src\WinPilot\bin\$Configuration\net9.0-windows10.0.19041.0"
    if (-not (Test-Path (Join-Path $BuildOutDir "winpilot.exe"))) {
        throw "Build succeeded but winpilot.exe was not found in $BuildOutDir"
    }
}

$TargetPluginDir = Join-Path $env:USERPROFILE ".gemini\config\plugins\winpilot"
$TargetBinDir = Join-Path $TargetPluginDir "bin"
$InstalledExe = Join-Path $TargetBinDir "winpilot.exe"

Write-Host "[2/4] Stopping any running WinPilot HUD / MCP processes before updating binaries..." -ForegroundColor Cyan
Stop-Process -Name "WinPilot.Hud" -Force -ErrorAction SilentlyContinue
Stop-Process -Name "winpilot" -Force -ErrorAction SilentlyContinue
Start-Sleep -Milliseconds 300

Write-Host "[3/4] Installing self-contained Antigravity plugin to $TargetPluginDir..." -ForegroundColor Cyan
New-Item -ItemType Directory -Force -Path $TargetPluginDir | Out-Null
New-Item -ItemType Directory -Force -Path $TargetBinDir | Out-Null

Copy-Item -Recurse -Force "$RepoRoot\plugin\*" $TargetPluginDir
Copy-Item -Recurse -Force "$BuildOutDir\*" $TargetBinDir

# Point MCP config at the isolated plugin bin\winpilot.exe so dev rebuilds never lock!
$McpConfig = @{
    mcpServers = @{
        winpilot = @{
            command = $InstalledExe
            args = @("mcp", "--agent-name", $AgentName)
            env = @{
                WINPILOT_AGENT_NAME = $AgentName
            }
        }
    }
}
$McpConfig | ConvertTo-Json -Depth 5 | Set-Content -Encoding UTF8 (Join-Path $TargetPluginDir "mcp_config.json")

Write-Host "[4/4] Done! WinPilot plugin installed cleanly." -ForegroundColor Green
Write-Host "  Runtime Exe : $InstalledExe"
Write-Host "  Plugin Dir  : $TargetPluginDir"
Write-Host "  Try HUD     : & '$InstalledExe' hud demo --agent-name $AgentName"
