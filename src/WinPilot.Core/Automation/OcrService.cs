using System.Runtime.InteropServices.WindowsRuntime;
using Windows.Globalization;
using Windows.Graphics.Imaging;
using Windows.Media.Ocr;
using WinPilot.Core.Models;

namespace WinPilot.Core.Automation;

public sealed class OcrService
{
    public async Task<(List<UiElementInfo> elements, string note)> RecognizeAsync(
        CaptureFrame frame,
        IReadOnlyList<UiElementInfo> existingUiaElements,
        int maxItems = 60,
        string? query = null)
    {
        var results = new List<UiElementInfo>();

        OcrEngine? engine = CreateBestEngine(out string langUsed);
        if (engine == null)
        {
            return (results, "Windows OCR engine unavailable (no installed OCR language pack).");
        }

        try
        {
            using var softwareBitmap = new SoftwareBitmap(
                BitmapPixelFormat.Bgra8,
                frame.RawWidth,
                frame.RawHeight,
                BitmapAlphaMode.Premultiplied);

            softwareBitmap.CopyFromBuffer(frame.RawBgra.AsBuffer());

            var ocrResult = await engine.RecognizeAsync(softwareBitmap);
            if (ocrResult == null || ocrResult.Lines.Count == 0)
            {
                return (results, $"OCR ({langUsed}): no text detected.");
            }

            int idx = 1;
            foreach (var line in ocrResult.Lines)
            {
                if (results.Count >= maxItems) break;
                string lineText = (line.Text ?? string.Empty).Trim();
                if (string.IsNullOrWhiteSpace(lineText)) continue;

                if (!string.IsNullOrWhiteSpace(query) &&
                    !lineText.Contains(query, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                // Compute union bounding box of words in the line
                double minX = double.MaxValue, minY = double.MaxValue;
                double maxX = 0, maxY = 0;
                foreach (var word in line.Words)
                {
                    var r = word.BoundingRect;
                    minX = Math.Min(minX, r.X);
                    minY = Math.Min(minY, r.Y);
                    maxX = Math.Max(maxX, r.X + r.Width);
                    maxY = Math.Max(maxY, r.Y + r.Height);
                }

                if (maxX <= minX || maxY <= minY) continue;

                var localBox = new RectBox(
                    (int)Math.Round(minX),
                    (int)Math.Round(minY),
                    Math.Max(4, (int)Math.Round(maxX - minX)),
                    Math.Max(4, (int)Math.Round(maxY - minY)));

                var screenBox = new RectBox(
                    frame.BoundsScreen.X + localBox.X,
                    frame.BoundsScreen.Y + localBox.Y,
                    localBox.Width,
                    localBox.Height);

                // Avoid duplicating items already tightly covered by a similarly-sized UIA control (never suppress against giant containers)
                bool overlapsExisting = existingUiaElements.Any(u =>
                    u.IsInteractive &&
                    !string.IsNullOrWhiteSpace(u.Name) &&
                    BoxesMatchTightly(u.BoundsLocal, localBox));

                if (overlapsExisting) continue;

                results.Add(new UiElementInfo
                {
                    RefId = $"o{idx++}",
                    Source = "ocr",
                    ControlType = "OcrText",
                    Name = lineText.Length > 100 ? lineText[..100] + "..." : lineText,
                    BoundsScreen = screenBox,
                    BoundsLocal = localBox,
                    IsEnabled = true,
                    IsInteractive = true
                });
            }

            return (results, $"OCR ({langUsed}): detected {results.Count} visual text targets.");
        }
        catch (Exception ex)
        {
            return (results, $"OCR error: {ex.Message}");
        }
    }

    private static OcrEngine? CreateBestEngine(out string langUsed)
    {
        langUsed = "none";
        try
        {
            var available = OcrEngine.AvailableRecognizerLanguages;
            if (available == null || available.Count == 0) return null;

            // Prefer Simplified Chinese (recognizes both Chinese and English well on Windows), then user profile, then English
            Language? zh = available.FirstOrDefault(l => l.LanguageTag.StartsWith("zh-Hans", StringComparison.OrdinalIgnoreCase));
            if (zh != null)
            {
                var eng = OcrEngine.TryCreateFromLanguage(zh);
                if (eng != null) { langUsed = zh.LanguageTag; return eng; }
            }

            var profileEngine = OcrEngine.TryCreateFromUserProfileLanguages();
            if (profileEngine != null)
            {
                langUsed = profileEngine.RecognizerLanguage.LanguageTag;
                return profileEngine;
            }

            var first = available[0];
            var fallback = OcrEngine.TryCreateFromLanguage(first);
            if (fallback != null)
            {
                langUsed = first.LanguageTag;
                return fallback;
            }
        }
        catch
        {
            // Ignore WinRT OCR initialization errors on unsupported SKUs
        }
        return null;
    }

    private static bool BoxesMatchTightly(RectBox uiaBox, RectBox ocrBox)
    {
        int ix1 = Math.Max(uiaBox.X, ocrBox.X);
        int iy1 = Math.Max(uiaBox.Y, ocrBox.Y);
        int ix2 = Math.Min(uiaBox.Right, ocrBox.Right);
        int iy2 = Math.Min(uiaBox.Bottom, ocrBox.Bottom);
        if (ix2 <= ix1 || iy2 <= iy1) return false;

        double interArea = (double)(ix2 - ix1) * (iy2 - iy1);
        double uiaArea = Math.Max(1.0, (double)uiaBox.Width * uiaBox.Height);
        double ocrArea = Math.Max(1.0, (double)ocrBox.Width * ocrBox.Height);
        // Never suppress OCR text simply because it sits inside a large container (>4x bigger)
        if (uiaArea > ocrArea * 4.5) return false;
        double unionArea = uiaArea + ocrArea - interArea;
        return interArea / Math.Max(1.0, unionArea) >= 0.4;
    }
}
