#requires -Version 7.2
# Run only on an idle interactive test desktop. No installed HUD or user
# clipboard content is a fault target. Never run the live matrix in CI.
[CmdletBinding()]
param(
    [switch]$Live,
    [ValidateSet('Mixed','Wpf','Cross','WinForms','Native','Patterns','Faults','HudFaults','Ordinary','Cold','Motion','MotionImage','Ime')]
    [string[]]$Cases = @('Mixed','Wpf','Cross','WinForms','Native','Patterns','Faults','HudFaults','Ordinary','Cold'),
    [ValidateRange(1, 200)][int]$Rounds = 100,
    [string]$EvidencePath
)

$ErrorActionPreference = 'Stop'
if (-not $Live) { throw 'Opt in with -Live on an idle Windows test desktop.' }
if (-not $IsWindows -or -not [Environment]::Is64BitProcess) { throw 'Use x64 PowerShell on Windows.' }
if (($Cases | Sort-Object -Unique).Count -ne $Cases.Count) { throw 'Use each case at most once.' }
$repo = (Resolve-Path (Join-Path $PSScriptRoot '../..')).Path
$nonce = [Guid]::NewGuid().ToString('N').Substring(0, 12)
$stage = Join-Path ([IO.Path]::GetTempPath()) "WinPilot-Test-$nonce"
if ([string]::IsNullOrWhiteSpace($EvidencePath)) { $EvidencePath = Join-Path $stage 'evidence' }
$out = [IO.Path]::GetFullPath($EvidencePath)
if (Test-Path -LiteralPath $out) { throw 'Choose a new evidence directory.' }
$pipe = "WinPilot.Hud.v1.Tests$nonce"
$tfm = 'net9.0-windows10.0.19041.0'
$test = Join-Path $PSScriptRoot "bin/Release/$tfm/WinPilot.BackgroundTests.exe"
$client = Join-Path $stage "src/WinPilot/bin/Release/$tfm/winpilot.exe"
$sidecar = Join-Path (Split-Path -Parent $client) 'WinPilot.Hud.exe'
$audit = Join-Path $stage 'audit.jsonl'

function Assert-DesktopAvailable {
    $existing = @(Get-Process -Name WinPilot.Hud -ErrorAction SilentlyContinue |
        Where-Object { $_.SessionId -eq [Diagnostics.Process]::GetCurrentProcess().SessionId -and $_.Path -ne $sidecar })
    if ($existing.Count -eq 0) { return }
    $stream = [IO.Pipes.NamedPipeClientStream]::new('.', 'WinPilot.Hud.v1', [IO.Pipes.PipeDirection]::InOut,
        [IO.Pipes.PipeOptions]::Asynchronous)
    try {
        $stream.Connect(1000)
        $writer = [IO.StreamWriter]::new($stream, [Text.UTF8Encoding]::new($false))
        $reader = [IO.StreamReader]::new($stream)
        $writer.WriteLine('{"type":"get_status"}')
        $writer.Flush()
        $status = $reader.ReadLineAsync().WaitAsync([TimeSpan]::FromSeconds(2)).GetAwaiter().GetResult() | ConvertFrom-Json
        if (-not $status.ok -or $status.userPaused -or $status.userStopped -or $status.paused -or $status.stopped) {
            throw 'Desktop controls are paused, stopped or unavailable.'
        }
    } finally { $stream.Dispose() }
}

function New-IsolatedSource {
    $overrides = @{
        'WinPilot.Core/Broker/BrokerModels.cs' = @{
            '"WinPilot.Broker.v2"' = '"WinPilot.Broker.v2.Tests' + $nonce + '"'
        }
        'WinPilot.Core/Ipc/HudIpc.cs' = @{
            '"WinPilot.Hud.v1"' = '"' + $pipe + '"'
            'Global\WinPilot.Hud.SingleInstance.v1' = 'Local\WinPilot.Hud.Tests' + $nonce
        }
        'WinPilot.Core/Automation/AuditLogger.cs' = @{
            'return Path.Combine(localAppData, "WinPilot", "audit.jsonl");' = 'return @"' + $audit.Replace('"','""') + '";'
        }
    }
    $source = Join-Path $repo 'src'
    $files = Get-ChildItem -LiteralPath $source -Recurse -File | Where-Object { $_.FullName -notmatch '[\\/](bin|obj)[\\/]' }
    $updated = 0
    Copy-Item -LiteralPath (Join-Path $repo 'Directory.Build.props') -Destination $stage
    foreach ($file in $files) {
        $part = [IO.Path]::GetRelativePath($source, $file.FullName).Replace('\','/')
        $dest = Join-Path $stage "src/$part"
        [void][IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($dest))
        if (-not $overrides.ContainsKey($part)) {
            Copy-Item -LiteralPath $file.FullName -Destination $dest
            continue
        }
        $original = [IO.File]::ReadAllText($file.FullName)
        $body = $original
        foreach ($entry in $overrides[$part].GetEnumerator()) {
            if ([regex]::Matches($body, [regex]::Escape($entry.Key)).Count -ne 1) {
                throw "Test isolation failed for $part"
            }
            $body = $body.Replace($entry.Key, $entry.Value)
            $updated++
        }
        [IO.File]::WriteAllText($dest, $body)
        $roundTrip = [IO.File]::ReadAllText($dest)
        foreach ($entry in $overrides[$part].GetEnumerator()) { $roundTrip = $roundTrip.Replace($entry.Value, $entry.Key) }
        if ($roundTrip -cne $original) { throw "Unexpected change to $part" }
    }
    if ($updated -ne 4) { throw 'The test pipes, mutex and audit path must all be isolated.' }
    return $files.Count
}

function Get-TestHud {
    Get-Process -Name WinPilot.Hud -ErrorAction SilentlyContinue | Where-Object { $_.Path -eq $sidecar }
}

function Invoke-LiveCase([string]$CaseName) {
    Assert-DesktopAvailable
    if (Get-TestHud) { throw 'Previous test HUD still present.' }
    $folder = Join-Path $out $CaseName
    [void][IO.Directory]::CreateDirectory($folder)
    $hud = $null
    $exitCode = 1
    Write-Host "Testing $CaseName"
    try {
        if ($CaseName -ne 'Cold') {
            $hud = Start-Process -FilePath $sidecar -WindowStyle Hidden -PassThru -WorkingDirectory (Split-Path -Parent $sidecar) -ArgumentList @('--agent-name','WinPilot-Lab')
            $ready = $false
            for ($i = 0; $i -lt 50; $i++) {
                if ($hud.HasExited) { throw 'Isolated HUD exited.' }
                Start-Sleep -Milliseconds 100
                if (Test-Path -LiteralPath "\\.\pipe\$pipe") { $ready = $true; break }
            }
            if (-not $ready) { throw 'Isolated HUD pipe unavailable.' }
            $state = & $client hud status | ConvertFrom-Json
            if (-not $state.ok -or -not $state.supportsBackgroundProtection -or $state.paused -or $state.stopped) {
                throw 'Isolated HUD is unavailable or refuses operations.'
            }
        }
        $common = @('--protected','--editor','--rounds',"$Rounds")
        # An untyped single-option result is a scalar. Splatting it can pass
        # individual characters and silently exercise the default scenario.
        [string[]]$flags = switch ($CaseName) {
            'WinForms'    { $common }
            'Native'      { $common + '--native' }
            'Wpf'         { $common + '--wpf' }
            'Cross'       { $common + '--cross' }
            'Motion'      { $common + @('--mixed','--move') }
            'MotionImage' { $common + @('--mixed','--move','--test-image') }
            'Ime'         { $common + @('--mixed','--ime-keys') }
            'Faults'      { '--faults' }
            'HudFaults'   { @('--faults','--test-hud',"$($hud.Id)",$pipe) }
            'Patterns'    { '--patterns' }
            'Ordinary'    { @('--editor','--mixed','--rounds',"$Rounds") }
            default       { $common + '--mixed' }
        }
        & $test --live $client @flags 2>&1 | Tee-Object -FilePath (Join-Path $folder 'run.log')
        $exitCode = $LASTEXITCODE
        if ($exitCode -eq 0) {
            $log = Get-Content -LiteralPath (Join-Path $folder 'run.log')
            $expected = switch ($CaseName) {
                'Patterns' { 'PASS 5 ordinary UIA pattern cases.' }
                'Faults' { 'PASS live negative cases.' }
                'HudFaults' { 'PASS A05 isolated model pause/stop and physical Broker process loss fail closed.' }
                default { 'PASS two independent MCP clients with target-side verification.' }
            }
            if (-not ($log -clike "$expected*")) { throw "Missing $CaseName assertions." }
            if ($CaseName -notin 'Patterns','Faults','HudFaults') {
                $metrics = $log | Where-Object { $_.StartsWith('{') } | ConvertFrom-Json
                $fixture = if ($CaseName -in 'WinForms','Native','Wpf','Cross') { $CaseName } else { 'Mixed' }
                if ($metrics.rounds -ne $Rounds -or $metrics.fixture -ne $fixture -or
                    $metrics.protect -ne ($CaseName -ne 'Ordinary') -or $metrics.editorChecks -lt $Rounds -or
                    ($CaseName -eq 'Cross' -and $Rounds -ge 5 -and $metrics.tripleOverlapRounds -lt 1) -or
                    ($CaseName -eq 'WinForms' -and ($metrics.deniedManagedWrites -ne (2 * $Rounds) -or
                        $metrics.managedTextChanged -ne 0 -or $metrics.nativeSetMessages -ne (2 * $Rounds))) -or
                    ($CaseName -like 'Motion*' -and $metrics.moves -lt 10) -or
                    ($CaseName -eq 'MotionImage' -and -not $metrics.imageIntact) -or
                    ($CaseName -eq 'Ime' -and (-not $metrics.liveIme -or $metrics.visibleImeChecks -ne ($Rounds + 1)))) {
                    throw "Unexpected $CaseName test coverage."
                }
            }
        }
    } finally {
        $remaining = @(Get-TestHud)
        if ($remaining.Count -gt 1) { throw 'Unexpected duplicate test HUD.' }
        if ($remaining.Count -eq 1) {
            $hud = $remaining[0]
            $state = & $client hud status | ConvertFrom-Json
            if (-not $state.ok -or -not $state.supportsBackgroundProtection -or $state.userPaused -or $state.userStopped) {
                throw 'Test controls unavailable or user pause active. Leaving them in place.'
            }
            $reply = & $client hud shutdown | ConvertFrom-Json
            if (-not $reply.ok -or -not $hud.WaitForExit(4000)) { throw 'Isolated HUD did not shut down.' }
        } elseif ($CaseName -ne 'HudFaults' -and $exitCode -eq 0) {
            throw 'No running test HUD after the scenario.'
        }
        if (Test-Path -LiteralPath $audit) {
            Move-Item -LiteralPath $audit -Destination (Join-Path $folder 'audit.jsonl')
        }
    }
    if ($exitCode -ne 0) { throw "$CaseName failed. See its log under $out" }
}

Assert-DesktopAvailable
[void][IO.Directory]::CreateDirectory($stage)
[void][IO.Directory]::CreateDirectory($out)
$oldTemp = $env:TEMP
$oldTmp = $env:TMP
try {
    $env:TEMP = $env:TMP = $stage
    $fileCount = New-IsolatedSource
    $buildFlags = @('-c','Release','--nologo','-p:NuGetAudit=false','-v:q')
    & dotnet build (Join-Path $PSScriptRoot 'WinPilot.BackgroundTests.csproj') @buildFlags
    if ($LASTEXITCODE) { throw 'Harness build failed.' }
    & dotnet build (Join-Path $stage 'src/WinPilot/WinPilot.csproj') @buildFlags
    if ($LASTEXITCODE) { throw 'Isolated candidate build failed.' }
    $meta = [ordered]@{
        startedUtc = [DateTime]::UtcNow.ToString('o')
        sourceFiles = $fileCount
        isolated = @('v1 pipe','v2 pipe','HUD mutex','audit path')
        version = (Get-Item -LiteralPath $client).VersionInfo.ProductVersion
        rounds = $Rounds
        cases = $Cases
    }
    if (Test-Path -LiteralPath (Join-Path $repo '.git')) {
        $meta.commit = git -C $repo rev-parse HEAD
        $meta.clean = -not [bool](git -C $repo status --porcelain)
    }
    $meta | ConvertTo-Json | Set-Content -Encoding utf8 -LiteralPath (Join-Path $out 'source.json')
    foreach ($item in $Cases) { Invoke-LiveCase $item }
    Write-Host "Evidence saved to $out"
} finally {
    $env:TEMP = $oldTemp
    $env:TMP = $oldTmp
}
