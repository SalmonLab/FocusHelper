using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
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
    private readonly ToolStripMenuItem noScrollItem;
    private readonly System.Windows.Forms.Timer refresh = new() { Interval = 160 };
    private readonly System.Windows.Forms.Timer wordAnimation = new() { Interval = 10 };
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
    private WordMotion? wordMotion;
    private int wordDirection = 1;
    private long wordScrollUntil;
    private (Rectangle Viewport, (Rectangle?, Rectangle?) Anchors)? wordLayoutSample;
    private bool enabled;
    private bool autoScroll;
    private bool capturedClick;
    private bool waitingShade;
    private bool wordSuspended;

    private sealed class WordMotion(WordFocus word, nint root, WordFocus.ScrollPlan plan)
    {
        internal WordFocus Word { get; } = word;
        internal nint Root { get; } = root;
        internal WordFocus.ScrollPlan Plan { get; } = plan;
        internal long Started { get; } = Stopwatch.GetTimestamp();
        internal int Position { get; set; } = plan.From;
        internal Rectangle[] Fragments { get; set; } = plan.Target.Fragments;
        internal int FragmentPosition { get; set; } = plan.From;
        internal bool HighlightVisible { get; set; } = plan.Target.Fragments.Any(plan.Target.Layout.Viewport.IntersectsWith);
        internal bool StartsVisible { get; } = plan.Target.Fragments.Length > 0 &&
            plan.Target.Fragments.All(plan.Target.Layout.Viewport.Contains);
    }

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

        toggleItem = (ToolStripMenuItem)menu.Items.Add("", null, (_, _) => Toggle(scroll: true));
        noScrollItem = (ToolStripMenuItem)menu.Items.Add("", null, (_, _) => Toggle(scroll: false));
        menu.Items.Add("終了", null, (_, _) => ExitThread());
        tray = new NotifyIcon { Icon = SystemIcons.Application, ContextMenuStrip = menu, Visible = true };
        _ = dimmer.Handle; // Task dispatch remains available while the overlay is hidden.
        refresh.Tick += (_, _) => OnDocument(() => Render());
        wordAnimation.Tick += (_, _) => OnDocument(StepWordAnimation);
        SetStatus();
    }

    private void Toggle(bool scroll)
    {
        enabled = !enabled || autoScroll != scroll;
        autoScroll = scroll;
        ClearWord();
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
                ? "VS Code の本文を読み取れません。本文を前面にして、Windows の OCR 言語を確認してください。"
                : enabled ? (autoScroll ? "自動スクロールあり" : "自動スクロールなし") +
                    "でオンになりました。本文をクリックして文を選んでください。"
                : "オフになりました。",
            ToolTipIcon.None);
    }

    private void SetStatus()
    {
        tray.Icon = enabled ? SystemIcons.Information : SystemIcons.Application;
        tray.Text = !enabled ? "FocusHelper：オフ"
            : (!wordSuspended && word?.HasSentence == true) || uia?.HasSentence == true || codeHasSentence
                ? "FocusHelper：文にフォーカス中"
            : "FocusHelper：本文をクリックしてください";
        toggleItem.Text = "自動スクロールあり (Ctrl+Alt+F)";
        toggleItem.Checked = enabled && autoScroll;
        noScrollItem.Text = "自動スクロールなし (Ctrl+Alt+Shift+F)";
        noScrollItem.Checked = enabled && !autoScroll;
    }

    private nint MouseEvent(int code, nint message, nint data)
    {
        if (code < 0) return Native.CallNextHookEx(mouseHook, code, message, data);
        if (message == 0x0202 && capturedClick)
        {
            capturedClick = false;
            return 1;
        }

        if (enabled && message is 0x020A or 0x020E)
        {
            var root = Native.GetForegroundWindow();
            if (codeWindow && root == uiaRoot)
                dimmer.BeginInvoke(() => ResetCodeSelection(redraw: true));
            else if (root == uiaRoot && uia is { } reader)
                reader.CancelCentering();
            else if (root == documentRoot && word?.HasSentence == true)
                dimmer.BeginInvoke(() => MarkWordScroll(root));
        }

        if (enabled && message == 0x0201)
        {
            var point = Marshal.PtrToStructure<Native.ScreenPoint>(data);
            nint root = Native.GetForegroundWindow();
            nint pane = Native.WindowFromPoint(point);
            if (root != 0 && root == uiaRoot && uiaViewport.Contains(point.X, point.Y) &&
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

            if (Native.ClassName(root) == "OpusApp" && Native.ClassName(pane) == "_WwG" &&
                Native.IsChild(root, pane) && Native.ClientBounds(pane).Contains(point.X, point.Y))
            {
                capturedClick = true;
                dimmer.BeginInvoke(() => OnDocument(() => Pick(root, pane, new Point(point.X, point.Y))));
                return 1;
            }
            if (root == documentRoot) word?.InvalidatePrepared();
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
            if (enabled && codeWindow && Native.GetForegroundWindow() == uiaRoot)
            {
                bool control = Native.GetAsyncKeyState(0x11) < 0;
                bool alt = Native.GetAsyncKeyState(0x12) < 0;
                if (key is 0x09 or 0x21 or 0x22 ||
                    control && !alt && key is 0x23 or 0x24 or 0x26 or 0x28 or 0x50)
                    dimmer.BeginInvoke(() => ResetCodeSelection(redraw: true));
            }
            if (enabled && uia?.IsCentering == true && key is 0x21 or 0x22 or 0x23 or 0x24 &&
                Native.GetForegroundWindow() == uiaRoot)
                uia.CancelCentering();
            if (enabled && word?.HasSentence == true &&
                (key is 0x21 or 0x22 || key is 0x23 or 0x24 && Native.GetAsyncKeyState(0x11) < 0))
            {
                var root = Native.GetForegroundWindow();
                if (root == documentRoot) dimmer.BeginInvoke(() => MarkWordScroll(root));
            }
            if (key == 0x46 && Native.GetAsyncKeyState(0x11) < 0 &&
                Native.GetAsyncKeyState(0x12) < 0 &&
                IsSupportedWindow(Native.GetForegroundWindow()))
            {
                bool scroll = Native.GetAsyncKeyState(0x10) >= 0;
                capturedKeys.Add(key);
                dimmer.BeginInvoke(() => Toggle(scroll));
                return 1;
            }
        }

        if (key == 0x1B && message == 0x0100 &&
            (uiaRoot != 0 && Native.GetForegroundWindow() == uiaRoot || Native.ClassName(Native.GetForegroundWindow()) == "OpusApp"))
        {
            if (enabled && capturedKeys.Add(key))
                dimmer.BeginInvoke(() => { if (enabled) Toggle(autoScroll); });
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

        if (enabled && word is { } current && message is 0x0100 or 0x0104 &&
            key is not (0x10 or 0x11 or 0x12 or 0x5B or 0x5C or >= 0xA0 and <= 0xA5) &&
            Native.GetForegroundWindow() == documentRoot)
            current.InvalidatePrepared();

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
            else RunCodeOperation(root, current => editor.MoveAsync(step, autoScroll, current, () =>
            {
                uiaFragments = [];
                dimmer.Display(uiaViewport, uiaFragments);
            }));
            return;
        }
        if (root == uiaRoot) uia?.Move(step, autoScroll);
        else if (root == documentRoot && word is { } current)
        {
            wordDirection = step;
            StopWordAnimation();
            var viewport = Native.ClientBounds(current.Pane);
            if (wordScrollUntil == 0 &&
                current.TryMovePrepared(step, viewport, autoScroll, out var frame, out var plan))
            {
                if (frame is not null && frame.Fragments.Length > 0)
                    DisplayWordFrame(viewport, frame.Anchors, frame.Fragments);
                if (plan is not null)
                    StartWordAnimation(current, root, plan);
                else if (frame is not null)
                    QueueWordPreload(current);
                return;
            }
            bool scrolled = false;
            if (current.Move(step, viewport, autoScroll, () =>
            {
                scrolled = true;
                MarkWordScroll(root);
            }))
            {
                if (scrolled) ClearWordScroll();
            }
        }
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
        bool IsCurrent() => enabled && request == codeRequest && root == uiaRoot &&
            root == Native.GetForegroundWindow() && codeTitle == Native.WindowTitle(root);
        try
        {
            var fragments = await operation(IsCurrent);
            if (!IsCurrent() || fragments is null) return;
            codeHasSentence = fragments.Length > 0;
            uiaFragments = fragments;
            Render(force: true);
            SetStatus();
        }
        catch (Exception error) when (IsDocumentError(error))
        {
            Debug.WriteLine(error);
            if (request == codeRequest) ResetCodeSelection(redraw: true);
        }
        finally
        {
            if (request == codeRequest)
            {
                codeBusy = false;
                if (!IsCurrent() || !codeHasSentence) codeMoves.Clear();
                else if (codeMoves.TryDequeue(out int next))
                    OnDocument(() => Move(root, next));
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

    private bool StillForeground(nint root)
    {
        if (root == Native.GetForegroundWindow()) return true;
        dimmer.Hide();
        return false;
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
            if (!StillForeground(root)) return;
            if (editorViewport.IsEmpty)
            {
                if (codeBusy || codeHasSentence) ResetCodeSelection(redraw: false);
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
        var viewport = uia?.Viewport ?? Rectangle.Empty;
        if (uia is null || viewport.IsEmpty)
        {
            uia = null;
            refresh.Interval = 160;
            uiaViewport = Rectangle.Empty;
            dimmer.Hide();
            return;
        }

        var fragments = uia.Measure(viewport);
        if (!StillForeground(root)) return;
        if (uia.CenterStep(viewport, fragments)) fragments = [];
        if (!StillForeground(root)) return;
        refresh.Interval = uia.IsCentering ? 15 : 160;
        if (force || !dimmer.Visible || viewport != uiaViewport || !fragments.AsSpan().SequenceEqual(uiaFragments))
            dimmer.Display(viewport, fragments);
        uiaViewport = viewport;
        uiaFragments = fragments;
    }

    private void ClearWord()
    {
        StopWordAnimation();
        ClearWordScroll();
        word?.Dispose();
        word = null;
        documentRoot = 0;
        wordSuspended = false;
        waitingShade = false;
    }

    private void Pick(nint root, nint pane, Point point)
    {
        if (!enabled || root != Native.GetForegroundWindow()) return;
        if (!Native.IsChild(root, pane) || !Native.IsWindowVisible(pane)) return;
        if (word?.Pane != pane)
        {
            ClearWord();
            word = new WordFocus(pane);
            documentRoot = root;
        }

        if (!word.Pick(point)) return;
        wordDirection = 1;
        StopWordAnimation();
        ClearWordScroll();
        Render(force: true);
        SetStatus();
    }

    private void QueueWordPreload(WordFocus current) =>
        current.PreloadNeighbors(documentRoot, wordDirection, autoScroll, publish => dimmer.BeginInvoke(() =>
        {
            if (enabled && word == current && documentRoot == Native.GetForegroundWindow()) publish();
        }));

    private void MarkWordScroll(nint root)
    {
        if (!enabled || root != documentRoot || root != Native.GetForegroundWindow() ||
            word is not { HasSentence: true } current) return;

        StopWordAnimation();
        current.InvalidatePrepared();
        if (wordScrollUntil == 0)
        {
            var viewport = Native.ClientBounds(current.Pane);
            if (!viewport.IsEmpty && dimmer.Visible) dimmer.Display(viewport, []);
        }
        wordScrollUntil = Environment.TickCount64 + 65;
        wordLayoutSample = null;
        refresh.Interval = 25;
    }

    private void ClearWordScroll()
    {
        if (wordScrollUntil == 0) return;
        wordScrollUntil = 0;
        wordLayoutSample = null;
        refresh.Interval = 160;
    }

    private void Render(bool force = false)
    {
        if (!enabled) return;
        var root = Native.GetForegroundWindow();
        if (word is { } active)
        {
            if (!Native.IsChild(documentRoot, active.Pane))
            {
                ClearWord();
                dimmer.Hide();
                SetStatus();
            }
            else if (wordSuspended != (root != documentRoot))
            {
                // Keep the reading position, but never reuse geometry across windows.
                wordSuspended = root != documentRoot;
                StopWordAnimation();
                ClearWordScroll();
                active.InvalidatePrepared();
                waitingShade = false;
                force = true;
                SetStatus();
            }
        }
        if (wordMotion is { } motion)
        {
            if (root == motion.Root && Native.ClientBounds(motion.Word.Pane) == motion.Plan.Target.Layout.Viewport)
                return;
            StopWordAnimation();
        }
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
        if (wordSuspended || word is not { HasSentence: true } current)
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

        if (Environment.TickCount64 < wordScrollUntil ||
            !force && wordScrollUntil == 0 && current.FrameIsCurrent(viewport, dimmer.Visible)) return;
        var selection = current.ReadSelectionGeometry();
        if (selection is null)
        {
            ClearWord();
            SetStatus();
            if (StillForeground(root)) dimmer.Display(viewport, []);
            return;
        }
        var anchors = current.Anchors(selection);
        if (wordScrollUntil != 0)
        {
            var sample = (viewport, anchors);
            if (wordLayoutSample != sample)
            {
                wordLayoutSample = sample;
                return;
            }
            ClearWordScroll();
            force = true;
        }
        if (!force && viewport == lastViewport && anchors == lastAnchors && anchors != (null, null) &&
            dimmer.Visible && current.ReadLayout(viewport) is null)
            return;

        var fragments = current.Measure(selection, anchors);
        if (!StillForeground(root)) return;
        if (viewport != Native.ClientBounds(current.Pane) || anchors != current.Anchors(current.ReadSelectionGeometry()))
        {
            MarkWordScroll(root);
            return;
        }

        if (!StillForeground(root)) return;
        current.RememberFrame(viewport, anchors, fragments);
        DisplayWordFrame(viewport, anchors, fragments);
        QueueWordPreload(current);
    }

    private void DisplayWordFrame(Rectangle viewport, (Rectangle?, Rectangle?) anchors, Rectangle[] fragments)
    {
        lastViewport = viewport;
        lastAnchors = anchors;
        if (fragments.Length == 0) dimmer.Hide();
        else dimmer.Display(viewport, fragments);
    }

    private void StartWordAnimation(WordFocus current, nint root, WordFocus.ScrollPlan plan)
    {
        wordMotion = new WordMotion(current, root, plan);
        if (plan.Target.Fragments.Length == 0)
            dimmer.Display(plan.Target.Layout.Viewport, []);
        wordAnimation.Start();
        StepWordAnimation();
    }

    private void StepWordAnimation()
    {
        if (wordMotion is not { } motion) return;
        var plan = motion.Plan;
        var viewport = plan.Target.Layout.Viewport;
        if (motion.Root != Native.GetForegroundWindow() || Native.ClientBounds(motion.Word.Pane) != viewport)
        {
            StopWordAnimation();
            Render(force: true);
            return;
        }

        double elapsed = Stopwatch.GetElapsedTime(motion.Started).TotalMilliseconds;
        double progress = motion.StartsVisible ? Math.Clamp(elapsed / 80, 0, 1)
            : Math.Clamp((elapsed + 9) / 27, 0, 1);
        double eased = progress * progress * (3 - 2 * progress);
        int requested = plan.From + (int)Math.Round((plan.To - plan.From) * eased);
        if (requested != motion.Position)
        {
            if (!Native.TrackWordScroll(plan.Scrollbar, requested))
            {
                StopWordAnimation();
                Render(force: true);
                return;
            }
            motion.Position = requested;
            int actual = Native.ScrollbarPosition(plan.Scrollbar)?.Position ?? requested;
            if (motion.Fragments.Length == 0 && progress >= 0.6)
            {
                motion.Fragments = motion.Word.TryMeasureLine(plan.LineHeight, viewport);
                motion.FragmentPosition = actual;
            }
            if (motion.Fragments.Length > 0)
            {
                int offset = (int)Math.Round((motion.FragmentPosition - actual) * viewport.Height /
                    (double)plan.Target.Layout.Vertical.Page);
                Rectangle[] shifted = motion.Fragments.Select(box =>
                    new Rectangle(box.X, box.Y + offset, box.Width, box.Height)).ToArray();
                motion.HighlightVisible = shifted.Any(viewport.IntersectsWith);
                dimmer.Display(viewport, shifted);
            }
        }
        if (progress < 1) return;

        StopWordAnimation(keepPrepared: true);
        if (motion.Word.FinishOwnScroll(viewport, motion.Position) is { } frame)
        {
            DisplayWordFrame(viewport, frame.Anchors, frame.Fragments);
            QueueWordPreload(motion.Word);
            return;
        }
        if (!motion.HighlightVisible) motion.Word.ShowIfStillOutside(viewport, Math.Sign(plan.To - plan.From));
        Render(force: true);
    }

    private void StopWordAnimation(bool keepPrepared = false)
    {
        if (wordMotion is not { } motion) return;
        wordMotion = null;
        wordAnimation.Stop();
        Native.EndWordScroll(motion.Plan.Scrollbar);
        if (!keepPrepared) motion.Word.InvalidatePrepared();
    }

    private static bool IsDocumentError(Exception error) =>
        WordFocus.IsProviderError(error) || error is ElementNotAvailableException or ElementNotEnabledException
            or ExternalException or NotSupportedException;

    private void OnDocument(Action operation)
    {
        try { operation(); }
        catch (Exception error) when (word is not null && documentRoot == Native.GetForegroundWindow() &&
            WordFocus.IsBusy(error))
        {
            // Word can reject calls while editing. Retry geometry on the normal refresh, not in a loop.
            StopWordAnimation();
            word.InvalidatePrepared();
            dimmer.Hide();
        }
        catch (Exception error) when (IsDocumentError(error))
        {
            Debug.WriteLine(error);
            ClearWord();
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
            enabled = false;
            ClearWord();
            ClearUia();
            refresh.Dispose();
            wordAnimation.Dispose();
            tray.Dispose();
            menu.Dispose();
            dimmer.Dispose();
        }
        base.Dispose(disposing);
    }
}
