# Live background acceptance on Windows

The regular solution build compiles this project. It runs no live scenarios. Use an idle, unlocked, interactive Windows x64 test desktop with the .NET 9 SDK and PowerShell 7.2 or later. Save work first. The live tests open real activatable windows and a temporary foreground editor. The fault cases deliberately activate a **test window**, simulate a dialog, terminate a test MCP process and terminate a disposable HUD. Keep the mouse and keyboard idle. Avoid running two copies at once.

From the repository root, first run the regular suite.

```powershell
dotnet build WinPilot.sln -c Release
dotnet run --project tests/WinPilot.Tests -c Release --no-build
```

Run the default live cases only after selecting a suitable desktop.

```powershell
$runner = ".\tests\WinPilot.BackgroundTests\Run-Isolated.ps1"
& $runner -Live -Rounds 100 -EvidencePath "$env:TEMP\WinPilot-Live-$([guid]::NewGuid())"
```

The default cases are Mixed, Wpf, Cross, WinForms, Native, Patterns, Faults, HudFaults, Ordinary and Cold. Cold starts both MCP clients with no test HUD already running. The runner builds a temporary copy of the production sources. It changes the two IPC names, the HUD mutex and the audit location, and checks that reversing those four substitutions restores the original source. No production policy flag is disabled. All fault injections target disposable processes. Read `source.json`, then each case's `run.log` and `audit.jsonl`. Use a fresh evidence directory for every run. A dirty working tree is recorded.

- Mixed uses a native EDIT and WinForms Button inside a native window. WinForms hosts a native EDIT, a managed Button and a managed TextBox as a negative control in each Form. Wpf uses standard controls. Native requires a native BUTTON refusal before activation. Positive runs compare A and B against separate expected text and counters after each action. Handlers deliberately sleep 35 ms to make **actual overlap** measurable. Timings include these delays and cannot be used as throughput benchmarks.
- The two application fixtures have separate apphost names. Same-process and same-name contention are exercised independently. An additional foreground editor checks text, selection and focus. A test-process observer counts foreground events and injected input while sampling focus, clipboard sequence and cursor location. It does not record individual keys or clipboard data.
- Cross pairs the native host with WPF. The foreground editor appends characters to its own draft using its local text API and maintains its selection. Lines starting with `CROSS` record target-side handler intervals and local edit timestamps in relative Stopwatch ticks. A triple overlap requires an actual edit while both write handlers are running.
- Patterns checks five ordinary WPF UIA patterns and refusals for the extra protected actions. Faults also checks covered-window capture by comparing colored markers in memory. HudFaults inspects the real WPF pill, pauses a test session, and checks disconnection after verifying the temporary pipe owner's PID and executable.
- Native EDIT must receive one WM_SETTEXT and one EN_CHANGE per successful write. WPF counts every TextChanged callback. A .NET 9 WinForms TextBox raised two raw TextChanged events for a single setter. Each attempted write to that control must return `provider_may_repeat` with zero messages and zero notifications. Never filter out repeated equal values in the test.

## Additional opt-in cases

```powershell
& $runner -Live -Cases MotionImage,Ime -Rounds 100
```

**Motion** moves the actual pointer without clicks on a test pad, using a separate driver tag. It returns the pointer only if it still controls the fixture. **MotionImage** also places a synthetic 4×4 DIB on an empty clipboard and verifies the original bytes. It fails if the clipboard was busy or nonempty and will only remove its own unchanged test image. Never clear a user's clipboard to make the test pass.

**Ime** requires an already active Simplified Chinese input method. The test driver sends five paired letters to the focused test field before measuring. It never submits the composition. It requires the open-candidate notification, a nonempty composition and a newly visible Windows input surface over the editor throughout the run. It does not inspect candidate text or change the input method. A human should separately confirm the experience in the intended editor.

Only use these tests when the current user controls allow it. Stop if a real session is paused or stopped. The runner checks existing HUD status between cases. The temporary Broker is independent of any installed one. Cleanup never requires terminating all processes by name.
