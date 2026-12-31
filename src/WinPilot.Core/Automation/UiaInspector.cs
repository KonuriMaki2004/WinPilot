using System.Windows.Automation;
using WinPilot.Core.Models;
using WinPilot.Core.Native;

namespace WinPilot.Core.Automation;

public sealed class UiaWalkResult
{
    public List<UiElementInfo> Elements { get; } = new();
    public Dictionary<string, AutomationElement> LiveElements { get; } = new(StringComparer.OrdinalIgnoreCase);
    public bool TimedOut { get; set; }
}

public sealed class UiaInspector
{
    public UiaWalkResult InspectWindow(IntPtr hWnd, RectBox captureBoundsScreen, int maxElements = 120, int maxDepth = 24, string? query = null, int timeoutMs = 3500)
    {
        var result = new UiaWalkResult();
        if (hWnd == IntPtr.Zero) return result;

        bool isQtWindow = Win32.GetWindowClass(hWnd).StartsWith("Qt", StringComparison.OrdinalIgnoreCase);

        using var cts = new CancellationTokenSource(timeoutMs);
        var done = new ManualResetEventSlim(false);

        var thread = new Thread(() =>
        {
            try
            {
                WalkInternal(hWnd, isQtWindow, captureBoundsScreen, maxElements, maxDepth, query, result, cts.Token);
            }
            catch (OperationCanceledException)
            {
                result.TimedOut = true;
            }
            catch
            {
                // Ignore transient COM / ElementNotAvailable errors during live UI mutations
            }
            finally
            {
                done.Set();
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.IsBackground = true;
        thread.Start();

        if (!done.Wait(timeoutMs + 250))
        {
            cts.Cancel();
            result.TimedOut = true;
        }

        return result;
    }

    private static void WalkInternal(
        IntPtr hWnd,
        bool isQtWindow,
        RectBox captureBoundsScreen,
        int maxElements,
        int maxDepth,
        string? query,
        UiaWalkResult result,
        CancellationToken ct)
    {
        AutomationElement root;
        try
        {
            root = AutomationElement.FromHandle(hWnd);
        }
        catch
        {
            return;
        }

        var cacheReq = new CacheRequest
        {
            TreeScope = TreeScope.Element | TreeScope.Children,
            AutomationElementMode = AutomationElementMode.Full
        };
        cacheReq.Add(AutomationElement.NameProperty);
        cacheReq.Add(AutomationElement.ControlTypeProperty);
        cacheReq.Add(AutomationElement.AutomationIdProperty);
        cacheReq.Add(AutomationElement.BoundingRectangleProperty);
        cacheReq.Add(AutomationElement.IsEnabledProperty);
        cacheReq.Add(AutomationElement.IsOffscreenProperty);
        cacheReq.Add(AutomationElement.HasKeyboardFocusProperty);
        cacheReq.Add(ValuePattern.Pattern);
        cacheReq.Add(ValuePattern.ValueProperty);
        cacheReq.Add(InvokePattern.Pattern);
        cacheReq.Add(TogglePattern.Pattern);
        cacheReq.Add(TogglePattern.ToggleStateProperty);
        cacheReq.Add(SelectionItemPattern.Pattern);
        cacheReq.Add(ExpandCollapsePattern.Pattern);
        cacheReq.Add(ScrollPattern.Pattern);
        cacheReq.Add(RangeValuePattern.Pattern);

        var seenBounds = new HashSet<string>();
        var interactiveBucket = new List<(UiElementInfo info, AutomationElement live)>();
        var informativeBucket = new List<(UiElementInfo info, AutomationElement live)>();
        int informativeCap = Math.Min(35, Math.Max(10, maxElements / 3));

        var queue = new Queue<(AutomationElement el, int depth)>();
        queue.Enqueue((root, 0));

        using (cacheReq.Activate())
        {
            int visited = 0;
            const int maxVisited = 3000;

            while (queue.Count > 0 && interactiveBucket.Count < maxElements && visited < maxVisited)
            {
                if (ct.IsCancellationRequested)
                {
                    result.TimedOut = true;
                    break;
                }

                var (current, depth) = queue.Dequeue();
                visited++;

                AutomationElement cached;
                try
                {
                    cached = current.GetUpdatedCache(cacheReq);
                }
                catch
                {
                    continue;
                }

                AutomationElementCollection? children = null;
                int childCount = 0;
                try
                {
                    children = cached.CachedChildren;
                    childCount = children?.Count ?? 0;
                }
                catch
                {
                    // Skip inaccessible children
                }

                var extracted = TryExtractInfo(cached, depth, childCount > 0, isQtWindow, captureBoundsScreen);
                if (extracted.HasValue)
                {
                    var (info, disp) = extracted.Value;
                    bool passesQuery = string.IsNullOrWhiteSpace(query)
                        || info.Name.Contains(query, StringComparison.OrdinalIgnoreCase)
                        || info.AutomationId.Contains(query, StringComparison.OrdinalIgnoreCase)
                        || info.Value.Contains(query, StringComparison.OrdinalIgnoreCase)
                        || info.ControlType.Contains(query, StringComparison.OrdinalIgnoreCase);

                    if (passesQuery)
                    {
                        string dedupKey = $"{info.ControlType}|{info.Name}|{info.BoundsScreen.X / 4},{info.BoundsScreen.Y / 4},{info.BoundsScreen.Width / 4},{info.BoundsScreen.Height / 4}";
                        if (seenBounds.Add(dedupKey))
                        {
                            if (disp == ElementDisposition.Interactive)
                            {
                                interactiveBucket.Add((info, cached));
                            }
                            else if (disp == ElementDisposition.Informative && informativeBucket.Count < informativeCap)
                            {
                                informativeBucket.Add((info, cached));
                            }
                        }
                    }
                }

                if (depth >= maxDepth || children == null) continue;

                for (int i = 0; i < childCount; i++)
                {
                    if (ct.IsCancellationRequested) break;
                    try
                    {
                        queue.Enqueue((children[i], depth + 1));
                    }
                    catch
                    {
                        // Skip mutated child
                    }
                }
            }
        }

        // Emit ALL interactive controls first, then informative context up to maxElements
        int refCounter = 1;
        foreach (var (info, live) in interactiveBucket)
        {
            if (result.Elements.Count >= maxElements) break;
            info.RefId = $"e{refCounter++}";
            result.Elements.Add(info);
            result.LiveElements[info.RefId] = live;
        }
        foreach (var (info, live) in informativeBucket)
        {
            if (result.Elements.Count >= maxElements) break;
            info.RefId = $"e{refCounter++}";
            result.Elements.Add(info);
            result.LiveElements[info.RefId] = live;
        }
    }

    private static (UiElementInfo info, ElementDisposition disposition)? TryExtractInfo(
        AutomationElement el,
        int depth,
        bool hasChildren,
        bool isQtWindow,
        RectBox captureBounds)
    {
        try
        {
            if (depth == 0) return null;

            bool isOffscreen = false;
            try { isOffscreen = el.Cached.IsOffscreen; } catch { }
            if (isOffscreen) return null;

            var rect = el.Cached.BoundingRectangle;
            if (rect.IsEmpty || double.IsInfinity(rect.X) || double.IsNaN(rect.X) || rect.Width < 4 || rect.Height < 4)
                return null;

            var screenBox = new RectBox(
                (int)Math.Round(rect.X),
                (int)Math.Round(rect.Y),
                (int)Math.Round(rect.Width),
                (int)Math.Round(rect.Height));

            var ct = el.Cached.ControlType;
            string ctName = ct?.ProgrammaticName?.Replace("ControlType.", "") ?? "Unknown";
            string name = (el.Cached.Name ?? string.Empty).Trim();
            if (name.Length > 72) name = name[..72] + "...";
            string autoId = (el.Cached.AutomationId ?? string.Empty).Trim();
            bool isEnabled = el.Cached.IsEnabled;
            bool isFocused = el.Cached.HasKeyboardFocus;

            var patterns = new List<string>();
            string value = string.Empty;

            if (el.TryGetCachedPattern(InvokePattern.Pattern, out _)) patterns.Add("Invoke");
            if (el.TryGetCachedPattern(TogglePattern.Pattern, out object? togObj) && togObj is TogglePattern tp)
            {
                patterns.Add("Toggle");
                try { value = $"state={tp.Cached.ToggleState}"; } catch { }
            }
            if (el.TryGetCachedPattern(SelectionItemPattern.Pattern, out _)) patterns.Add("Select");
            if (el.TryGetCachedPattern(ExpandCollapsePattern.Pattern, out _)) patterns.Add("Expand");
            if (el.TryGetCachedPattern(ValuePattern.Pattern, out object? valObj) && valObj is ValuePattern vp)
            {
                patterns.Add("Value");
                try
                {
                    string v = vp.Cached.Value ?? string.Empty;
                    if (v.Length > 90) v = v[..90] + "...";
                    value = v;
                }
                catch { }
            }
            if (el.TryGetCachedPattern(ScrollPattern.Pattern, out _)) patterns.Add("Scroll");
            if (el.TryGetCachedPattern(RangeValuePattern.Pattern, out _)) patterns.Add("Range");

            var candidate = new UiaNodeCandidate(
                ControlTypeName: ctName,
                Name: name,
                AutomationId: autoId,
                Value: value,
                ScreenBox: screenBox,
                CaptureBounds: captureBounds,
                HasChildren: hasChildren,
                IsOffscreen: isOffscreen,
                Patterns: patterns,
                Depth: depth,
                IsQtWindow: isQtWindow);

            var disp = UiaFilter.Classify(candidate);
            if (disp == ElementDisposition.Skip) return null;

            // Strip Qt's dummy Invoke/Value patterns from non-interactive informative elements so summaries stay honest.
            if (disp == ElementDisposition.Informative && isQtWindow)
            {
                patterns.Remove("Invoke");
                patterns.Remove("Value");
            }

            var localBox = new RectBox(
                screenBox.X - captureBounds.X,
                screenBox.Y - captureBounds.Y,
                screenBox.Width,
                screenBox.Height);

            var info = new UiElementInfo
            {
                Source = "uia",
                ControlType = ctName,
                Name = name,
                AutomationId = autoId,
                Value = value,
                BoundsScreen = screenBox,
                BoundsLocal = localBox,
                IsEnabled = isEnabled,
                IsFocused = isFocused,
                IsInteractive = disp == ElementDisposition.Interactive,
                Patterns = patterns,
                Depth = depth
            };

            return (info, disp);
        }
        catch
        {
            return null;
        }
    }
}
