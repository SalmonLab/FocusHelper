using System.Runtime.InteropServices;
using System.Text;

internal static class Native
{
    internal delegate nint Hook(int code, nint message, nint data);
    internal delegate bool EnumWindow(nint window, nint data);

    [StructLayout(LayoutKind.Sequential)]
    internal struct ScreenPoint { public int X, Y; }

    [StructLayout(LayoutKind.Sequential)]
    internal struct Rect
    {
        public int Left, Top, Right, Bottom;
        public readonly Rectangle Bounds => Rectangle.FromLTRB(Left, Top, Right, Bottom);
    }

    [DllImport("user32.dll", SetLastError = true)]
    internal static extern nint SetWindowsHookEx(int id, Hook callback, nint module, uint thread);
    [DllImport("user32.dll")] internal static extern bool UnhookWindowsHookEx(nint hook);
    [DllImport("user32.dll")] internal static extern nint CallNextHookEx(nint hook, int code, nint message, nint data);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    internal static extern nint GetModuleHandle(string? module);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(nint window, out int process);
    [DllImport("user32.dll")] internal static extern nint GetForegroundWindow();
    [DllImport("user32.dll")] private static extern bool GetGUIThreadInfo(uint thread, ref GuiThreadInfo info);
    [DllImport("user32.dll")] internal static extern short GetAsyncKeyState(int key);

    [StructLayout(LayoutKind.Sequential)]
    private struct GuiThreadInfo
    {
        public uint Size, Flags;
        public nint Active, Focus, Capture, MenuOwner, MoveSize, Caret;
        public Rect CaretBounds;
    }

    internal static bool DocumentHasKeyboardFocus(nint pane)
    {
        var info = new GuiThreadInfo { Size = (uint)Marshal.SizeOf<GuiThreadInfo>() };
        return GetGUIThreadInfo(0, ref info) && (info.Focus == pane || IsChild(pane, info.Focus));
    }
    [DllImport("user32.dll")] internal static extern bool IsWindowVisible(nint window);
    [DllImport("user32.dll")] internal static extern bool IsChild(nint parent, nint child);
    [DllImport("user32.dll")] internal static extern nint GetParent(nint window);
    [DllImport("user32.dll")] internal static extern nint WindowFromPoint(ScreenPoint point);
    [DllImport("user32.dll")] internal static extern bool GetClientRect(nint window, out Rect rect);
    [DllImport("user32.dll")] internal static extern bool ClientToScreen(nint window, ref ScreenPoint point);
    [DllImport("user32.dll")] internal static extern bool EnumChildWindows(nint parent, EnumWindow callback, nint data);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassName(nint window, StringBuilder name, int capacity);
    [DllImport("oleacc.dll")]
    private static extern int AccessibleObjectFromWindow(nint window, uint objectId, in Guid iid,
        [MarshalAs(UnmanagedType.IDispatch)] out object result);

    internal static string ClassName(nint window)
    {
        var name = new StringBuilder(64);
        GetClassName(window, name, name.Capacity);
        return name.ToString();
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowText(nint window, StringBuilder text, int capacity);

    internal static string WindowTitle(nint window)
    {
        var text = new StringBuilder(512);
        GetWindowText(window, text, text.Capacity);
        return text.ToString();
    }

    internal static bool IsCodeWindow(nint root) =>
        string.Equals(ChromiumProcessName(root), "Code", StringComparison.OrdinalIgnoreCase);

    internal static bool IsUiaWindow(nint root)
    {
        if (ClassName(root) == "Notepad") return true;
        var process = ChromiumProcessName(root);
        return string.Equals(process, "chrome", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(process, "Code", StringComparison.OrdinalIgnoreCase);
    }

    private static string? ChromiumProcessName(nint root)
    {
        if (ClassName(root) != "Chrome_WidgetWin_1") return null;
        GetWindowThreadProcessId(root, out int processId);
        try
        {
            using var process = System.Diagnostics.Process.GetProcessById(processId);
            return process.ProcessName;
        }
        catch (Exception error) when (error is ArgumentException or InvalidOperationException)
        {
            return null;
        }
    }

    [DllImport("user32.dll")]
    private static extern nint SendMessageTimeout(nint window, uint message, nint wParam,
        nint lParam, uint flags, uint timeout, out nint result);

    internal static bool ScrollEditorLines(nint pane, int lines)
        => SendMessageTimeout(pane, 0x00B6, 0, lines, 2, 50, out var result) != 0 && result != 0;

    [DllImport("user32.dll")]
    private static extern bool GetScrollInfo(nint window, int bar, ref ScrollInfo info);

    [StructLayout(LayoutKind.Sequential)]
    private struct ScrollInfo
    {
        public uint Size, Mask;
        public int Minimum, Maximum;
        public uint Page;
        public int Position, TrackPosition;
    }

    internal readonly record struct ScrollPosition(int Minimum, int Maximum, int Page, int Position);

    internal static ScrollPosition? ScrollbarPosition(nint scrollbar)
    {
        if (scrollbar == 0) return null;
        var info = new ScrollInfo { Size = (uint)Marshal.SizeOf<ScrollInfo>(), Mask = 7 };
        return GetScrollInfo(scrollbar, 2, ref info)
            ? new ScrollPosition(info.Minimum, info.Maximum, (int)info.Page, info.Position)
            : null;
    }

    internal static (nint Vertical, nint Horizontal) WordScrollbars(nint pane)
    {
        nint parent = GetParent(pane);
        nint vertical = 0, horizontal = 0;
        var viewport = ClientBounds(pane);
        EnumChildWindows(parent, (child, _) =>
        {
            if (GetParent(child) != parent || ClassName(child) != "NUIScrollbar" || !IsWindowVisible(child))
                return true;
            var bounds = ClientBounds(child);
            if (bounds.Height > bounds.Width && Math.Abs(bounds.Right - viewport.Right) <= 32 &&
                Math.Abs(bounds.Top - viewport.Top) <= 8)
                vertical = child;
            else if (bounds.Width > bounds.Height && Math.Abs(bounds.Bottom - viewport.Bottom) <= 32)
                horizontal = child;
            return true;
        }, 0);
        return (vertical, horizontal);
    }

    internal static bool TrackWordScroll(nint scrollbar, int position) =>
        SendMessageTimeout(GetParent(scrollbar), 0x0115, (position << 16) | 4, scrollbar, 2, 15, out _) != 0;

    internal static void EndWordScroll(nint scrollbar) =>
        SendMessageTimeout(GetParent(scrollbar), 0x0115, 8, scrollbar, 2, 15, out _);

    [DllImport("user32.dll")]
    private static extern bool PostMessage(nint window, uint message, nint wParam, nint lParam);

    internal static bool ScrollCodeWindow(nint root, Point point, int wheel)
    {
        if (GetForegroundWindow() != root) return false;
        int position = (point.Y << 16) | (ushort)point.X;
        return PostMessage(root, 0x020A, Math.Clamp(wheel, short.MinValue, short.MaxValue) << 16, position);
    }

    internal static List<nint> DocumentPanes(nint root)
    {
        var panes = new List<nint>();
        if (ClassName(root) != "OpusApp") return panes;
        EnumChildWindows(root, (child, _) =>
        {
            if (IsWindowVisible(child) && ClassName(child) == "_WwG") panes.Add(child);
            return true;
        }, 0);
        return panes;
    }

    internal static Rectangle ClientBounds(nint window)
    {
        var origin = new ScreenPoint();
        return GetClientRect(window, out var size) && ClientToScreen(window, ref origin)
            ? new Rectangle(origin.X, origin.Y, size.Right, size.Bottom) : Rectangle.Empty;
    }

    internal static object WordWindow(nint pane)
    {
        var dispatch = new Guid("00020400-0000-0000-C000-000000000046");
        Marshal.ThrowExceptionForHR(AccessibleObjectFromWindow(pane, unchecked((uint)-16), in dispatch, out var result));
        return result ?? throw new InvalidOperationException("Word の文書ペインを取得できませんでした。");
    }
}
