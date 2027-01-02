using System.Runtime.InteropServices;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using WinPilot.Core.Models;
using WinPilot.Core.Native;

namespace WinPilot.Core.Automation;

public sealed class CaptureFrame
{
    public required BitmapSource Bitmap { get; init; }
    public required RectBox BoundsScreen { get; init; }
    public required string Method { get; init; } // "wgc" | "printwindow" | "screen_bitblt"
    public required byte[] RawBgra { get; init; }
    public int RawWidth { get; init; }
    public int RawHeight { get; init; }
    public long FrameSequence { get; init; }
    public long CapturedQpcTicks { get; init; } = System.Diagnostics.Stopwatch.GetTimestamp();
}

public sealed class ScreenCapture : ICaptureBackend, IDisposable
{
    private readonly WgcCapture _wgc = new();

    private static readonly HashSet<string> GpuPreferredProcesses = new(StringComparer.OrdinalIgnoreCase)
    {
        "Unity", "VRChat", "UnrealEditor", "blender", "MissionPlanner", "obs64", "QGroundControl"
    };

    public bool IsWgcSupported => _wgc.IsSupported;
    public WgcCaptureMetrics GetWgcMetrics() => _wgc.GetMetrics();

    public CaptureFrame CaptureWindow(IntPtr hWnd, string preferredMethod = "auto", string? processName = null)
        => CaptureWindow(hWnd, new CaptureRequestOptions(preferredMethod, processName));

    /// <summary>
    /// Captures a window cleanly even when covered in the background.
    /// - "auto": uses pooled WGC directly for known 3D/GPU apps; otherwise PrintWindow first, automatically upgrading to WGC if blank, then BitBlt fallback.
    /// - "wgc": forces Windows.Graphics.Capture session pool first (with freshness control: latest|fresh|after_action).
    /// - "printwindow": forces PrintWindow first.
    /// - "bitblt": forces screen-region BitBlt.
    /// </summary>
    public CaptureFrame CaptureWindow(IntPtr hWnd, CaptureRequestOptions options)
    {
        DpiHelper.EnsurePerMonitorDpiAwareness();
        var winRect = Win32.GetAccurateWindowRect(hWnd);
        if (winRect.Width <= 0 || winRect.Height <= 0)
        {
            throw new InvalidOperationException("Target window has empty bounds (it may be minimized).");
        }

        string mode = (options.PreferredMethod ?? "auto").ToLowerInvariant();
        if (mode == "bitblt")
        {
            if (options.WindowOnly) throw new InvalidOperationException("Screen capture is disabled.");
            return CaptureRegion(new RectBox(winRect.Left, winRect.Top, winRect.Width, winRect.Height));
        }

        bool preferWgcFirst = mode == "wgc"
            || (mode == "auto" && !string.IsNullOrEmpty(options.ProcessName) && GpuPreferredProcesses.Contains(options.ProcessName));

        if (preferWgcFirst)
        {
            var wgcFrame = _wgc.TryCaptureWindow(
                hWnd,
                timeoutMs: Math.Clamp(options.FreshnessTimeoutMs, 150, 1500),
                freshness: options.Freshness,
                afterQpcTicks: options.AfterQpcTicks,
                afterFrameSequence: options.AfterFrameSequence);
            if (wgcFrame != null && !IsFrameBlank(wgcFrame.RawBgra, wgcFrame.RawWidth, wgcFrame.RawHeight))
                return wgcFrame;

            var pwFallback = TryCapturePrintWindowFrame(hWnd, winRect);
            if (pwFallback != null) return pwFallback;
        }
        else
        {
            var pwFrame = TryCapturePrintWindowFrame(hWnd, winRect);
            if (pwFrame != null) return pwFrame;

            // PrintWindow returned blank (common on DirectX/OpenGL/Vulkan viewports) -> auto-upgrade to pooled WGC!
            var wgcFallback = _wgc.TryCaptureWindow(
                hWnd,
                timeoutMs: Math.Clamp(options.FreshnessTimeoutMs, 250, 1500),
                freshness: options.Freshness,
                afterQpcTicks: options.AfterQpcTicks,
                afterFrameSequence: options.AfterFrameSequence);
            if (wgcFallback != null && !IsFrameBlank(wgcFallback.RawBgra, wgcFallback.RawWidth, wgcFallback.RawHeight))
                return wgcFallback;
        }

        // Last resort: screen region BitBlt (HUD remains invisible via WDA_EXCLUDEFROMCAPTURE)
        if (options.WindowOnly) throw new InvalidOperationException("No valid window frame.");
        return CaptureRegion(new RectBox(winRect.Left, winRect.Top, winRect.Width, winRect.Height));
    }

    public CaptureFrame CaptureMonitor(int? monitorIndex = null)
    {
        DpiHelper.EnsurePerMonitorDpiAwareness();
        var monitors = DpiHelper.GetMonitors();
        MonitorInfoModel target;
        if (monitorIndex.HasValue && monitorIndex.Value >= 0 && monitorIndex.Value < monitors.Count)
        {
            target = monitors[monitorIndex.Value];
        }
        else
        {
            target = monitors.FirstOrDefault(m => m.IsPrimary) ?? new MonitorInfoModel
            {
                Index = 0,
                Bounds = DpiHelper.GetVirtualScreenBounds()
            };
        }
        return CaptureRegion(target.Bounds);
    }

    public CaptureFrame CaptureRegion(RectBox bounds)
    {
        DpiHelper.EnsurePerMonitorDpiAwareness();
        int w = Math.Max(1, bounds.Width);
        int h = Math.Max(1, bounds.Height);

        IntPtr screenDc = Win32.GetDC(IntPtr.Zero);
        IntPtr memDc = Win32.CreateCompatibleDC(screenDc);
        IntPtr hBitmap = Win32.CreateCompatibleBitmap(screenDc, w, h);
        IntPtr oldObj = Win32.SelectObject(memDc, hBitmap);
        try
        {
            Win32.BitBlt(memDc, 0, 0, w, h, screenDc, bounds.X, bounds.Y, Win32.SRCCOPY);
            byte[] bgra = ExtractBgraPixels(memDc, hBitmap, w, h);
            var bmp = CreateFrozenBitmap(bgra, w, h);
            return new CaptureFrame
            {
                Bitmap = bmp,
                BoundsScreen = bounds,
                Method = "screen_bitblt",
                RawBgra = bgra,
                RawWidth = w,
                RawHeight = h
            };
        }
        finally
        {
            Win32.SelectObject(memDc, oldObj);
            Win32.DeleteObject(hBitmap);
            Win32.DeleteDC(memDc);
            Win32.ReleaseDC(IntPtr.Zero, screenDc);
        }
    }

    public static CaptureFrame CropFrame(CaptureFrame src, RectBox localCrop)
    {
        int x = Math.Clamp(localCrop.X, 0, Math.Max(0, src.RawWidth - 1));
        int y = Math.Clamp(localCrop.Y, 0, Math.Max(0, src.RawHeight - 1));
        int w = Math.Clamp(localCrop.Width, 1, src.RawWidth - x);
        int h = Math.Clamp(localCrop.Height, 1, src.RawHeight - y);

        byte[] cropped = CropBgra(src.RawBgra, src.RawWidth, src.RawHeight, x, y, w, h);
        var bmp = CreateFrozenBitmap(cropped, w, h);
        return new CaptureFrame
        {
            Bitmap = bmp,
            BoundsScreen = new RectBox(src.BoundsScreen.X + x, src.BoundsScreen.Y + y, w, h),
            Method = src.Method,
            RawBgra = cropped,
            RawWidth = w,
            RawHeight = h,
            FrameSequence = src.FrameSequence,
            CapturedQpcTicks = src.CapturedQpcTicks
        };
    }

    /// <summary>
    /// Computes normalized mean absolute difference [0..1] between two captured frames for stability waiting.
    /// Uses exact full-frame comparison on small/medium frames and row-staggered sampling on large frames
    /// so periodic vertical/horizontal shifts never fall into a fixed-stride phase blindspot (V02).
    /// </summary>
    public static double ComputeFrameDiff(CaptureFrame a, CaptureFrame b)
    {
        if (a.RawWidth != b.RawWidth || a.RawHeight != b.RawHeight) return 1.0;
        int width = a.RawWidth;
        int height = a.RawHeight;
        if (width <= 0 || height <= 0) return 1.0;

        var ba = a.RawBgra;
        var bb = b.RawBgra;
        if (ba.Length != bb.Length || ba.Length == 0) return 1.0;

        long expectedBytes = (long)width * height * 4;
        if (ba.Length < expectedBytes)
        {
            long fallbackDiff = 0;
            long fallbackSamples = 0;
            for (int i = 0; i + 2 < ba.Length; i += 4)
            {
                fallbackDiff += Math.Abs(ba[i] - bb[i]) + Math.Abs(ba[i + 1] - bb[i + 1]) + Math.Abs(ba[i + 2] - bb[i + 2]);
                fallbackSamples += 3;
            }
            return fallbackSamples == 0 ? 0.0 : fallbackDiff / (fallbackSamples * 255.0);
        }

        long totalPixels = (long)width * height;
        int stepX = totalPixels <= 65_536 ? 1 : (totalPixels <= 2_500_000 ? 8 : 16);
        int rowStrideBytes = width * 4;
        int stepBytes = stepX * 4;

        ReadOnlySpan<byte> sa = ba;
        ReadOnlySpan<byte> sb = bb;
        long totalDiff = 0;
        long samples = 0;

        if (stepX == 1)
        {
            int len = (int)expectedBytes;
            for (int i = 0; i < len; i += 4)
            {
                totalDiff += Math.Abs(sa[i] - sb[i]) + Math.Abs(sa[i + 1] - sb[i + 1]) + Math.Abs(sa[i + 2] - sb[i + 2]);
            }
            samples = totalPixels * 3;
        }
        else
        {
            // Stagger start column per row with a multiplier coprime to stepX (gcd(5, 8) = 1, gcd(5, 16) = 1)
            // so every column and every row is sampled uniformly with zero phase blindspots.
            for (int y = 0; y < height; y++)
            {
                int rowStart = y * rowStrideBytes;
                int rowEnd = rowStart + rowStrideBytes;
                int startX = (int)(((uint)y * 5u) % (uint)stepX);
                for (int i = rowStart + startX * 4; i < rowEnd; i += stepBytes)
                {
                    totalDiff += Math.Abs(sa[i] - sb[i]) + Math.Abs(sa[i + 1] - sb[i + 1]) + Math.Abs(sa[i + 2] - sb[i + 2]);
                    samples += 3;
                }
            }
        }

        return samples == 0 ? 0.0 : totalDiff / (samples * 255.0);
    }

    private static CaptureFrame? TryCapturePrintWindowFrame(IntPtr hWnd, Win32.RECT winRect)
    {
        Win32.GetWindowRect(hWnd, out var rawRect);
        int rawW = Math.Max(1, rawRect.Width);
        int rawH = Math.Max(1, rawRect.Height);

        byte[]? pwBytes = TryPrintWindow(hWnd, rawW, rawH);
        if (pwBytes == null || IsFrameBlank(pwBytes, rawW, rawH)) return null;

        int cropX = Math.Clamp(winRect.Left - rawRect.Left, 0, Math.Max(0, rawW - 1));
        int cropY = Math.Clamp(winRect.Top - rawRect.Top, 0, Math.Max(0, rawH - 1));
        int cropW = Math.Clamp(winRect.Width, 1, rawW - cropX);
        int cropH = Math.Clamp(winRect.Height, 1, rawH - cropY);

        byte[] cropped = CropBgra(pwBytes, rawW, rawH, cropX, cropY, cropW, cropH);
        var bmp = CreateFrozenBitmap(cropped, cropW, cropH);
        return new CaptureFrame
        {
            Bitmap = bmp,
            BoundsScreen = new RectBox(winRect.Left, winRect.Top, cropW, cropH),
            Method = "printwindow",
            RawBgra = cropped,
            RawWidth = cropW,
            RawHeight = cropH
        };
    }

    private static byte[]? TryPrintWindow(IntPtr hWnd, int width, int height)
    {
        IntPtr screenDc = Win32.GetDC(IntPtr.Zero);
        IntPtr memDc = Win32.CreateCompatibleDC(screenDc);
        IntPtr hBitmap = Win32.CreateCompatibleBitmap(screenDc, width, height);
        IntPtr oldObj = Win32.SelectObject(memDc, hBitmap);
        try
        {
            bool ok = Win32.PrintWindow(hWnd, memDc, Win32.PW_RENDERFULLCONTENT);
            if (!ok) ok = Win32.PrintWindow(hWnd, memDc, 0);
            if (!ok) return null;
            return ExtractBgraPixels(memDc, hBitmap, width, height);
        }
        finally
        {
            Win32.SelectObject(memDc, oldObj);
            Win32.DeleteObject(hBitmap);
            Win32.DeleteDC(memDc);
            Win32.ReleaseDC(IntPtr.Zero, screenDc);
        }
    }

    private static byte[] ExtractBgraPixels(IntPtr hdc, IntPtr hBitmap, int width, int height)
    {
        var bmi = new Win32.BITMAPINFO
        {
            bmiHeader = new Win32.BITMAPINFOHEADER
            {
                biSize = (uint)Marshal.SizeOf<Win32.BITMAPINFOHEADER>(),
                biWidth = width,
                biHeight = -height,
                biPlanes = 1,
                biBitCount = 32,
                biCompression = 0
            }
        };
        byte[] buffer = new byte[width * height * 4];
        Win32.GetDIBits(hdc, hBitmap, 0, (uint)height, buffer, ref bmi, 0);
        for (int i = 3; i < buffer.Length; i += 4)
        {
            buffer[i] = 255;
        }
        return buffer;
    }

    internal static bool IsFrameBlank(byte[] bgra, int width, int height)
    {
        if (bgra.Length < 16) return true;
        int step = Math.Max(4, (bgra.Length / 4 / 200) * 4);
        int nonZero = 0;
        byte firstB = bgra[0], firstG = bgra[1], firstR = bgra[2];
        int differing = 0;

        for (int i = 0; i + 2 < bgra.Length; i += step)
        {
            byte b = bgra[i], g = bgra[i + 1], r = bgra[i + 2];
            if (b != 0 || g != 0 || r != 0) nonZero++;
            if (b != firstB || g != firstG || r != firstR) differing++;
        }
        return nonZero < 5 || differing < 3;
    }

    internal static byte[] CropBgra(byte[] src, int srcW, int srcH, int x, int y, int w, int h)
    {
        if (x == 0 && y == 0 && w == srcW && h == srcH) return src;
        byte[] dst = new byte[w * h * 4];
        int srcStride = srcW * 4;
        int dstStride = w * 4;
        for (int row = 0; row < h; row++)
        {
            Buffer.BlockCopy(src, (y + row) * srcStride + x * 4, dst, row * dstStride, dstStride);
        }
        return dst;
    }

    private static BitmapSource CreateFrozenBitmap(byte[] bgra, int width, int height)
    {
        var bmp = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgra32, null, bgra, width * 4);
        bmp.Freeze();
        return bmp;
    }

    public void Dispose()
    {
        _wgc.Dispose();
    }
}
