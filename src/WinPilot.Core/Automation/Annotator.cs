using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using WinPilot.Core.Models;
using WinPilot.Core.Native;

namespace WinPilot.Core.Automation;

public sealed class RenderedImage
{
    public required byte[] Bytes { get; init; }
    public required string MimeType { get; init; }
    public int Width { get; init; }
    public int Height { get; init; }
    public double ScaleToScreenX { get; init; }
    public double ScaleToScreenY { get; init; }
}

public sealed class Annotator
{
    private static readonly Pen GridPen = Freeze(new Pen(Freeze(new SolidColorBrush(Color.FromArgb(45, 130, 180, 255))), 1.0));
    private static readonly Brush TickBg = Freeze(new SolidColorBrush(Color.FromArgb(165, 16, 18, 28)));
    private static readonly Brush TickFg = Freeze(new SolidColorBrush(Color.FromArgb(230, 210, 230, 255)));
    private static readonly Typeface RulerTypeface = new(new FontFamily("Consolas, Segoe UI"), FontStyles.Normal, FontWeights.SemiBold, FontStretches.Normal);

    private static readonly Pen UiaPen = Freeze(new Pen(Freeze(new SolidColorBrush(Color.FromArgb(215, 66, 165, 245))), 1.5));
    private static readonly Brush UiaTagBg = Freeze(new SolidColorBrush(Color.FromArgb(230, 24, 90, 219)));
    private static readonly Pen OcrPen = Freeze(new Pen(Freeze(new SolidColorBrush(Color.FromArgb(215, 255, 167, 38))), 1.5));
    private static readonly Brush OcrTagBg = Freeze(new SolidColorBrush(Color.FromArgb(230, 216, 104, 16)));
    private static readonly Pen DisabledPen = Freeze(new Pen(Freeze(new SolidColorBrush(Color.FromArgb(140, 150, 150, 160))), 1.0));
    private static readonly Typeface TagTypeface = new(new FontFamily("Consolas, Segoe UI"), FontStyles.Normal, FontWeights.Bold, FontStretches.Normal);

    private static T Freeze<T>(T obj) where T : Freezable
    {
        if (obj.CanFreeze) obj.Freeze();
        return obj;
    }

    public RenderedImage Render(
        CaptureFrame frame,
        IReadOnlyList<UiElementInfo> elements,
        bool annotate,
        bool showGrid,
        int maxEdge = 1440,
        string format = "jpeg",
        int quality = 82)
    {
        return StaRunner.Run(() => RenderOnSta(frame, elements, annotate, showGrid, maxEdge, format, quality));
    }

    private static RenderedImage RenderOnSta(
        CaptureFrame frame,
        IReadOnlyList<UiElementInfo> elements,
        bool annotate,
        bool showGrid,
        int maxEdge,
        string format,
        int quality)
    {
        int srcW = frame.RawWidth;
        int srcH = frame.RawHeight;
        double scale = 1.0;
        if (maxEdge > 0 && Math.Max(srcW, srcH) > maxEdge)
        {
            scale = (double)maxEdge / Math.Max(srcW, srcH);
        }

        int dstW = Math.Max(1, (int)Math.Round(srcW * scale));
        int dstH = Math.Max(1, (int)Math.Round(srcH * scale));
        double scaleToScreenX = (double)srcW / dstW;
        double scaleToScreenY = (double)srcH / dstH;

        var visual = new DrawingVisual();
        using (var dc = visual.RenderOpen())
        {
            dc.DrawImage(frame.Bitmap, new Rect(0, 0, dstW, dstH));

            if (showGrid)
            {
                DrawCoordinateRuler(dc, dstW, dstH);
            }

            if (annotate && elements.Count > 0)
            {
                DrawElementMarks(dc, elements, dstW, dstH, scale);
            }
        }

        var rtb = new RenderTargetBitmap(dstW, dstH, 96, 96, PixelFormats.Pbgra32);
        rtb.Render(visual);
        rtb.Freeze();

        bool isPng = string.Equals(format, "png", StringComparison.OrdinalIgnoreCase);
        BitmapEncoder encoder = isPng
            ? new PngBitmapEncoder()
            : new JpegBitmapEncoder { QualityLevel = Math.Clamp(quality, 40, 98) };

        encoder.Frames.Add(BitmapFrame.Create(rtb));
        using var ms = new MemoryStream();
        encoder.Save(ms);

        return new RenderedImage
        {
            Bytes = ms.ToArray(),
            MimeType = isPng ? "image/png" : "image/jpeg",
            Width = dstW,
            Height = dstH,
            ScaleToScreenX = scaleToScreenX,
            ScaleToScreenY = scaleToScreenY
        };
    }

    private static void DrawCoordinateRuler(DrawingContext dc, int width, int height)
    {
        int step = Math.Max(width, height) >= 1000 ? 200 : 100;

        for (int x = step; x < width; x += step)
        {
            dc.DrawLine(GridPen, new Point(x, 0), new Point(x, height));
            var ft = new FormattedText(x.ToString(CultureInfo.InvariantCulture), CultureInfo.InvariantCulture,
                FlowDirection.LeftToRight, RulerTypeface, 10, TickFg, 1.0);
            var pill = new Rect(x + 2, 2, ft.Width + 6, ft.Height + 2);
            dc.DrawRoundedRectangle(TickBg, null, pill, 3, 3);
            dc.DrawText(ft, new Point(x + 5, 3));
        }

        for (int y = step; y < height; y += step)
        {
            dc.DrawLine(GridPen, new Point(0, y), new Point(width, y));
            var ft = new FormattedText(y.ToString(CultureInfo.InvariantCulture), CultureInfo.InvariantCulture,
                FlowDirection.LeftToRight, RulerTypeface, 10, TickFg, 1.0);
            var pill = new Rect(2, y + 2, ft.Width + 6, ft.Height + 2);
            dc.DrawRoundedRectangle(TickBg, null, pill, 3, 3);
            dc.DrawText(ft, new Point(5, y + 3));
        }
    }

    private static void DrawElementMarks(DrawingContext dc, IReadOnlyList<UiElementInfo> elements, int dstW, int dstH, double scale)
    {
        var tagFg = Brushes.White;

        // Track drawn tag pills to reduce label collisions
        var usedTagRects = new List<Rect>(elements.Count);

        foreach (var el in elements)
        {
            if (!el.IsInteractive && el.Source == "uia") continue;

            double x = el.BoundsLocal.X * scale;
            double y = el.BoundsLocal.Y * scale;
            double w = Math.Max(4, el.BoundsLocal.Width * scale);
            double h = Math.Max(4, el.BoundsLocal.Height * scale);

            if (x >= dstW || y >= dstH || x + w <= 0 || y + h <= 0) continue;

            var box = new Rect(
                Math.Clamp(x, 0, dstW - 1),
                Math.Clamp(y, 0, dstH - 1),
                Math.Min(w, dstW - Math.Clamp(x, 0, dstW - 1)),
                Math.Min(h, dstH - Math.Clamp(y, 0, dstH - 1)));

            bool isOcr = el.Source == "ocr";
            Pen pen = !el.IsEnabled ? DisabledPen : (isOcr ? OcrPen : UiaPen);
            Brush bg = isOcr ? OcrTagBg : UiaTagBg;

            dc.DrawRoundedRectangle(null, pen, box, 2, 2);

            var ft = new FormattedText(el.RefId, CultureInfo.InvariantCulture,
                FlowDirection.LeftToRight, TagTypeface, 10, tagFg, 1.0);

            double tagW = ft.Width + 6;
            double tagH = ft.Height + 2;
            double tagX = Math.Clamp(box.X, 0, Math.Max(0, dstW - tagW));
            double tagY = box.Y - tagH >= 0 ? box.Y - tagH : Math.Clamp(box.Y, 0, Math.Max(0, dstH - tagH));

            var tagRect = new Rect(tagX, tagY, tagW, tagH);
            if (usedTagRects.Any(r => r.IntersectsWith(tagRect)))
            {
                // Try right corner of box if top-left overlaps
                double altX = Math.Clamp(box.Right - tagW, 0, Math.Max(0, dstW - tagW));
                var altRect = new Rect(altX, tagY, tagW, tagH);
                if (!usedTagRects.Any(r => r.IntersectsWith(altRect)))
                {
                    tagRect = altRect;
                }
            }
            usedTagRects.Add(tagRect);

            dc.DrawRoundedRectangle(bg, null, tagRect, 3, 3);
            dc.DrawText(ft, new Point(tagRect.X + 3, tagRect.Y + 1));
        }
    }
}
