using System.IO;
using System.Text.Json;
using System.Windows.Automation;
using WinPilot.Core.Models;

namespace WinPilot.Core.Automation;

public sealed partial class PilotSession
{
    private const long ReferenceLifetimeMs = 120_000;
    private sealed record DiskCache(
        SnapshotResult Snapshot,
        WindowIdentity? Identity,
        Dictionary<string, int[]> RuntimeIds,
        long CapturedAtMs,
        int? SourceMonitorIndex = null,
        RectBox? SourceBaseBoundsAtCapture = null,
        int? CropOffsetFromBaseX = null,
        int? CropOffsetFromBaseY = null,
        double? ExactScaleToScreenX = null,
        double? ExactScaleToScreenY = null,
        bool? HasDesktopSourceMetadata = null,
        bool? DesktopMonitorSpecified = null);

    public void SaveCliCache(string? path = null)
    {
        var entry = _latestEntry;
        if (entry == null) return;
        path ??= Path.Combine(Path.GetTempPath(), "winpilot_last_snapshot.json");
        string temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            var ids = new Dictionary<string, int[]>(StringComparer.OrdinalIgnoreCase);
            foreach (var (key, element) in entry.LiveUiaByRef)
            {
                try { ids[key] = element.GetRuntimeId(); }
                catch { /* This ref cannot be replayed from disk. */ }
            }
            bool isDesktop = entry.Binding == null;
            bool hasValidDesktopMeta = isDesktop && !entry.DesktopSourceMetadataMissing;
            var cache = new DiskCache(
                entry.Snapshot,
                entry.Identity,
                ids,
                entry.CapturedAtMs,
                SourceMonitorIndex: hasValidDesktopMeta ? entry.SourceMonitorIndex : null,
                SourceBaseBoundsAtCapture: isDesktop && !hasValidDesktopMeta ? (RectBox?)null : entry.SourceBaseBoundsAtCapture,
                CropOffsetFromBaseX: isDesktop && !hasValidDesktopMeta ? (int?)null : entry.CropOffsetFromBaseX,
                CropOffsetFromBaseY: isDesktop && !hasValidDesktopMeta ? (int?)null : entry.CropOffsetFromBaseY,
                ExactScaleToScreenX: entry.ExactScaleToScreenX,
                ExactScaleToScreenY: entry.ExactScaleToScreenY,
                HasDesktopSourceMetadata: isDesktop ? hasValidDesktopMeta : (bool?)null,
                DesktopMonitorSpecified: hasValidDesktopMeta ? entry.SourceMonitorIndex.HasValue : (bool?)null);
            File.WriteAllText(temp, JsonSerializer.Serialize(cache, CacheJsonOpts));
            File.Move(temp, path, overwrite: true);
        }
        catch
        {
            try { File.Delete(temp); } catch { }
        }
    }

    public void LoadCliCache(string? path = null)
    {
        try
        {
            path ??= Path.Combine(Path.GetTempPath(), "winpilot_last_snapshot.json");
            if (!File.Exists(path) ||
                (DateTime.UtcNow - File.GetLastWriteTimeUtc(path)).TotalMilliseconds is < 0 or > ReferenceLifetimeMs) return;
            var disk = JsonSerializer.Deserialize<DiskCache>(File.ReadAllText(path), CacheJsonOpts);
            if (disk?.Snapshot is not { Success: true } snap || disk.RuntimeIds == null ||
                Environment.TickCount64 - disk.CapturedAtMs is < 0 or > ReferenceLifetimeMs) return;

            TargetBinding? binding = null;
            if (snap.TargetWindow is { } win)
            {
                if (!WindowManager.TryParseHwnd(win.HwndHex, out var parsed) || parsed == 0) return;
                if (Uia.UsesNativeReferences && (disk.Identity == null ||
                    disk.Identity.Hwnd != parsed || disk.Identity.ProcessId != win.ProcessId)) return;
                win.Hwnd = parsed;
                binding = win.ToBinding();
            }

            RectBox baseBounds;
            int cropOffX;
            int cropOffY;
            int? sourceMonitorIndex = null;
            bool desktopMetaMissing = false;

            if (binding != null)
            {
                baseBounds = disk.SourceBaseBoundsAtCapture is RectBox winBase && winBase.Width > 0 && winBase.Height > 0
                    ? winBase
                    : (snap.TargetWindowBoundsAtCapture ?? snap.CaptureBoundsScreen);
                cropOffX = disk.CropOffsetFromBaseX ?? (snap.IsCropped && snap.TargetWindowBoundsAtCapture is RectBox wbX
                    ? snap.CaptureBoundsScreen.X - wbX.X : 0);
                cropOffY = disk.CropOffsetFromBaseY ?? (snap.IsCropped && snap.TargetWindowBoundsAtCapture is RectBox wbY
                    ? snap.CaptureBoundsScreen.Y - wbY.Y : 0);
            }
            else
            {
                bool desktopMetaValid =
                    disk.HasDesktopSourceMetadata == true &&
                    disk.DesktopMonitorSpecified.HasValue &&
                    (!disk.DesktopMonitorSpecified.Value || disk.SourceMonitorIndex.HasValue) &&
                    disk.SourceBaseBoundsAtCapture is RectBox deskBase &&
                    deskBase.Width > 0 && deskBase.Height > 0 &&
                    disk.CropOffsetFromBaseX is >= 0 &&
                    disk.CropOffsetFromBaseY is >= 0 &&
                    (!snap.IsCropped ||
                        ((long)disk.CropOffsetFromBaseX.Value + snap.CaptureBoundsScreen.Width <= deskBase.Width &&
                         (long)disk.CropOffsetFromBaseY.Value + snap.CaptureBoundsScreen.Height <= deskBase.Height));

                if (desktopMetaValid)
                {
                    baseBounds = disk.SourceBaseBoundsAtCapture!.Value;
                    cropOffX = disk.CropOffsetFromBaseX!.Value;
                    cropOffY = disk.CropOffsetFromBaseY!.Value;
                    sourceMonitorIndex = disk.SourceMonitorIndex;
                }
                else
                {
                    desktopMetaMissing = true;
                    baseBounds = snap.CaptureBoundsScreen;
                    cropOffX = 0;
                    cropOffY = 0;
                }
            }

            double exactScaleX = disk.ExactScaleToScreenX is > 0
                ? disk.ExactScaleToScreenX.Value
                : (snap.ScaleToScreenX > 0 ? snap.ScaleToScreenX : 1.0);
            double exactScaleY = disk.ExactScaleToScreenY is > 0
                ? disk.ExactScaleToScreenY.Value
                : (snap.ScaleToScreenY > 0 ? snap.ScaleToScreenY : 1.0);

            CacheSnapshot(new SnapshotCacheEntry
            {
                Snapshot = snap, Identity = disk.Identity, Binding = binding,
                CapturedAtMs = disk.CapturedAtMs, CachedRuntimeIds = disk.RuntimeIds,
                ElementsByRef = snap.Elements.ToDictionary(e => e.RefId, StringComparer.OrdinalIgnoreCase),
                LiveUiaByRef = new(StringComparer.OrdinalIgnoreCase),
                SourceBaseBoundsAtCapture = baseBounds,
                CropOffsetFromBaseX = cropOffX,
                CropOffsetFromBaseY = cropOffY,
                SourceMonitorIndex = sourceMonitorIndex,
                DesktopSourceMetadataMissing = desktopMetaMissing,
                ExactScaleToScreenX = exactScaleX,
                ExactScaleToScreenY = exactScaleY
            });
            _activeTargetBinding = binding;
        }
        catch { /* Corrupt or legacy cache: do not use it. */ }
    }

    private bool TryResolveLiveUia(SnapshotCacheEntry ctx, UiElementInfo info, out AutomationElement? element)
    {
        element = null;
        if (!string.Equals(info.Source, "uia", StringComparison.OrdinalIgnoreCase)) return true;
        if (ctx.CachedRuntimeIds == null && !Uia.UsesNativeReferences) return true;
        if (ctx.Binding == null || ctx.Identity == null || Windows.ReadIdentity(ctx.Binding.Hwnd) != ctx.Identity)
            return false;

        try
        {
            // A desktop hit-test can point at an unrelated occluding window. Search
            // only the original subtree by opaque RuntimeId, then check the provider.
            element = Task.Run(() =>
            {
                if (!ctx.LiveUiaByRef.TryGetValue(info.RefId, out var live))
                {
                    if (ctx.CachedRuntimeIds == null ||
                        !ctx.CachedRuntimeIds.TryGetValue(info.RefId, out var id) || id is not { Length: > 0 })
                        return null;
                    var nativeRoot = BackgroundUia.OpenRoot(ctx.Binding.Hwnd);
                    var root = AutomationElement.FromHandle(ctx.Binding.Hwnd);
                    var matches = root.FindAll(TreeScope.Subtree, new PropertyCondition(AutomationElement.RuntimeIdProperty, id));
                    GC.KeepAlive(nativeRoot);
                    if (matches.Count != 1) return null;
                    live = matches[0];
                    if (!id.AsSpan().SequenceEqual(live.GetRuntimeId())) return null;
                    BackgroundUia.MarkObserved(live, ctx.Binding.Hwnd);
                }

                var current = live.Current;
                if (current.ProcessId != ctx.Binding.ProcessId ||
                    current.ControlType?.ProgrammaticName != "ControlType." + info.ControlType ||
                    (!string.IsNullOrEmpty(info.AutomationId) && current.AutomationId?.Trim() != info.AutomationId))
                    return null;
                string name = current.Name?.Trim() ?? "";
                if (name.Length > 72) name = name[..72] + "...";
                if (name != info.Name) return null;
                return live;
            }).GetAwaiter().GetResult();
            return element != null;
        }
        catch { return false; }
    }
}
