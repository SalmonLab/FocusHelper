using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.CSharp.RuntimeBinder;

internal static class Program
{
    [STAThread]
    private static void Main()
    {
        Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
        Application.EnableVisualStyles();
        using var instance = new Mutex(true, @"Local\FocusHelper", out bool first);
        if (!first) return;
        try
        {
            using var app = new Resident();
            Application.Run(app);
        }
        catch (Win32Exception error)
        {
            MessageBox.Show(error.Message, "FocusHelper", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }
}

internal sealed class Dimmer : Form
{
    internal Dimmer()
    {
        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        StartPosition = FormStartPosition.Manual;
        TopMost = true;
        BackColor = Color.Black;
        Opacity = 0.58;
    }

    protected override bool ShowWithoutActivation => true;
    protected override CreateParams CreateParams
    {
        get
        {
            var parameters = base.CreateParams;
            parameters.ExStyle |= 0x080800A0; // NOACTIVATE, LAYERED, TOOLWINDOW, TRANSPARENT
            return parameters;
        }
    }

    internal void Display(Rectangle viewport, IReadOnlyList<Rectangle> fragments)
    {

        var dimmed = new Region(new Rectangle(Point.Empty, viewport.Size));
        foreach (var fragment in fragments)
        {
            var local = fragment;
            local.Offset(-viewport.X, -viewport.Y);
            dimmed.Exclude(local);
        }

        Bounds = viewport;
        var old = Region;
        Region = dimmed;
        old?.Dispose();
        if (!Visible) Show();
    }
}

internal sealed class Resident : ApplicationContext
{
    private sealed class HotkeyWindow : NativeWindow, IDisposable
    {
        private readonly Action toggle;

        internal HotkeyWindow(Action toggle)
        {
            this.toggle = toggle;
            CreateHandle(new CreateParams { Parent = new nint(-3) });
            if (Native.RegisterHotKey(Handle, 1, 0x4003, 'F')) return;
            var error = new Win32Exception(Marshal.GetLastWin32Error(),
                "Ctrl+Alt+F を登録できませんでした。既に使われている可能性があります。");
            DestroyHandle();
            throw error;
        }

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == 0x0312) toggle();
            else base.WndProc(ref m);
        }

        public void Dispose()
        {
            Native.UnregisterHotKey(Handle, 1);
            DestroyHandle();
        }
    }

    private readonly HotkeyWindow hotkey;
    private readonly Dimmer dimmer = new();
    private readonly NotifyIcon tray;
    private readonly ContextMenuStrip menu = new();
    private readonly ToolStripMenuItem toggleItem;
    private readonly System.Windows.Forms.Timer refresh = new() { Interval = 160 };
    private readonly Native.Hook mouseCallback;
    private readonly Native.Hook keyboardCallback;
    private readonly HashSet<int> capturedKeys = [];
    private readonly nint mouseHook;
    private readonly nint keyboardHook;
    private WordFocus? word;
    private nint documentRoot;
    private Rectangle lastViewport;
    private (Rectangle?, Rectangle?) lastAnchors;
    private bool enabled;
    private bool capturedClick;
    private bool waitingShade;

    internal Resident()
    {
        hotkey = new HotkeyWindow(Toggle);
        mouseCallback = MouseEvent;
        keyboardCallback = KeyboardEvent;
        mouseHook = Native.SetWindowsHookEx(14, mouseCallback, Native.GetModuleHandle(null), 0);
        keyboardHook = Native.SetWindowsHookEx(13, keyboardCallback, Native.GetModuleHandle(null), 0);
        if (mouseHook == 0 || keyboardHook == 0)
        {
            var error = new Win32Exception(Marshal.GetLastWin32Error(), "入力フックを開始できませんでした。");
            if (mouseHook != 0) Native.UnhookWindowsHookEx(mouseHook);
            if (keyboardHook != 0) Native.UnhookWindowsHookEx(keyboardHook);
            hotkey.Dispose();
            throw error;
        }

        toggleItem = (ToolStripMenuItem)menu.Items.Add("オンにする (Ctrl+Alt+F)", null, (_, _) => Toggle());
        menu.Items.Add("終了", null, (_, _) => ExitThread());
        tray = new NotifyIcon { Icon = SystemIcons.Application, ContextMenuStrip = menu, Visible = true };
        _ = dimmer.Handle; // Task dispatch remains available while the overlay is hidden.
        refresh.Tick += (_, _) => OnWord(() => Render());
        SetStatus();
    }

    private void Toggle()
    {
        enabled = !enabled;
        word = null;
        dimmer.Hide();
        if (enabled)
        {
            Render();
            refresh.Start();
        }
        else refresh.Stop();
        SetStatus();
        tray.ShowBalloonTip(2000, "FocusHelper",
            enabled ? "オンになりました。Word の本文をクリックして文を選んでください。"
                : "オフになりました。",
            ToolTipIcon.None);
    }

    private void SetStatus()
    {
        tray.Icon = enabled ? SystemIcons.Information : SystemIcons.Application;
        tray.Text = !enabled ? "FocusHelper：オフ"
            : word?.HasSentence == true ? "FocusHelper：文にフォーカス中"
            : "FocusHelper：Word の本文をクリックしてください";
        toggleItem.Text = enabled ? "オフにする (Ctrl+Alt+F)" : "オンにする (Ctrl+Alt+F)";
    }

    private nint MouseEvent(int code, nint message, nint data)
    {
        if (code < 0) return Native.CallNextHookEx(mouseHook, code, message, data);
        if (message == 0x0202 && capturedClick)
        {
            capturedClick = false;
            return 1;
        }

        if (enabled && message == 0x0201)
        {
            var point = Marshal.PtrToStructure<Native.ScreenPoint>(data);
            nint root = Native.GetForegroundWindow();
            nint pane = Native.WindowFromPoint(point);
            if (Native.ClassName(root) == "OpusApp" && Native.ClassName(pane) == "_WwG" && Native.IsChild(root, pane))
            {
                capturedClick = true;
                dimmer.BeginInvoke(() => OnWord(() => Pick(root, pane, new Point(point.X, point.Y))));
                return 1;
            }
        }

        return Native.CallNextHookEx(mouseHook, code, message, data);
    }

    private nint KeyboardEvent(int code, nint message, nint data)
    {
        if (code < 0) return Native.CallNextHookEx(keyboardHook, code, message, data);
        int key = Marshal.ReadInt32(data);
        if ((message == 0x0101 || message == 0x0105) && capturedKeys.Remove(key)) return 1;
        if (key == 0x1B && message == 0x0100)
        {
            if (enabled && capturedKeys.Add(key))
                dimmer.BeginInvoke(() => { if (enabled) Toggle(); });
            if (capturedKeys.Contains(key)) return 1;
        }

        if (enabled && message == 0x0100 && (key == 0x26 || key == 0x28) &&
            word is { HasSentence: true } current && documentRoot == Native.GetForegroundWindow() &&
            Native.DocumentHasKeyboardFocus(current.Pane) &&
            Native.GetAsyncKeyState(0x10) >= 0 && Native.GetAsyncKeyState(0x11) >= 0 &&
            Native.GetAsyncKeyState(0x12) >= 0 &&
            Native.GetAsyncKeyState(0x5B) >= 0 && Native.GetAsyncKeyState(0x5C) >= 0)
        {
            capturedKeys.Add(key);
            dimmer.BeginInvoke(() => OnWord(() =>
            {
                if (!enabled || word != current || documentRoot != Native.GetForegroundWindow()) return;
                current.Move(key == 0x26 ? -1 : 1, Native.ClientBounds(current.Pane));
                Render(force: true);
            }));
            return 1;
        }

        return Native.CallNextHookEx(keyboardHook, code, message, data);
    }

    private void Pick(nint root, nint pane, Point point)
    {
        if (!enabled || root != Native.GetForegroundWindow()) return;
        if (word?.Pane != pane)
        {
            word = new WordFocus(pane);
            documentRoot = root;
        }

        if (!word.Pick(point)) return;
        SetStatus();
        Render(force: true);
    }

    private void Render(bool force = false)
    {
        if (!enabled) return;
        if (word is not { HasSentence: true } current)
        {
            var root = Native.GetForegroundWindow();
            var panes = Native.DocumentPanes(root);
            var pane = panes.Find(Native.DocumentHasKeyboardFocus);
            if (pane == 0 && panes.Count != 0) pane = panes[0];
            var waitingViewport = Native.ClientBounds(pane);
            if (pane == 0 || waitingViewport.IsEmpty)
                dimmer.Hide();
            else if (!waitingShade || !dimmer.Visible || lastViewport != waitingViewport)
                dimmer.Display(waitingViewport, []);
            waitingShade = true;
            lastViewport = waitingViewport;
            return;
        }
        waitingShade = false;
        if (documentRoot != Native.GetForegroundWindow() || !Native.IsWindowVisible(current.Pane))
        {
            dimmer.Hide();
            return;
        }

        var viewport = Native.ClientBounds(current.Pane);
        if (viewport.IsEmpty)
        {
            dimmer.Hide();
            return;
        }

        var anchors = current.Anchors();
        if (!force && viewport == lastViewport && anchors == lastAnchors && anchors != (null, null) && dimmer.Visible)
            return;

        lastViewport = viewport;
        lastAnchors = anchors;
        var fragments = current.Measure();
        if (fragments.Count == 0) dimmer.Hide();
        else dimmer.Display(viewport, fragments);
    }

    private void OnWord(Action operation)
    {
        try { operation(); }
        catch (Exception error) when (error is COMException or RuntimeBinderException or InvalidCastException)
        {
            System.Diagnostics.Debug.WriteLine(error);
            word = null;
            dimmer.Hide();
            SetStatus();
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            Native.UnhookWindowsHookEx(mouseHook);
            Native.UnhookWindowsHookEx(keyboardHook);
            refresh.Dispose();
            hotkey.Dispose();
            tray.Dispose();
            menu.Dispose();
            dimmer.Dispose();
        }
        base.Dispose(disposing);
    }
}
