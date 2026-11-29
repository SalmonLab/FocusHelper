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
    private UiaFocus? uia;
    private CodeFocus? codeEditor;
    private bool codeWindow;
    private int codeRequest;
    private bool codeBusy;
    private bool codeHasSentence;
    private string? codeTitle;
    private long codeConnectAfter;
    private readonly Queue<int> codeMoves = new();
    private bool uiaPickPending;
    private nint uiaRoot;
    private Rectangle uiaViewport;
    private Rectangle[] uiaFragments = [];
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
        ClearUia();
        dimmer.Hide();
        if (enabled)
        {
            OnDocument(() => Render());
            refresh.Start();
        }
        else refresh.Stop();
        SetStatus();
        tray.ShowBalloonTip(2000, "FocusHelper",
            enabled && codeWindow && codeEditor is null
                ? "VS Code の本文を読み取れません。読み上げモード、Edit Context、Windows の OCR 言語を確認してください。"
                : enabled ? "オンになりました。本文をクリックして文を選んでください。"
                : "オフになりました。",
            ToolTipIcon.None);
    }

    private void SetStatus()
    {
        tray.Icon = enabled ? SystemIcons.Information : SystemIcons.Application;
        tray.Text = !enabled ? "FocusHelper：オフ"
            : word?.HasSentence == true || uia?.HasSentence == true || codeHasSentence ? "FocusHelper：文にフォーカス中"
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

        if (enabled && codeWindow && message is 0x020A or 0x020E &&
            Native.GetForegroundWindow() == uiaRoot)
            dimmer.BeginInvoke(() => ResetCodeSelection(redraw: true));

        if (enabled && message == 0x0201)
        {
            var point = Marshal.PtrToStructure<Native.ScreenPoint>(data);
            nint root = Native.GetForegroundWindow();
            nint pane = Native.WindowFromPoint(point);
            if (root == uiaRoot && uiaViewport.Contains(point.X, point.Y) &&
                (pane == root || pane == dimmer.Handle || Native.IsChild(root, pane)))
            {
                capturedClick = true;
                uiaPickPending = true;
                dimmer.BeginInvoke(() =>
                {
                    try { OnDocument(() => PickUia(root, new Point(point.X, point.Y))); }
                    finally { uiaPickPending = false; }
                });
                return 1;
            }

            if (codeWindow && root == uiaRoot)
                dimmer.BeginInvoke(() => ResetCodeSelection(redraw: true));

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
            if (enabled && codeWindow && Native.GetForegroundWindow() == uiaRoot &&
                (key == 0x09 || key == 0x50 && Native.GetAsyncKeyState(0x11) < 0))
                dimmer.BeginInvoke(() => ResetCodeSelection(redraw: true));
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
            (Native.GetForegroundWindow() == uiaRoot || Native.ClassName(Native.GetForegroundWindow()) == "OpusApp"))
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
            bool uiaArrows = root == uiaRoot && (codeWindow ? codeHasSentence : uiaPickPending || uia?.CanMove == true);
            bool wordArrows = root == documentRoot && word?.HasSentence == true && Native.DocumentHasKeyboardFocus(word.Pane);
            if (uiaArrows || wordArrows)
            {
                capturedKeys.Add(key);
                dimmer.BeginInvoke(() => OnDocument(() => Move(root, key == 0x26 ? -1 : 1)));
                return 1;
            }
        }

        return Native.CallNextHookEx(keyboardHook, code, message, data);
    }

    private static bool IsSupportedWindow(nint root) => Native.ClassName(root) == "OpusApp" || Native.IsUiaWindow(root);

    private void Move(nint root, int step)
    {
        if (!enabled || root != Native.GetForegroundWindow()) return;
        if (root == uiaRoot && codeEditor is { } editor)
        {
            if (codeBusy)
            {
                if (codeMoves.Count < 8) codeMoves.Enqueue(step);
            }
            else RunCodeOperation(root, current => editor.MoveAsync(step, current));
            return;
        }
        if (root == uiaRoot) uia?.Move(step);
        else if (root == documentRoot && word is { } current)
            current.Move(step, Native.ClientBounds(current.Pane));
        Render(force: true);
    }

    private void PickUia(nint root, Point point)
    {
        if (!enabled || root != Native.GetForegroundWindow() || root != uiaRoot) return;
        if (codeEditor is { } editor)
        {
            ResetCodeSelection(redraw: false);
            RunCodeOperation(root, async current => await editor.PickAsync(point, current));
            return;
        }
        if (uia?.Pick(point) != true) return;
        SetStatus();
        Render(force: true);
    }

    private async void RunCodeOperation(nint root, Func<Func<bool>, Task<Rectangle[]?>> operation)
    {
        if (codeBusy) return;
        codeBusy = true;
        int request = ++codeRequest;
        bool IsCurrent() => enabled && request == codeRequest && root == Native.GetForegroundWindow();
        try
        {
            var fragments = await operation(IsCurrent);
            if (!IsCurrent() || fragments is null) return;
            codeHasSentence = fragments.Length > 0;
            uiaFragments = fragments;
            Render(force: true);
            SetStatus();
        }
        catch (Exception error) when (error is COMException or ArgumentException or InvalidOperationException or ElementNotAvailableException)
        {
            System.Diagnostics.Debug.WriteLine(error);
        }
        finally
        {
            if (request == codeRequest)
            {
                codeBusy = false;
                if (IsCurrent() && codeHasSentence && codeMoves.TryDequeue(out int next))
                    Move(root, next);
            }
        }
    }

    private void ResetCodeSelection(bool redraw)
    {
        codeRequest++;
        codeBusy = false;
        codeHasSentence = false;
        codeMoves.Clear();
        uiaFragments = [];
        if (redraw && enabled && codeWindow && Native.GetForegroundWindow() == uiaRoot && !uiaViewport.IsEmpty)
        {
            dimmer.Display(uiaViewport, []);
            SetStatus();
        }
    }

    private void ClearUia()
    {
        uia = null;
        codeEditor = null;
        codeWindow = false;
        codeTitle = null;
        codeConnectAfter = 0;
        ResetCodeSelection(redraw: false);
        refresh.Interval = 160;
        uiaRoot = 0;
        uiaViewport = Rectangle.Empty;
        uiaFragments = [];
    }

    private void RenderUia(nint root, bool force)
    {
        if (root != uiaRoot)
        {
            ClearUia();
            uiaRoot = root;
            codeWindow = Native.IsCodeWindow(root);
            force = true;
        }

        if (codeWindow)
        {
            var title = Native.WindowTitle(root);
            if (codeTitle != title)
            {
                codeTitle = title;
                codeConnectAfter = 0;
                codeEditor = null;
                ResetCodeSelection(redraw: true);
            }
            if (codeEditor is null && Environment.TickCount64 >= codeConnectAfter)
            {
                codeEditor = CodeFocus.Connect(root);
                codeConnectAfter = Environment.TickCount64 + 1500;
            }
            var editorViewport = codeEditor?.Viewport ?? Rectangle.Empty;
            if (editorViewport.IsEmpty)
            {
                codeEditor = null;
                uiaViewport = Rectangle.Empty;
                dimmer.Hide();
                return;
            }
            if (editorViewport != uiaViewport)
            {
                ResetCodeSelection(redraw: false);
            }
            if (force || !dimmer.Visible || editorViewport != uiaViewport)
                dimmer.Display(editorViewport, uiaFragments);
            uiaViewport = editorViewport;
            return;
        }
        uia ??= UiaFocus.Connect(root);
        if (uia is null || uia.Viewport.IsEmpty)
        {
            uia = null;
            uiaViewport = Rectangle.Empty;
            dimmer.Hide();
            return;
        }

        var viewport = uia.Viewport;
        var fragments = uia.Measure(viewport);
        if (uia.CenterStep(viewport, fragments)) fragments = [];
        refresh.Interval = uia.IsCentering ? 15 : 160;
        if (force || !dimmer.Visible || viewport != uiaViewport || !fragments.AsSpan().SequenceEqual(uiaFragments))
            dimmer.Display(viewport, fragments);
        uiaViewport = viewport;
        uiaFragments = fragments;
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
        if ((root != 0 && root == uiaRoot) || Native.IsUiaWindow(root))
        {
            RenderUia(root, force);
            return;
        }
        if (uiaRoot != 0)
        {
            ClearUia();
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
            ClearUia();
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
