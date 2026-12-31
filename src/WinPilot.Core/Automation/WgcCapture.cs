using System.Runtime.InteropServices;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Windows.Foundation.Metadata;
using Windows.Graphics.Capture;
using Windows.Graphics.DirectX;
using Windows.Graphics.DirectX.Direct3D11;
using Windows.Graphics.Imaging;
using WinPilot.Core.Models;
using WinPilot.Core.Native;
using WinRT;

namespace WinPilot.Core.Automation;

/// <summary>
/// Native Windows.Graphics.Capture (WGC) single-frame GPU window capture.
/// Captures DirectX / OpenGL / Vulkan / Unity / hardware-accelerated Chromium/Qt windows cleanly
/// even when covered by other windows, using WinRT SoftwareBitmap.CreateCopyFromSurfaceAsync.
/// </summary>
public sealed class WgcCapture : IDisposable
{
    private static readonly Guid IidDxgiDevice = new("54EC77FA-1377-44E6-8C32-88FD5F44C84C");
    private static readonly Guid IidGraphicsCaptureItem = new("79C3F95B-31F7-4EC2-A464-632EF5D30760");

    private const int D3D_DRIVER_TYPE_HARDWARE = 1;
    private const int D3D_DRIVER_TYPE_WARP = 5;
    private const uint D3D11_CREATE_DEVICE_BGRA_SUPPORT = 0x20;
    private const uint D3D11_SDK_VERSION = 7;

    private readonly object _deviceLock = new();
    private IntPtr _d3dDevicePtr;
    private IntPtr _d3dContextPtr;
    private IDirect3DDevice? _winrtDevice;

    [ComImport]
    [System.Runtime.InteropServices.Guid("3628E81B-3CAC-4C60-B7F4-23CE0E0C3356")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IGraphicsCaptureItemInterop
    {
        [PreserveSig]
        int CreateForWindow(IntPtr window, ref Guid iid, out IntPtr result);

        [PreserveSig]
        int CreateForMonitor(IntPtr monitor, ref Guid iid, out IntPtr result);
    }

    [ComImport]
    [System.Runtime.InteropServices.Guid("F2CDD966-22AE-5EA1-9596-39289448C705")]
    [InterfaceType(ComInterfaceType.InterfaceIsIInspectable)]
    private interface IGraphicsCaptureSession3
    {
        [PreserveSig]
        int get_IsBorderRequired([MarshalAs(UnmanagedType.U1)] out bool value);

        [PreserveSig]
        int put_IsBorderRequired([MarshalAs(UnmanagedType.U1)] bool value);
    }

    [DllImport("d3d11.dll", ExactSpelling = true)]
    private static extern int D3D11CreateDevice(
        IntPtr pAdapter,
        int driverType,
        IntPtr software,
        uint flags,
        IntPtr pFeatureLevels,
        uint featureLevels,
        uint sdkVersion,
        out IntPtr ppDevice,
        out int pFeatureLevel,
        out IntPtr ppImmediateContext);

    [DllImport("d3d11.dll", ExactSpelling = true)]
    private static extern int CreateDirect3D11DeviceFromDXGIDevice(
        IntPtr dxgiDevice,
        out IntPtr graphicsDevice);

    public bool IsSupported
    {
        get
        {
            try { return GraphicsCaptureSession.IsSupported(); }
            catch { return false; }
        }
    }

    public CaptureFrame? TryCaptureWindow(IntPtr hWnd, int timeoutMs = 900)
    {
        if (hWnd == IntPtr.Zero || !Win32.IsWindow(hWnd) || Win32.IsIconic(hWnd))
            return null;

        try
        {
            if (!IsSupported) return null;
            var device = EnsureDevice();
            if (device == null) return null;

            GraphicsCaptureItem? item = CreateItemForWindow(hWnd);
            if (item == null || item.Size.Width <= 0 || item.Size.Height <= 0)
                return null;

            var winRect = Win32.GetAccurateWindowRect(hWnd);
            Win32.GetWindowRect(hWnd, out var rawRect);

            using var pool = Direct3D11CaptureFramePool.CreateFreeThreaded(
                device,
                DirectXPixelFormat.B8G8R8A8UIntNormalized,
                1,
                item.Size);

            using var session = pool.CreateCaptureSession(item);
            TryDisableYellowBorderAndCursor(session);

            byte[]? capturedBgra = null;
            int capW = 0, capH = 0;
            using var frameReady = new ManualResetEventSlim(false);

            pool.FrameArrived += (sender, _) =>
            {
                if (frameReady.IsSet) return;
                try
                {
                    using var frame = sender.TryGetNextFrame();
                    if (frame?.Surface == null) return;

                    using var rawSb = SoftwareBitmap.CreateCopyFromSurfaceAsync(frame.Surface).AsTask().GetAwaiter().GetResult();
                    using var bgraSb = rawSb.BitmapPixelFormat == BitmapPixelFormat.Bgra8
                        ? rawSb
                        : SoftwareBitmap.Convert(rawSb, BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied);

                    int w = bgraSb.PixelWidth;
                    int h = bgraSb.PixelHeight;
                    if (w <= 0 || h <= 0) return;

                    byte[] buf = new byte[w * h * 4];
                    bgraSb.CopyToBuffer(buf.AsBuffer());
                    // Force opaque alpha
                    for (int i = 3; i < buf.Length; i += 4) buf[i] = 255;

                    capturedBgra = buf;
                    capW = w;
                    capH = h;
                    frameReady.Set();
                }
                catch
                {
                    frameReady.Set();
                }
            };

            session.StartCapture();
            bool gotFrame = frameReady.Wait(timeoutMs);

            if (!gotFrame || capturedBgra == null || capW <= 0 || capH <= 0)
                return null;

            // Crop invisible DWM frame shadow if WGC captured full GetWindowRect bounds
            int cropX = 0, cropY = 0, cropW = capW, cropH = capH;
            if (winRect.Width > 0 && winRect.Height > 0 && rawRect.Width > 0 && rawRect.Height > 0 &&
                Math.Abs(capW - rawRect.Width) <= 4 && Math.Abs(capH - rawRect.Height) <= 4 &&
                (winRect.Width < capW || winRect.Height < capH))
            {
                cropX = Math.Clamp(winRect.Left - rawRect.Left, 0, Math.Max(0, capW - 1));
                cropY = Math.Clamp(winRect.Top - rawRect.Top, 0, Math.Max(0, capH - 1));
                cropW = Math.Clamp(winRect.Width, 1, capW - cropX);
                cropH = Math.Clamp(winRect.Height, 1, capH - cropY);
                capturedBgra = ScreenCapture.CropBgra(capturedBgra, capW, capH, cropX, cropY, cropW, cropH);
            }

            var bounds = (winRect.Width > 0 && winRect.Height > 0)
                ? new RectBox(winRect.Left, winRect.Top, cropW, cropH)
                : new RectBox(rawRect.Left, rawRect.Top, cropW, cropH);

            var bmp = BitmapSource.Create(cropW, cropH, 96, 96, PixelFormats.Bgra32, null, capturedBgra, cropW * 4);
            bmp.Freeze();

            return new CaptureFrame
            {
                Bitmap = bmp,
                BoundsScreen = bounds,
                Method = "wgc",
                RawBgra = capturedBgra,
                RawWidth = cropW,
                RawHeight = cropH
            };
        }
        catch
        {
            return null;
        }
    }

    private IDirect3DDevice? EnsureDevice()
    {
        lock (_deviceLock)
        {
            if (_winrtDevice != null) return _winrtDevice;

            int hr = D3D11CreateDevice(
                IntPtr.Zero,
                D3D_DRIVER_TYPE_HARDWARE,
                IntPtr.Zero,
                D3D11_CREATE_DEVICE_BGRA_SUPPORT,
                IntPtr.Zero, 0,
                D3D11_SDK_VERSION,
                out _d3dDevicePtr,
                out _,
                out _d3dContextPtr);

            if (hr < 0 || _d3dDevicePtr == IntPtr.Zero)
            {
                hr = D3D11CreateDevice(
                    IntPtr.Zero,
                    D3D_DRIVER_TYPE_WARP,
                    IntPtr.Zero,
                    D3D11_CREATE_DEVICE_BGRA_SUPPORT,
                    IntPtr.Zero, 0,
                    D3D11_SDK_VERSION,
                    out _d3dDevicePtr,
                    out _,
                    out _d3dContextPtr);
                if (hr < 0 || _d3dDevicePtr == IntPtr.Zero) return null;
            }

            Guid dxgiIid = IidDxgiDevice;
            int qiHr = Marshal.QueryInterface(_d3dDevicePtr, in dxgiIid, out IntPtr dxgiDevicePtr);
            if (qiHr < 0 || dxgiDevicePtr == IntPtr.Zero) return null;

            try
            {
                int wrapHr = CreateDirect3D11DeviceFromDXGIDevice(dxgiDevicePtr, out IntPtr inspectablePtr);
                if (wrapHr < 0 || inspectablePtr == IntPtr.Zero) return null;
                try
                {
                    _winrtDevice = MarshalInterface<IDirect3DDevice>.FromAbi(inspectablePtr);
                    return _winrtDevice;
                }
                finally
                {
                    Marshal.Release(inspectablePtr);
                }
            }
            finally
            {
                Marshal.Release(dxgiDevicePtr);
            }
        }
    }

    private static GraphicsCaptureItem? CreateItemForWindow(IntPtr hWnd)
    {
        var interop = GraphicsCaptureItem.As<IGraphicsCaptureItemInterop>();
        Guid itemIid = IidGraphicsCaptureItem;
        int hr = interop.CreateForWindow(hWnd, ref itemIid, out IntPtr itemPtr);
        if (hr < 0 || itemPtr == IntPtr.Zero) return null;
        try
        {
            return MarshalInterface<GraphicsCaptureItem>.FromAbi(itemPtr);
        }
        finally
        {
            Marshal.Release(itemPtr);
        }
    }

    private static void TryDisableYellowBorderAndCursor(GraphicsCaptureSession session)
    {
        try
        {
            if (ApiInformation.IsPropertyPresent("Windows.Graphics.Capture.GraphicsCaptureSession", "IsCursorCaptureEnabled"))
                session.IsCursorCaptureEnabled = false;
        }
        catch { }

        try
        {
            if (ApiInformation.IsPropertyPresent("Windows.Graphics.Capture.GraphicsCaptureSession", "IsBorderRequired"))
            {
                var session3 = session.As<IGraphicsCaptureSession3>();
                session3.put_IsBorderRequired(false);
            }
        }
        catch { }
    }

    public void Dispose()
    {
        lock (_deviceLock)
        {
            _winrtDevice?.Dispose();
            _winrtDevice = null;
            if (_d3dContextPtr != IntPtr.Zero) { Marshal.Release(_d3dContextPtr); _d3dContextPtr = IntPtr.Zero; }
            if (_d3dDevicePtr != IntPtr.Zero) { Marshal.Release(_d3dDevicePtr); _d3dDevicePtr = IntPtr.Zero; }
        }
    }
}
