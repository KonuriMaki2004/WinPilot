using WinPilot.Core.Models;

namespace WinPilot.Core.Automation;

public enum ElementDisposition
{
    Skip,
    Informative,
    Interactive
}

public readonly record struct UiaNodeCandidate(
    string ControlTypeName,
    string Name,
    string AutomationId,
    string Value,
    RectBox ScreenBox,
    RectBox CaptureBounds,
    bool HasChildren,
    bool IsOffscreen,
    IReadOnlyList<string> Patterns,
    int Depth,
    bool IsQtWindow);

/// <summary>
/// Principled cross-framework UIA node classifier that filters out passive layout wrappers,
/// Qt5/Qt6 dummy-Invoke QWidget containers/labels, splitter thumbs, and punctuation fragments
/// while preserving all real interactive controls.
/// </summary>
public static class UiaFilter
{
    private static readonly HashSet<string> AlwaysInteractiveTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        "Button", "Edit", "CheckBox", "RadioButton", "ComboBox",
        "ListItem", "MenuItem", "TabItem", "TreeItem", "Hyperlink",
        "Slider", "Spinner", "SplitButton", "DataItem"
    };

    private static readonly HashSet<string> StructuralContainerTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        "Group", "Pane", "Custom", "Window", "Document"
    };

    private static readonly HashSet<string> ChromeBarTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        "ToolBar", "MenuBar", "TitleBar", "StatusBar"
    };

    private static readonly HashSet<string> CollectionContainerTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        "List", "Tree", "Table", "Tab"
    };

    private static readonly HashSet<string> StrongInteractivePatterns = new(StringComparer.OrdinalIgnoreCase)
    {
        "Toggle", "Select", "Expand", "Range"
    };

    public static ElementDisposition Classify(in UiaNodeCandidate c)
    {
        if (c.Depth <= 0 || c.IsOffscreen) return ElementDisposition.Skip;
        if (c.ScreenBox.Width < 4 || c.ScreenBox.Height < 4) return ElementDisposition.Skip;

        // Must overlap capture region
        if (c.ScreenBox.Right <= c.CaptureBounds.X || c.ScreenBox.X >= c.CaptureBounds.Right ||
            c.ScreenBox.Bottom <= c.CaptureBounds.Y || c.ScreenBox.Y >= c.CaptureBounds.Bottom)
        {
            return ElementDisposition.Skip;
        }

        string ct = c.ControlTypeName;
        bool hasName = !string.IsNullOrWhiteSpace(c.Name);
        bool hasAutoId = !string.IsNullOrWhiteSpace(c.AutomationId);
        bool hasValue = !string.IsNullOrWhiteSpace(c.Value);

        if (ct.Equals("Separator", StringComparison.OrdinalIgnoreCase) ||
            ct.Equals("ScrollBar", StringComparison.OrdinalIgnoreCase))
        {
            return ElementDisposition.Skip;
        }

        // Unnamed Thumb nodes (Qt QSplitterHandle / QSizeGrip / scrollbar thumbs) are layout noise,
        // even when Qt populates an internal AutomationId on them.
        if (ct.Equals("Thumb", StringComparison.OrdinalIgnoreCase))
        {
            return hasName ? ElementDisposition.Interactive : ElementDisposition.Skip;
        }

        // Real interactive widget types are ALWAYS interactive (even when Name is empty, e.g. Qt QLineEdit / QComboBox).
        // Exception: multi-column Qt QTreeWidget emits empty TreeItem/ListItem cells for blank columns; skip them when both Name and Value are empty.
        if (AlwaysInteractiveTypes.Contains(ct))
        {
            if ((ct.Equals("TreeItem", StringComparison.OrdinalIgnoreCase) ||
                 ct.Equals("ListItem", StringComparison.OrdinalIgnoreCase)) &&
                !hasName && !hasValue)
            {
                return ElementDisposition.Skip;
            }
            return ElementDisposition.Interactive;
        }

        // Column headers: leaf headers with text are clickable sort controls; container Header bars are skipped.
        if (ct.Equals("HeaderItem", StringComparison.OrdinalIgnoreCase))
        {
            return hasName ? ElementDisposition.Interactive : ElementDisposition.Skip;
        }
        if (ct.Equals("Header", StringComparison.OrdinalIgnoreCase))
        {
            if (c.HasChildren) return ElementDisposition.Skip;
            return hasName ? ElementDisposition.Interactive : ElementDisposition.Skip;
        }

        // Static text labels are NEVER interactive (even when Qt6 attaches InvokePattern to QLabel).
        if (ct.Equals("Text", StringComparison.OrdinalIgnoreCase))
        {
            return IsMeaningfulText(c.Name) ? ElementDisposition.Informative : ElementDisposition.Skip;
        }

        // Window chrome bars (ToolBar, MenuBar, TitleBar, StatusBar): never draw interactive boxes over them.
        if (ChromeBarTypes.Contains(ct))
        {
            if ((ct.Equals("StatusBar", StringComparison.OrdinalIgnoreCase) ||
                 ct.Equals("TitleBar", StringComparison.OrdinalIgnoreCase)) &&
                IsMeaningfulText(c.Name))
            {
                return ElementDisposition.Informative;
            }
            return ElementDisposition.Skip;
        }

        // Collection containers (List, Tree, Table, Tab): skip when populated; keep empty named/scrollable containers as informative.
        if (CollectionContainerTypes.Contains(ct))
        {
            if (c.HasChildren) return ElementDisposition.Skip;
            bool isGiant = IsOversized(c.ScreenBox, c.CaptureBounds, 0.85);
            if (!isGiant && (hasName || c.Patterns.Contains("Scroll")))
                return ElementDisposition.Informative;
            return ElementDisposition.Skip;
        }

        // Structural layout wrappers (Group, Pane, Custom, Window, Document):
        // Parent wrappers with children are NEVER interactive targets (children will be inspected directly).
        if (StructuralContainerTypes.Contains(ct))
        {
            if (c.HasChildren) return ElementDisposition.Skip;
            if (IsOversized(c.ScreenBox, c.CaptureBounds, 0.75)) return ElementDisposition.Skip;
            if (!hasName && !hasAutoId && !hasValue) return ElementDisposition.Skip;

            bool hasStrongPattern = c.Patterns.Any(p => StrongInteractivePatterns.Contains(p));
            if (hasStrongPattern) return ElementDisposition.Interactive;

            // Qt5/Qt6 attaches bogus Invoke+Value to every passive QWidget/QFrame/QSpacer leaf.
            if (c.IsQtWindow)
            {
                return IsMeaningfulText(c.Name) ? ElementDisposition.Informative : ElementDisposition.Skip;
            }

            // Non-Qt custom clickable leaf widget (e.g. WPF/Electron custom control with Invoke + reasonable clickable bounds)
            bool looksClickableLeaf = c.Patterns.Contains("Invoke") && hasName
                && c.ScreenBox.Width <= 420 && c.ScreenBox.Height <= 140;
            if (looksClickableLeaf) return ElementDisposition.Interactive;

            return IsMeaningfulText(c.Name) ? ElementDisposition.Informative : ElementDisposition.Skip;
        }

        if (ct.Equals("Image", StringComparison.OrdinalIgnoreCase))
        {
            return (!c.IsQtWindow && hasName && c.Patterns.Contains("Invoke"))
                ? ElementDisposition.Interactive
                : ElementDisposition.Skip;
        }

        // Fallback for uncommon control types
        if (c.Patterns.Any(p => StrongInteractivePatterns.Contains(p)))
            return ElementDisposition.Interactive;

        return IsMeaningfulText(c.Name) ? ElementDisposition.Informative : ElementDisposition.Skip;
    }

    public static bool IsMeaningfulText(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return false;
        string t = text.Trim();
        if (t.Length == 1)
        {
            char ch = t[0];
            // Drop single-char punctuation/separator noise like "·", "—", "|", "%", ":", "/"
            if (!char.IsLetterOrDigit(ch)) return false;
        }
        return true;
    }

    private static bool IsOversized(RectBox box, RectBox capture, double ratio)
    {
        return box.Width > capture.Width * ratio && box.Height > capture.Height * ratio;
    }
}
