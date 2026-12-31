using System.IO;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Threading;
using WinPilot.Core.Ipc;
using WinPilot.Core.Localization;
using WinPilot.Core.Models;
using WinPilot.Core.Native;

namespace WinPilot.Hud;

public partial class App : Application
{
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull
    };

    private Mutex? _singleInstanceMutex;
    private BorderOverlayWindow? _borderWindow;
    private StatusPillWindow? _pillWindow;
    private CancellationTokenSource? _pipeCts;
    private DispatcherTimer? _idleTimer;
    private DispatcherTimer? _localeReloadDebounce;
    private readonly List<FileSystemWatcher> _configWatchers = new();

    private string _agentName = "Gemini";
    private string _actionText = string.Empty;
    private bool _hasCustomActionText;
    private string _modeLabel = "auto";
    private string _activeLangTag = "en";
    private bool _visible;
    private bool _paused;
    private bool _stopped;
    private bool _bgOnlyLock;
    private bool _stayVisible;
    private DateTime _lastActivityUtc = DateTime.UtcNow;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        DpiHelper.EnsurePerMonitorDpiAwareness();

        _singleInstanceMutex = new Mutex(true, HudIpcConstants.MutexName, out bool createdNew);
        if (!createdNew)
        {
            Shutdown(0);
            return;
        }

        bool showImmediately = false;
        for (int i = 0; i < e.Args.Length; i++)
        {
            if (e.Args[i] == "--agent-name" && i + 1 < e.Args.Length)
                _agentName = e.Args[++i];
            else if (e.Args[i] == "--lang" && i + 1 < e.Args.Length)
                AppLocaleResolver.OverrideLanguage = e.Args[++i];
            else if (e.Args[i] == "--show")
                showImmediately = true;
            else if (e.Args[i] == "--stay")
            {
                showImmediately = true;
                _stayVisible = true;
            }
        }

        var initialLocale = AppLocaleResolver.Resolve(forceRefresh: true);
        _activeLangTag = initialLocale.Tag;

        _borderWindow = new BorderOverlayWindow();
        _pillWindow = new StatusPillWindow();

        _pillWindow.PauseToggled += () =>
        {
            if (_stopped)
            {
                _stopped = false;
                _paused = false;
            }
            else
            {
                _paused = !_paused;
            }
            RefreshUi();
        };

        _pillWindow.StopRequested += () =>
        {
            _stopped = true;
            _paused = true;
            _stayVisible = false;
            RefreshUi();
            var hideDelay = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1200) };
            hideDelay.Tick += (_, _) =>
            {
                hideDelay.Stop();
                if (_stopped) HideHud();
            };
            hideDelay.Start();
        };

        _pillWindow.BackgroundLockToggled += () =>
        {
            _bgOnlyLock = !_bgOnlyLock;
            RefreshUi();
        };

        var primary = DpiHelper.GetMonitors().FirstOrDefault(m => m.IsPrimary)
                      ?? new MonitorInfoModel { Bounds = DpiHelper.GetVirtualScreenBounds(), DpiScale = 1.0 };
        _borderWindow.SetAgentName(_agentName);
        _borderWindow.SetMonitor(primary.Bounds, primary.DpiScale);
        RefreshUi();

        if (showImmediately)
        {
            ShowHud(primary.Bounds, primary.DpiScale);
        }

        SetupAntigravityConfigWatchers();

        // Auto-hide after 45s of complete inactivity unless pinned (--stay)
        _idleTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(5) };
        _idleTimer.Tick += (_, _) =>
        {
            if (!_stayVisible && _visible && !_paused && !_stopped && (DateTime.UtcNow - _lastActivityUtc).TotalSeconds > 45)
            {
                HideHud();
            }
        };
        _idleTimer.Start();

        _pipeCts = new CancellationTokenSource();
        _ = Task.Run(() => RunPipeServerAsync(_pipeCts.Token));
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _pipeCts?.Cancel();
        foreach (var w in _configWatchers)
        {
            try { w.Dispose(); } catch { }
        }
        _configWatchers.Clear();
        _singleInstanceMutex?.ReleaseMutex();
        _singleInstanceMutex?.Dispose();
        base.OnExit(e);
    }

    private void SetupAntigravityConfigWatchers()
    {
        _localeReloadDebounce = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(220) };
        _localeReloadDebounce.Tick += (_, _) =>
        {
            _localeReloadDebounce.Stop();
            AppLocaleResolver.InvalidateCache();
            var resolved = AppLocaleResolver.Resolve(forceRefresh: true);
            if (!string.Equals(resolved.Tag, _activeLangTag, StringComparison.OrdinalIgnoreCase))
            {
                _activeLangTag = resolved.Tag;
                RefreshUi();
            }
        };

        var byDir = AppLocaleResolver.GetWatchableConfigFiles()
            .GroupBy(f => Path.GetDirectoryName(f) ?? "", StringComparer.OrdinalIgnoreCase);

        foreach (var group in byDir)
        {
            string dir = group.Key;
            if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir)) continue;

            var fileNames = group
                .Select(Path.GetFileName)
                .Where(n => !string.IsNullOrWhiteSpace(n))
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

            try
            {
                var watcher = new FileSystemWatcher(dir)
                {
                    NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName | NotifyFilters.Size | NotifyFilters.CreationTime,
                    IncludeSubdirectories = false,
                    EnableRaisingEvents = true
                };

                void TriggerIfMatch(string? name)
                {
                    if (string.IsNullOrWhiteSpace(name) || !fileNames.Contains(name)) return;
                    Dispatcher.BeginInvoke(() =>
                    {
                        _localeReloadDebounce?.Stop();
                        _localeReloadDebounce?.Start();
                    });
                }

                watcher.Changed += (_, ev) => TriggerIfMatch(ev.Name);
                watcher.Created += (_, ev) => TriggerIfMatch(ev.Name);
                watcher.Renamed += (_, ev) => TriggerIfMatch(ev.Name);
                _configWatchers.Add(watcher);
            }
            catch
            {
                // Watching is best-effort; HandleCommand/ShowHud also refreshes dynamically.
            }
        }
    }

    private async Task RunPipeServerAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            NamedPipeServerStream? server = null;
            try
            {
                server = new NamedPipeServerStream(
                    HudIpcConstants.PipeName,
                    PipeDirection.InOut,
                    NamedPipeServerStream.MaxAllowedServerInstances,
                    PipeTransmissionMode.Byte,
                    PipeOptions.Asynchronous);

                await server.WaitForConnectionAsync(ct);

                var connected = server;
                server = null; // ownership transferred to client task
                _ = Task.Run(() => HandlePipeClientAsync(connected, ct), ct);
            }
            catch (OperationCanceledException)
            {
                server?.Dispose();
                break;
            }
            catch
            {
                server?.Dispose();
                await Task.Delay(50, ct);
            }
        }
    }

    private async Task HandlePipeClientAsync(NamedPipeServerStream server, CancellationToken shutdownCt)
    {
        using (server)
        using (var connCts = CancellationTokenSource.CreateLinkedTokenSource(shutdownCt))
        {
            connCts.CancelAfter(2000);
            try
            {
                using var reader = new StreamReader(server, new UTF8Encoding(false), leaveOpen: true);
                using var writer = new StreamWriter(server, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true };

                string? line = await reader.ReadLineAsync(connCts.Token);
                if (!string.IsNullOrWhiteSpace(line))
                {
                    HudCommand? cmd = null;
                    try { cmd = JsonSerializer.Deserialize<HudCommand>(line, JsonOpts); } catch { }
                    var response = await Dispatcher.InvokeAsync(() => HandleCommand(cmd));
                    await writer.WriteLineAsync(JsonSerializer.Serialize(response, JsonOpts).AsMemory(), connCts.Token);
                }
            }
            catch
            {
                // Ignore disconnected or timed-out client pipes cleanly
            }
        }
    }

    private HudStatusResponse HandleCommand(HudCommand? cmd)
    {
        if (cmd == null) return BuildStatus();

        if (!string.IsNullOrWhiteSpace(cmd.AgentName))
        {
            _agentName = cmd.AgentName;
            _borderWindow?.SetAgentName(_agentName);
        }

        if (!string.IsNullOrWhiteSpace(cmd.Language))
        {
            AppLocaleResolver.OverrideLanguage = cmd.Language;
        }

        switch (cmd.Type.ToLowerInvariant())
        {
            case "show":
                _stopped = false;
                _lastActivityUtc = DateTime.UtcNow;
                if (cmd.StayVisible.HasValue) _stayVisible = cmd.StayVisible.Value;
                if (!string.IsNullOrWhiteSpace(cmd.ActionText))
                {
                    _actionText = cmd.ActionText;
                    _hasCustomActionText = true;
                }
                else
                {
                    _hasCustomActionText = false;
                }
                if (!string.IsNullOrWhiteSpace(cmd.ModeLabel)) _modeLabel = cmd.ModeLabel;
                if (cmd.BackgroundOnlyLock.HasValue) _bgOnlyLock = cmd.BackgroundOnlyLock.Value;
                ShowHud(cmd.MonitorBounds, cmd.MonitorDpiScale);
                break;

            case "hide":
                _stayVisible = false;
                HideHud();
                break;

            case "status_update":
                _lastActivityUtc = DateTime.UtcNow;
                if (!string.IsNullOrWhiteSpace(cmd.ActionText))
                {
                    _actionText = cmd.ActionText;
                    _hasCustomActionText = true;
                }
                if (!string.IsNullOrWhiteSpace(cmd.ModeLabel)) _modeLabel = cmd.ModeLabel;
                if (cmd.BackgroundOnlyLock.HasValue) _bgOnlyLock = cmd.BackgroundOnlyLock.Value;
                if (!_visible) ShowHud(cmd.MonitorBounds, cmd.MonitorDpiScale);
                else
                {
                    if (cmd.MonitorBounds.HasValue)
                    {
                        double dpi = cmd.MonitorDpiScale ?? 1.0;
                        _borderWindow?.SetMonitor(cmd.MonitorBounds.Value, dpi);
                        _pillWindow?.PositionOnMonitor(cmd.MonitorBounds.Value, dpi);
                    }
                    RefreshUi();
                }
                break;

            case "set_language":
                RefreshUi();
                break;

            case "cursor_move":
                _lastActivityUtc = DateTime.UtcNow;
                ApplyOptionalActionMeta(cmd);
                if (!_visible) ShowHud(cmd.MonitorBounds, cmd.MonitorDpiScale);
                else if (!string.IsNullOrWhiteSpace(cmd.ActionText) || !string.IsNullOrWhiteSpace(cmd.ModeLabel)) RefreshUi();
                if (cmd.X.HasValue && cmd.Y.HasValue)
                    _borderWindow?.MoveVirtualCursor(cmd.X.Value, cmd.Y.Value, cmd.HighlightRect);
                break;

            case "click_ripple":
                _lastActivityUtc = DateTime.UtcNow;
                ApplyOptionalActionMeta(cmd);
                if (!_visible) ShowHud(cmd.MonitorBounds, cmd.MonitorDpiScale);
                else if (!string.IsNullOrWhiteSpace(cmd.ActionText) || !string.IsNullOrWhiteSpace(cmd.ModeLabel)) RefreshUi();
                if (cmd.X.HasValue && cmd.Y.HasValue)
                {
                    _borderWindow?.PlayClickRipple(cmd.X.Value, cmd.Y.Value, cmd.Button ?? "left");
                    if (cmd.HighlightRect.HasValue) _borderWindow?.ShowHighlight(cmd.HighlightRect.Value);
                }
                break;

            case "highlight":
                _lastActivityUtc = DateTime.UtcNow;
                if (!_visible) ShowHud(cmd.MonitorBounds, cmd.MonitorDpiScale);
                if (cmd.HighlightRect.HasValue) _borderWindow?.ShowHighlight(cmd.HighlightRect.Value);
                break;

            case "pause":
                _paused = true;
                RefreshUi();
                break;

            case "resume":
                _paused = false;
                _stopped = false;
                _lastActivityUtc = DateTime.UtcNow;
                RefreshUi();
                break;

            case "stop":
                _stopped = true;
                _paused = true;
                RefreshUi();
                break;

            case "set_mode":
                if (!string.IsNullOrWhiteSpace(cmd.ModeLabel)) _modeLabel = cmd.ModeLabel;
                if (cmd.BackgroundOnlyLock.HasValue) _bgOnlyLock = cmd.BackgroundOnlyLock.Value;
                RefreshUi();
                break;

            case "shutdown":
                Dispatcher.BeginInvoke(() => Shutdown(0));
                break;
        }

        return BuildStatus();
    }

    private void ApplyOptionalActionMeta(HudCommand cmd)
    {
        if (!string.IsNullOrWhiteSpace(cmd.ActionText))
        {
            _actionText = cmd.ActionText;
            _hasCustomActionText = true;
        }
        if (!string.IsNullOrWhiteSpace(cmd.ModeLabel))
            _modeLabel = cmd.ModeLabel;
        if (cmd.BackgroundOnlyLock.HasValue)
            _bgOnlyLock = cmd.BackgroundOnlyLock.Value;
    }

    private void ShowHud(RectBox? bounds = null, double? dpiScale = null)
    {
        var mon = bounds.HasValue
            ? new MonitorInfoModel { Bounds = bounds.Value, DpiScale = dpiScale ?? 1.0 }
            : (DpiHelper.GetMonitors().FirstOrDefault(m => m.IsPrimary)
               ?? new MonitorInfoModel { Bounds = DpiHelper.GetVirtualScreenBounds(), DpiScale = 1.0 });

        _visible = true;
        _borderWindow?.SetAgentName(_agentName);
        _borderWindow?.Show();
        _borderWindow?.SetMonitor(mon.Bounds, mon.DpiScale);

        var ui = ResolveUiStrings();
        _pillWindow?.UpdateView(_agentName, EffectiveActionText(ui), _modeLabel, _paused, _stopped, _bgOnlyLock, ui);
        _pillWindow?.Show();
        _pillWindow?.PositionOnMonitor(mon.Bounds, mon.DpiScale);
        _borderWindow?.SetPausedVisual(_paused || _stopped);
    }

    private void HideHud()
    {
        _visible = false;
        _borderWindow?.Hide();
        _pillWindow?.Hide();
    }

    private void RefreshUi()
    {
        var ui = ResolveUiStrings();
        _pillWindow?.UpdateView(_agentName, EffectiveActionText(ui), _modeLabel, _paused, _stopped, _bgOnlyLock, ui);
        _borderWindow?.SetPausedVisual(_paused || _stopped);
    }

    private UiStrings ResolveUiStrings()
    {
        var loc = AppLocaleResolver.Resolve();
        _activeLangTag = loc.Tag;
        return WinPilotStrings.ForLocale(loc.Tag);
    }

    private string EffectiveActionText(UiStrings ui)
        => _hasCustomActionText && !string.IsNullOrWhiteSpace(_actionText) ? _actionText : ui.SubtitleReadyMode;

    private HudStatusResponse BuildStatus()
    {
        var loc = AppLocaleResolver.Resolve();
        _activeLangTag = loc.Tag;
        var ui = WinPilotStrings.ForLocale(loc.Tag);
        return new HudStatusResponse
        {
            Ok = true,
            Visible = _visible,
            Paused = _paused,
            Stopped = _stopped,
            BackgroundOnlyLock = _bgOnlyLock,
            AgentName = _agentName,
            ActionText = EffectiveActionText(ui),
            ModeLabel = _modeLabel,
            Language = loc.Tag,
            LanguageSource = loc.Source
        };
    }
}
