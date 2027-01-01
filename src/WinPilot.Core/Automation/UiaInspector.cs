using System.Windows.Automation;
using WinPilot.Core.Models;
using WinPilot.Core.Native;

namespace WinPilot.Core.Automation;

public sealed class UiaWalkResult
{
    public List<UiElementInfo> Elements { get; } = new();
    public Dictionary<string, AutomationElement> LiveElements { get; } = new(StringComparer.OrdinalIgnoreCase);
    public bool TimedOut { get; set; }
    public bool ClientUnavailable { get; set; }
    public int ComCalls { get; set; }
}

public sealed class UiaInspector : IUiaBackend
{
    public bool UsesNativeReferences => true;
    // True leaf UIA control types that never host distinct interactive descendants (used in fallback BFS)
    private static readonly HashSet<string> LeafControlTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        "Text", "Image", "Edit", "CheckBox", "RadioButton", "Slider", "Spinner",
        "Thumb", "Separator", "ScrollBar", "ProgressBar", "StatusBar", "Calendar"
    };

    private static readonly HashSet<string> NamedAtomicTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        "Button", "Hyperlink", "HeaderItem", "MenuItem", "TabItem"
    };

    // Pre-built native UIA conditions executed inside UIAutomationCore.dll (C++) in a single COM round-trip!
    private static readonly Condition VisibleCondition =
        new PropertyCondition(AutomationElement.IsOffscreenProperty, false);

    private static readonly Condition VisibleInteractiveCondition = new AndCondition(
        VisibleCondition,
        new OrCondition(
            new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Button),
            new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Edit),
            new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.CheckBox),
            new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.RadioButton),
            new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.ComboBox),
            new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.TabItem),
            new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.ListItem),
            new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.TreeItem),
            new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.MenuItem),
            new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Hyperlink),
            new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Slider),
            new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Spinner),
            new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.SplitButton),
            new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.DataItem),
            new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Header),
            new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.HeaderItem)
        ));

    private static readonly Condition VisibleInformativeCondition = new AndCondition(
        VisibleCondition,
        new OrCondition(
            new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Text),
            new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.StatusBar)
        ));

    public UiaWalkResult InspectWindow(IntPtr hWnd, RectBox captureBoundsScreen, int maxElements = 120, int maxDepth = 24, string? query = null, int timeoutMs = 3500)
    {
        var result = new UiaWalkResult();
        if (hWnd == IntPtr.Zero) return result;

        string winClass = Win32.GetWindowClass(hWnd);
        bool isQtWindow = winClass.StartsWith("Qt", StringComparison.OrdinalIgnoreCase);
        bool isChromium = winClass.StartsWith("Chrome_WidgetWin_", StringComparison.OrdinalIgnoreCase);

        using var cts = new CancellationTokenSource(timeoutMs);
        var done = new ManualResetEventSlim(false);

        var thread = new Thread(() =>
        {
            UiaInterop.IElement? nativeRoot = null;
            try
            {
                nativeRoot = BackgroundUia.OpenRoot(hWnd);
                bool fastOk = TryFastNativeSubtreeWalk(
                    hWnd, isQtWindow, captureBoundsScreen, maxElements, query, result, cts.Token);

                if (!fastOk && !cts.IsCancellationRequested)
                {
                    WalkFallbackBfs(
                        hWnd, isQtWindow, isChromium, captureBoundsScreen, maxElements, maxDepth, query, result, cts.Token);
                }
                foreach (var live in result.LiveElements.Values) BackgroundUia.MarkObserved(live, hWnd);
            }
            catch (OperationCanceledException)
            {
                result.TimedOut = true;
            }
            catch
            {
                result.ClientUnavailable = nativeRoot == null;
                // Ignore transient COM / ElementNotAvailable errors during live UI mutations
            }
            finally
            {
                GC.KeepAlive(nativeRoot);
                done.Set();
            }
        });
        thread.SetApartmentState(ApartmentState.MTA);
        thread.IsBackground = true;
        thread.Start();

        if (!done.Wait(timeoutMs + 250))
        {
            cts.Cancel();
            // The provider may still return on its own thread. Do not publish
            // a result whose collections that thread can continue to mutate.
            return new UiaWalkResult { TimedOut = true };
        }

        return result;
    }

    /// <summary>
    /// Decides whether a UIA node discovered during fallback BFS needs a cross-process
    /// GetUpdatedCache COM call to expand its own children.
    /// </summary>
    public static bool ShouldExpandContainer(
        string controlTypeName,
        string name,
        bool isOffscreen,
        RectBox? screenBox,
        RectBox captureBounds,
        int depth,
        int maxDepth,
        bool isChromium)
    {
        if (depth >= maxDepth) return false;

        if (LeafControlTypes.Contains(controlTypeName))
            return false;

        if (NamedAtomicTypes.Contains(controlTypeName) && !string.IsNullOrEmpty(name))
            return false;

        if (controlTypeName.Equals("ComboBox", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrEmpty(name))
            return false;

        if (depth >= 4 && isOffscreen)
            return false;

        if (depth >= 3 && screenBox.HasValue && !screenBox.Value.IsEmpty && !captureBounds.IsEmpty)
        {
            var b = screenBox.Value;
            const int margin = 12;
            bool intersects = b.Right >= captureBounds.X - margin
                && b.X <= captureBounds.Right + margin
                && b.Bottom >= captureBounds.Y - margin
                && b.Y <= captureBounds.Bottom + margin;
            if (!intersects) return false;
        }

        if (isChromium && controlTypeName.Equals("TitleBar", StringComparison.OrdinalIgnoreCase) && depth >= 3)
            return false;

        return true;
    }

    /// <summary>
    /// Two-phase native UIA TreeScope.Subtree FindAll:
    /// Phase 1 fetches all visible interactive controls + patterns in ONE native C++ UIAutomationCore call (~40-100ms even on massive Electron/CAD apps!).
    /// Phase 2 (only if interactive slots remain) fetches Text/StatusBar context with a zero-pattern 4-property CacheRequest (~25-40ms).
    /// Eliminates 95%+ of cross-process COM round-trips on React/Electron/Qt DOM trees.
    /// </summary>
    private static bool TryFastNativeSubtreeWalk(
        IntPtr hWnd,
        bool isQtWindow,
        RectBox captureBoundsScreen,
        int maxElements,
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
            return false;
        }

        var seenBounds = new HashSet<string>();
        var interactiveBucket = new List<(UiElementInfo info, AutomationElement live)>();
        var informativeBucket = new List<(UiElementInfo info, AutomationElement live)>();
        int informativeCap = Math.Min(35, Math.Max(10, maxElements / 3));

        // Phase 1: Visible interactive controls in ONE batch COM call
        var interactiveCache = BuildInteractiveCacheRequest(TreeScope.Element);
        AutomationElementCollection? foundInteractive;
        using (interactiveCache.Activate())
        {
            foundInteractive = root.FindAll(TreeScope.Subtree, VisibleInteractiveCondition);
            result.ComCalls++;
        }

        if (foundInteractive != null)
        {
            int count = foundInteractive.Count;
            for (int i = 0; i < count && interactiveBucket.Count < maxElements; i++)
            {
                if (ct.IsCancellationRequested)
                {
                    result.TimedOut = true;
                    break;
                }

                AutomationElement el;
                try { el = foundInteractive[i]; }
                catch { continue; }

                TryRecordElement(el, depth: 2, hasChildren: false, isQtWindow, captureBoundsScreen, query,
                    includePatterns: true, seenBounds, interactiveBucket, informativeBucket, informativeCap);
            }
        }

        // Phase 2: Lightweight zero-pattern informative Text/StatusBar pass ONLY when slots remain
        if (!ct.IsCancellationRequested && interactiveBucket.Count < maxElements && informativeBucket.Count < informativeCap)
        {
            var textCache = new CacheRequest
            {
                TreeScope = TreeScope.Element,
                AutomationElementMode = AutomationElementMode.None
            };
            textCache.Add(AutomationElement.NameProperty);
            textCache.Add(AutomationElement.ControlTypeProperty);
            textCache.Add(AutomationElement.BoundingRectangleProperty);
            textCache.Add(AutomationElement.IsOffscreenProperty);
            textCache.Add(AutomationElement.IsEnabledProperty);

            AutomationElementCollection? foundText = null;
            try
            {
                using (textCache.Activate())
                {
                    foundText = root.FindAll(TreeScope.Subtree, VisibleInformativeCondition);
                    result.ComCalls++;
                }
            }
            catch { }

            if (foundText != null)
            {
                int count = foundText.Count;
                for (int i = 0; i < count && informativeBucket.Count < informativeCap; i++)
                {
                    if (ct.IsCancellationRequested)
                    {
                        result.TimedOut = true;
                        break;
                    }

                    AutomationElement el;
                    try { el = foundText[i]; }
                    catch { continue; }

                    TryRecordElement(el, depth: 2, hasChildren: false, isQtWindow, captureBoundsScreen, query,
                        includePatterns: false, seenBounds, interactiveBucket, informativeBucket, informativeCap);
                }
            }
        }

        // If native FindAll succeeded with any matches (or timed out), emit results directly
        if (interactiveBucket.Count > 0 || informativeBucket.Count > 0 || result.TimedOut)
        {
            EmitBuckets(result, interactiveBucket, informativeBucket, maxElements);
            return true;
        }

        return false;
    }

    private static void WalkFallbackBfs(
        IntPtr hWnd,
        bool isQtWindow,
        bool isChromium,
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

        var cacheReq = BuildInteractiveCacheRequest(TreeScope.Element | TreeScope.Children);
        var seenBounds = new HashSet<string>();
        var interactiveBucket = new List<(UiElementInfo info, AutomationElement live)>();
        var informativeBucket = new List<(UiElementInfo info, AutomationElement live)>();
        int informativeCap = Math.Min(35, Math.Max(10, maxElements / 3));

        var expandQueue = new Queue<(AutomationElement el, int depth, bool alreadyRecorded)>();
        expandQueue.Enqueue((root, 0, true));

        int comCalls = 0;
        const int maxComCalls = 600;

        while (expandQueue.Count > 0 && interactiveBucket.Count < maxElements && comCalls < maxComCalls)
        {
            if (ct.IsCancellationRequested)
            {
                result.TimedOut = true;
                break;
            }

            var (container, depth, alreadyRecorded) = expandQueue.Dequeue();

            AutomationElement cachedContainer;
            try
            {
                cachedContainer = container.GetUpdatedCache(cacheReq);
                comCalls++;
            }
            catch
            {
                continue;
            }

            AutomationElementCollection? children = null;
            int childCount = 0;
            try
            {
                children = cachedContainer.CachedChildren;
                childCount = children?.Count ?? 0;
            }
            catch { }

            if (!alreadyRecorded)
            {
                TryRecordElement(cachedContainer, depth, childCount > 0, isQtWindow, captureBoundsScreen, query,
                    includePatterns: true, seenBounds, interactiveBucket, informativeBucket, informativeCap);
            }

            if (depth >= maxDepth || children == null || childCount == 0) continue;

            int childDepth = depth + 1;
            for (int i = 0; i < childCount; i++)
            {
                if (ct.IsCancellationRequested)
                {
                    result.TimedOut = true;
                    break;
                }
                if (interactiveBucket.Count >= maxElements) break;

                AutomationElement child;
                try { child = children[i]; }
                catch { continue; }

                string ctName;
                string name;
                bool isOffscreen = false;
                RectBox? screenBox = null;
                try
                {
                    ctName = child.Cached.ControlType?.ProgrammaticName?.Replace("ControlType.", "") ?? "Unknown";
                    name = (child.Cached.Name ?? string.Empty).Trim();
                    try { isOffscreen = child.Cached.IsOffscreen; } catch { }
                    var rect = child.Cached.BoundingRectangle;
                    if (!rect.IsEmpty && !double.IsInfinity(rect.X) && !double.IsNaN(rect.X) && rect.Width >= 4 && rect.Height >= 4)
                    {
                        screenBox = new RectBox(
                            (int)Math.Round(rect.X),
                            (int)Math.Round(rect.Y),
                            (int)Math.Round(rect.Width),
                            (int)Math.Round(rect.Height));
                    }
                }
                catch
                {
                    continue;
                }

                bool expand = ShouldExpandContainer(ctName, name, isOffscreen, screenBox, captureBoundsScreen, childDepth, maxDepth, isChromium);
                if (expand)
                {
                    bool recordNow = ctName is "ListItem" or "TreeItem" or "TabItem" or "ComboBox" or "MenuItem" or "SplitButton" or "DataItem" or "Button" or "Hyperlink";
                    if (recordNow)
                    {
                        TryRecordElement(child, childDepth, hasChildren: false, isQtWindow, captureBoundsScreen, query,
                            includePatterns: true, seenBounds, interactiveBucket, informativeBucket, informativeCap);
                    }
                    expandQueue.Enqueue((child, childDepth, recordNow));
                }
                else
                {
                    TryRecordElement(child, childDepth, hasChildren: false, isQtWindow, captureBoundsScreen, query,
                        includePatterns: true, seenBounds, interactiveBucket, informativeBucket, informativeCap);
                }
            }
        }

        result.ComCalls += comCalls;
        EmitBuckets(result, interactiveBucket, informativeBucket, maxElements);
    }

    private static CacheRequest BuildInteractiveCacheRequest(TreeScope scope)
    {
        var req = new CacheRequest
        {
            TreeScope = scope,
            AutomationElementMode = AutomationElementMode.Full
        };
        req.Add(AutomationElement.NameProperty);
        req.Add(AutomationElement.ControlTypeProperty);
        req.Add(AutomationElement.AutomationIdProperty);
        req.Add(AutomationElement.BoundingRectangleProperty);
        req.Add(AutomationElement.IsEnabledProperty);
        req.Add(AutomationElement.IsOffscreenProperty);
        req.Add(AutomationElement.HasKeyboardFocusProperty);
        req.Add(ValuePattern.Pattern);
        req.Add(ValuePattern.ValueProperty);
        req.Add(InvokePattern.Pattern);
        req.Add(TogglePattern.Pattern);
        req.Add(TogglePattern.ToggleStateProperty);
        req.Add(SelectionItemPattern.Pattern);
        req.Add(ExpandCollapsePattern.Pattern);
        req.Add(ScrollPattern.Pattern);
        req.Add(RangeValuePattern.Pattern);
        return req;
    }

    private static void EmitBuckets(
        UiaWalkResult result,
        List<(UiElementInfo info, AutomationElement live)> interactiveBucket,
        List<(UiElementInfo info, AutomationElement live)> informativeBucket,
        int maxElements)
    {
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

    private static void TryRecordElement(
        AutomationElement cached,
        int depth,
        bool hasChildren,
        bool isQtWindow,
        RectBox captureBoundsScreen,
        string? query,
        bool includePatterns,
        HashSet<string> seenBounds,
        List<(UiElementInfo info, AutomationElement live)> interactiveBucket,
        List<(UiElementInfo info, AutomationElement live)> informativeBucket,
        int informativeCap)
    {
        var extracted = TryExtractInfo(cached, depth, hasChildren, isQtWindow, captureBoundsScreen, includePatterns);
        if (!extracted.HasValue) return;

        var (info, disp) = extracted.Value;
        bool passesQuery = string.IsNullOrWhiteSpace(query)
            || info.Name.Contains(query, StringComparison.OrdinalIgnoreCase)
            || info.AutomationId.Contains(query, StringComparison.OrdinalIgnoreCase)
            || info.Value.Contains(query, StringComparison.OrdinalIgnoreCase)
            || info.ControlType.Contains(query, StringComparison.OrdinalIgnoreCase);

        if (!passesQuery) return;

        string dedupKey = $"{info.ControlType}|{info.Name}|{info.BoundsScreen.X / 4},{info.BoundsScreen.Y / 4},{info.BoundsScreen.Width / 4},{info.BoundsScreen.Height / 4}";
        if (!seenBounds.Add(dedupKey)) return;

        if (disp == ElementDisposition.Interactive)
        {
            interactiveBucket.Add((info, cached));
        }
        else if (disp == ElementDisposition.Informative && informativeBucket.Count < informativeCap)
        {
            informativeBucket.Add((info, cached));
        }
    }

    private static (UiElementInfo info, ElementDisposition disposition)? TryExtractInfo(
        AutomationElement el,
        int depth,
        bool hasChildren,
        bool isQtWindow,
        RectBox captureBounds,
        bool includePatterns)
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

            // Keep elements inside capture viewport (small 16px tolerance for borders)
            if (!captureBounds.IsEmpty)
            {
                bool intersects = screenBox.Right >= captureBounds.X - 16
                    && screenBox.X <= captureBounds.Right + 16
                    && screenBox.Bottom >= captureBounds.Y - 16
                    && screenBox.Y <= captureBounds.Bottom + 16;
                if (!intersects) return null;
            }

            var ct = el.Cached.ControlType;
            string ctName = ct?.ProgrammaticName?.Replace("ControlType.", "") ?? "Unknown";
            string name = (el.Cached.Name ?? string.Empty).Trim();
            if (name.Length > 72) name = name[..72] + "...";
            bool isEnabled = true;
            try { isEnabled = el.Cached.IsEnabled; } catch { }

            string autoId = string.Empty;
            bool isFocused = false;
            var patterns = new List<string>();
            string value = string.Empty;

            if (includePatterns)
            {
                try { autoId = (el.Cached.AutomationId ?? string.Empty).Trim(); } catch { }
                try { isFocused = el.Cached.HasKeyboardFocus; } catch { }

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
            }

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
