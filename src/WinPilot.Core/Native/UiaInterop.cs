using System.Runtime.InteropServices;
using System.Windows.Automation;

namespace WinPilot.Core.Native;

// Narrow COM projection of UIAutomationClient.h (WinSDK 10.0.26100).
// Gaps omit unused IUnknown method slots, so the package needs neither a
// machine-specific tlbimp output nor a new runtime dependency.
internal static class UiaInterop
{
    [ComImport, Guid("E22AD333-B25F-460C-83D0-0581107395C9")]
    internal class Client { }

    [ComImport, Guid("34723AFF-0C9D-49D0-9896-7AB52DF8CD8A"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IAutomation2
    {
        void _VtblGap1_3();
        IElement ElementFromHandle(nint hwnd);
        void _VtblGap2_16();
        ICondition CreatePropertyCondition(int propertyId, [MarshalAs(UnmanagedType.Struct)] object value);
        void _VtblGap3_34();
        int AutoSetFocus { get; set; }
        int ConnectionTimeout { get; set; }
        int TransactionTimeout { get; set; }
    }

    [ComImport, Guid("352FFBA8-0973-437C-A61F-F64CAFD81DF9"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface ICondition { }

    [ComImport, Guid("D22108AA-8AC5-49A5-837B-37BBB3D7591E"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IElement
    {
        void _VtblGap1_1(); // SetFocus
        [return: MarshalAs(UnmanagedType.SafeArray, SafeArraySubType = VarEnum.VT_I4)]
        int[] GetRuntimeId();
        IElement? FindFirst(TreeScope scope, ICondition condition);
        void _VtblGap2_10();
        [return: MarshalAs(UnmanagedType.IUnknown)]
        object? GetCurrentPattern(int id);
        void _VtblGap3_3();
        int CurrentProcessId { get; }
        int CurrentControlType { get; }
        void _VtblGap4_6();
        int CurrentIsEnabled { get; }
    }

    [ComImport, Guid("A94CD8B1-0844-4CD6-9D2D-640537AB39E9"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IValue
    {
        void SetValue([MarshalAs(UnmanagedType.BStr)] string value);
        string CurrentValue { [return: MarshalAs(UnmanagedType.BStr)] get; }
        int CurrentIsReadOnly { get; }
    }

    [ComImport, Guid("FB377FBE-8EA6-46D5-9C73-6499642D3059"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IInvoke { void Invoke(); }

    [ComImport, Guid("94CF8058-9B8D-4AB9-8BFD-4CD0A33C8C70"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IToggle { void Toggle(); }

    [ComImport, Guid("A8EFA66A-0FDA-421A-9194-38021F3578EA"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface ISelectionItem { void Select(); }

    [ComImport, Guid("619BE086-1F4E-4EE4-BAFA-210128738730"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IExpandCollapse
    {
        void Expand();
        void Collapse();
        ExpandCollapseState CurrentExpandCollapseState { get; }
    }

    [ComImport, Guid("88F4D42A-E881-459D-A77C-73BBBB7E02DC"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IScroll { void Scroll(ScrollAmount horizontal, ScrollAmount vertical); }
}
