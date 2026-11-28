using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.CSharp.RuntimeBinder;
using System.Windows.Automation;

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
    private ChromeFocus? chrome;
    private bool chromePickPending;
    private nint chromeRoot;
    private Rectangle chromeViewport;
    private Rectangle[] chromeFragments = [];
    private nint documentRoot;
    private Rectangle lastViewport;
    private (Rectangle?, Rectangle?) lastAnchors;
    private bool enabled;
    private bool capturedClick;
    private bool waitingShade;

    internal Resident()
    {
        mouseCallback = MouseEvent;
        keyboardCallback = KeyboardEvent;
        mouseHook = Native.SetWindowsHookEx(14, mouseCallback, Native.GetModuleHandle(null), 0);
        keyboardHook = Native.SetWindowsHookEx(13, keyboardCallback, Native.GetModuleHandle(null), 0);
        if (mouseHook == 0 || keyboardHook == 0)
        {
            var error = new Win32Exception(Marshal.GetLastWin32Error(), "入力フックを開始できませんでした。");
            if (mouseHook != 0) Native.UnhookWindowsHookEx(mouseHook);
            if (keyboardHook != 0) Native.UnhookWindowsHookEx(keyboardHook);
            throw error;
        }

        toggleItem = (ToolStripMenuItem)menu.Items.Add("オンにする (Ctrl+Alt+F)", null, (_, _) => Toggle());
        menu.Items.Add("終了", null, (_, _) => ExitThread());
        tray = new NotifyIcon { Icon = SystemIcons.Application, ContextMenuStrip = menu, Visible = true };
        _ = dimmer.Handle; // Task dispatch remains available while the overlay is hidden.
        refresh.Tick += (_, _) => OnDocument(() => Render());
        SetStatus();
    }

    private void Toggle()
    {
        enabled = !enabled;
        word = null;
        ClearChrome();
        dimmer.Hide();
        if (enabled)
        {
            OnDocument(() => Render());
            refresh.Start();
        }
        else refresh.Stop();
        SetStatus();
        tray.ShowBalloonTip(2000, "FocusHelper",
            enabled ? "オンになりました。本文をクリックして文を選んでください。"
                : "オフになりました。",
            ToolTipIcon.None);
    }

    private void SetStatus()
    {
        tray.Icon = enabled ? SystemIcons.Information : SystemIcons.Application;
        tray.Text = !enabled ? "FocusHelper：オフ"
            : word?.HasSentence == true || chrome?.HasSentence == true ? "FocusHelper：文にフォーカス中"
            : "FocusHelper：本文をクリックしてください";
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
            if (root == chromeRoot && chromeViewport.Contains(point.X, point.Y) &&
                (pane == root || pane == dimmer.Handle || Native.IsChild(root, pane)))
            {
                capturedClick = true;
                chromePickPending = true;
                dimmer.BeginInvoke(() =>
                {
                    try { OnDocument(() => PickChrome(root, new Point(point.X, point.Y))); }
                    finally { chromePickPending = false; }
                });
                return 1;
            }

            if (Native.ClassName(root) == "OpusApp" && Native.ClassName(pane) == "_WwG" && Native.IsChild(root, pane))
            {
                capturedClick = true;
                dimmer.BeginInvoke(() => OnDocument(() => Pick(root, pane, new Point(point.X, point.Y))));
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
        if (message is 0x0100 or 0x0104)
        {
            if (capturedKeys.Contains(key) && key is 0x46 or 0x1B) return 1;
            if (key == 0x46 && Native.GetAsyncKeyState(0x11) < 0 &&
                Native.GetAsyncKeyState(0x12) < 0 && Native.GetAsyncKeyState(0x10) >= 0 &&
                IsSupportedWindow(Native.GetForegroundWindow()))
            {
                capturedKeys.Add(key);
                dimmer.BeginInvoke(Toggle);
                return 1;
            }
        }

        if (key == 0x1B && message == 0x0100 &&
            (Native.GetForegroundWindow() == chromeRoot || Native.ClassName(Native.GetForegroundWindow()) == "OpusApp"))
        {
            if (enabled && capturedKeys.Add(key))
                dimmer.BeginInvoke(() => { if (enabled) Toggle(); });
            if (capturedKeys.Contains(key)) return 1;
        }

        if (enabled && message == 0x0100 && (key == 0x26 || key == 0x28) &&
            Native.GetAsyncKeyState(0x10) >= 0 && Native.GetAsyncKeyState(0x11) >= 0 &&
            Native.GetAsyncKeyState(0x12) >= 0 &&
            Native.GetAsyncKeyState(0x5B) >= 0 && Native.GetAsyncKeyState(0x5C) >= 0)
        {
            nint root = Native.GetForegroundWindow();
            bool chromeArrows = root == chromeRoot && (chromePickPending || chrome?.HasSentence == true);
            bool wordArrows = root == documentRoot && word?.HasSentence == true && Native.DocumentHasKeyboardFocus(word.Pane);
            if (chromeArrows || wordArrows)
            {
                capturedKeys.Add(key);
                dimmer.BeginInvoke(() => OnDocument(() => Move(root, key == 0x26 ? -1 : 1)));
                return 1;
            }
        }

        return Native.CallNextHookEx(keyboardHook, code, message, data);
    }

    private static bool IsSupportedWindow(nint root) => Native.ClassName(root) == "OpusApp" || Native.IsChromeWindow(root);

    private void Move(nint root, int step)
    {
        if (!enabled || root != Native.GetForegroundWindow()) return;
        if (root == chromeRoot) chrome?.Move(step);
        else if (root == documentRoot && word is { } current)
            current.Move(step, Native.ClientBounds(current.Pane));
        Render(force: true);
    }

    private void PickChrome(nint root, Point point)
    {
        if (!enabled || root != Native.GetForegroundWindow() || root != chromeRoot || chrome is null) return;
        if (!chrome.Pick(point)) return;
        SetStatus();
        Render(force: true);
    }

    private void ClearChrome()
    {
        chrome = null;
        refresh.Interval = 160;
        chromeRoot = 0;
        chromeViewport = Rectangle.Empty;
        chromeFragments = [];
    }

    private void RenderChrome(nint root, bool force)
    {
        if (root != chromeRoot)
        {
            ClearChrome();
            chromeRoot = root;
            force = true;
        }

        chrome ??= ChromeFocus.Connect(root);
        if (chrome is null || chrome.Viewport.IsEmpty)
        {
            chrome = null;
            chromeViewport = Rectangle.Empty;
            dimmer.Hide();
            return;
        }

        var viewport = chrome.Viewport;
        var fragments = chrome.Measure(viewport);
        if (chrome.CenterStep(viewport, fragments)) fragments = [];
        refresh.Interval = chrome.IsCentering ? 50 : 160;
        if (force || !dimmer.Visible || viewport != chromeViewport || !fragments.AsSpan().SequenceEqual(chromeFragments))
            dimmer.Display(viewport, fragments);
        chromeViewport = viewport;
        chromeFragments = fragments;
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
        var root = Native.GetForegroundWindow();
        if ((root != 0 && root == chromeRoot) || Native.IsChromeWindow(root))
        {
            RenderChrome(root, force);
            return;
        }
        if (chromeRoot != 0)
        {
            ClearChrome();
            dimmer.Hide();
        }
        if (word is not { HasSentence: true } current)
        {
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

    private void OnDocument(Action operation)
    {
        try { operation(); }
        catch (Exception error) when (error is COMException or RuntimeBinderException or InvalidCastException or ElementNotAvailableException or InvalidOperationException)
        {
            System.Diagnostics.Debug.WriteLine(error);
            word = null;
            ClearChrome();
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
            tray.Dispose();
            menu.Dispose();
            dimmer.Dispose();
        }
        base.Dispose(disposing);
    }
}
