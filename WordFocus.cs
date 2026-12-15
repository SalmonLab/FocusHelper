using System.Reflection;
using System.Runtime.InteropServices;

internal sealed class WordFocus(nint pane) : IDisposable
{
    private const int WdWithinTable = 12;
    private const int RetainedSentences = 64;
    private const int Ahead = 2;
    private const int Behind = 1;
    private static readonly ParameterModifier[] GetPointByRef = [PointParameters()];

    private readonly object window = Native.WordWindow(pane);
    private readonly (nint Vertical, nint Horizontal) scrollbars = Native.WordScrollbars(pane);
    private object? sentence;
    private WordRange? selected;
    private Frame? measured;
    private readonly Dictionary<WordRange, PreparedSentence> prepared = [];
    private readonly object preloadGate = new();
    private Thread? preloadWorker;
    private PrefetchRequest? pending;
    private WordRange? requestedFrom;
    private int layoutVersion;
    private bool disposed;

    private readonly record struct WordRange(int Start, int End);
    internal readonly record struct SelectionGeometry(object Document, int Start, int End);
    private sealed record PrefetchRequest(WordRange Origin, Frame Frame, nint Root, int Direction,
        bool AutoScroll, int Version, Action<Action> Post);
    private sealed class PreparedSentence(WordRange range, bool nearTable, Frame frame)
    {
        internal WordRange Range { get; } = range;
        internal bool NearTable { get; } = nearTable;
        internal Frame Frame { get; set; } = frame;
        internal WordRange? Previous { get; set; }
        internal WordRange? Next { get; set; }
    }

    internal readonly record struct Layout(Rectangle Viewport, Native.ScrollPosition Vertical,
        Native.ScrollPosition? Horizontal);
    internal sealed record Frame(Layout Layout, (Rectangle? Start, Rectangle? End) Anchors, Rectangle[] Fragments)
    {
        internal bool IsVisible => Fragments.Any(Layout.Viewport.IntersectsWith);

        internal Frame? AtLayout(Layout layout)
        {
            if (Layout == layout) return this;
            if (OffsetTo(layout) is not int offset) return null;
            Rectangle Shift(Rectangle box) => new(box.X, box.Y + offset, box.Width, box.Height);
            return new Frame(layout, (Shift(Anchors.Start!.Value), Shift(Anchors.End!.Value)),
                Fragments.Select(Shift).ToArray());
        }

        internal bool? IsVisibleAt(Layout layout)
        {
            if (Layout == layout) return IsVisible;
            if (OffsetTo(layout) is not int offset) return null;
            var viewport = layout.Viewport;
            return Fragments.Any(box => box.Top + offset < viewport.Bottom && box.Bottom + offset > viewport.Top);
        }

        private int? OffsetTo(Layout layout)
        {
            if (Layout.Viewport != layout.Viewport || Layout.Horizontal != layout.Horizontal ||
                Layout.Vertical with { Position = layout.Vertical.Position } != layout.Vertical ||
                layout.Vertical.Page <= 0 || Anchors.Start is not Rectangle start || Anchors.End is not Rectangle end ||
                !Layout.Viewport.Contains(start) || !Layout.Viewport.Contains(end) ||
                Fragments.Length == 0 || !Fragments.All(Layout.Viewport.Contains)) return null;

            return (int)Math.Round((Layout.Vertical.Position - layout.Vertical.Position) *
                (double)layout.Viewport.Height / layout.Vertical.Page);
        }
    }
    internal sealed record ScrollPlan(nint Scrollbar, int From, int To, Frame Target, int LineHeight);

    internal nint Pane { get; } = pane;
    internal bool HasSentence => selected is not null;

    // IDispatch may surface the same provider failure directly or via reflection.
    internal static bool IsProviderError(Exception error) => error.GetBaseException() is
        COMException or InvalidComObjectException or InvalidOperationException or InvalidCastException
        or MissingMemberException or UnauthorizedAccessException or ArgumentException;

    internal static bool IsBusy(Exception error) => error.GetBaseException() is COMException
    {
        HResult: unchecked((int)0x80010001) or unchecked((int)0x8001010A) // RPC_E_CALL_REJECTED / SERVERCALL_RETRYLATER
    };

    private object? Sentence => sentence ??= selected is { } range
        ? GetRange(Get<object>(window, "Document"), range.Start, range.End) : null;

    internal Layout? ReadLayout(Rectangle viewport) =>
        Native.ScrollbarPosition(scrollbars.Vertical) is { } vertical
            ? new Layout(viewport, vertical, Native.ScrollbarPosition(scrollbars.Horizontal)) : null;

    internal void InvalidatePrepared()
    {
        Interlocked.Increment(ref layoutVersion);
        prepared.Clear();
        measured = null;
        requestedFrom = null;
    }

    internal void RememberFrame(Rectangle viewport, (Rectangle?, Rectangle?) anchors, Rectangle[] fragments)
    {
        if (ReadLayout(viewport) is { } layout)
        {
            if (measured is { } old && (old.Layout != layout || old.Anchors != anchors))
                InvalidatePrepared();
            measured = new Frame(layout, anchors, fragments);
        }
    }

    internal bool FrameIsCurrent(Rectangle viewport, bool displayed) =>
        measured is { } frame && (displayed || frame.Fragments.Length == 0) && ReadLayout(viewport) == frame.Layout;

    internal Frame? FinishOwnScroll(Rectangle viewport, int expectedPosition)
    {
        measured = null;
        requestedFrom = null;
        if (selected is not { } range || !prepared.TryGetValue(range, out var target) ||
            ReadLayout(viewport) is not { } layout || Math.Abs(layout.Vertical.Position - expectedPosition) > 1 ||
            target.Frame.AtLayout(layout) is not { IsVisible: true } frame)
            return null;

        // Retain the original measurements in the cache so rounding does not accumulate.
        measured = frame;
        return frame;
    }

    internal bool TryMovePrepared(int direction, Rectangle viewport, bool autoScroll, out Frame? frame, out ScrollPlan? plan)
    {
        frame = null;
        plan = null;
        if (measured is not { } source || selected is not { } range || !prepared.TryGetValue(range, out var origin) ||
            (direction < 0 ? origin.Previous : origin.Next) is not { } neighbor ||
            !prepared.TryGetValue(neighbor, out var target) ||
            ReadLayout(viewport) != source.Layout || target.Frame.AtLayout(source.Layout) is not { } destination)
            return false;

        if (!autoScroll && !destination.IsVisible) return true;
        if (autoScroll && !PlanScroll(source, destination, origin.NearTable || target.NearTable, direction, out plan))
            return false;

        selected = target.Range;
        sentence = null;
        measured = destination;
        frame = destination;
        return true;
    }

    private bool PlanScroll(Frame origin, Frame target, bool edgeOnly, int direction, out ScrollPlan? plan)
    {
        plan = null;
        var layout = target.Layout;
        var viewport = layout.Viewport;
        var anchors = target.Anchors;
        bool startVisible = VerticallyVisible(anchors.Start, viewport);
        bool endVisible = VerticallyVisible(anchors.End, viewport);
        int pixels;
        int lineHeight = origin.Anchors.Start?.Height ?? origin.Anchors.End?.Height ?? 22;

        if (startVisible && endVisible)
        {
            if (edgeOnly) return true;
            pixels = (anchors.Start!.Value.Top + anchors.End!.Value.Bottom - viewport.Top - viewport.Bottom) / 2;
            if (Math.Abs(pixels) < lineHeight / 2) return true;
        }
        else
        {
            if (startVisible != endVisible) direction = startVisible ? 1 : -1;
            var edge = direction > 0 ? origin.Anchors.End : origin.Anchors.Start;
            if (startVisible == endVisible && (!VerticallyVisible(edge, viewport) || edge is not Rectangle bounds ||
                (direction > 0 ? viewport.Bottom - bounds.Bottom : bounds.Top - viewport.Top) > lineHeight * 4))
                return false;
            pixels = direction * Math.Max(24, lineHeight * 2);
        }

        var scroll = layout.Vertical;
        if (scroll.Page <= 0 || scroll.Maximum > ushort.MaxValue) return false;
        int destination = Math.Clamp(scroll.Position + (int)Math.Round(pixels * (double)scroll.Page / viewport.Height),
            scroll.Minimum, Math.Max(scroll.Minimum, scroll.Maximum - scroll.Page + 1));
        if (destination != scroll.Position)
            plan = new ScrollPlan(scrollbars.Vertical, scroll.Position, destination, target, lineHeight);
        return plan is not null || target.IsVisible;
    }

    internal Rectangle[] TryMeasureLine(int lineHeight, Rectangle viewport) =>
        Sentence is { } range && TryPoint(range) is Rectangle box &&
        box.Height <= lineHeight + 2 && box.IntersectsWith(viewport) ? [box] : [];

    internal void ShowIfStillOutside(Rectangle viewport, int direction)
    {
        if (Sentence is { } range &&
            (TryPoint(range) is not Rectangle box || !box.IntersectsWith(viewport)))
            Call(window, "ScrollIntoView", range, direction < 0);
    }

    internal bool Pick(Point point)
    {
        object? hit = Call(window, "RangeFromPoint", point.X, point.Y);
        if (hit is null) return false;
        try
        {
            if (Get<int>(hit, "StoryType") != 1) return false; // wdMainTextStory
        }
        catch (Exception error) when (error.GetBaseException() is MissingMemberException or
            COMException { HResult: unchecked((int)0x80020006) or unchecked((int)0x80020003) })
        {
            return false; // RangeFromPoint can return a Shape.
        }
        Call(hit, "Collapse", 1); // wdCollapseStart
        Call(hit, "Expand", 3); // wdSentence
        if (Trim(hit, Offsets(hit)) is not { } bounds) return false;
        Select(hit, bounds);
        return true;
    }

    internal bool Move(int direction, Rectangle viewport, bool autoScroll, Action onScroll)
    {
        if (Sentence is not { } current) return false;
        object document = Get<object>(current, "Document");
        if (FindAdjacent(document, DocumentEnd(document), Offsets(current), direction) is not { } next ||
            !autoScroll && !MeasureRange(document, next.Bounds, RangeAnchors(document, next.Bounds)).Any(viewport.IntersectsWith))
            return false;

        bool nearTable = autoScroll && (IsNearTable(current) || IsNearTable(next.Range));
        Select(next.Range, next.Bounds);
        if (nearTable) RevealAtEdge(current, direction, viewport, onScroll);
        else if (autoScroll) Center(viewport, onScroll);
        return true;
    }

    private static bool IsNearTable(object rangeObject, WordRange? bounds = null,
        List<(WordRange Range, bool NearTable)>? paragraphsChecked = null)
    {
        if (bounds is { } sentence && paragraphsChecked is not null)
            foreach (var entry in paragraphsChecked)
                if (entry.Range.Start <= sentence.Start && sentence.End <= entry.Range.End) return entry.NearTable;

        if (Get<bool>(rangeObject, "Information", WdWithinTable)) return true;

        object paragraphs = Get<object>(rangeObject, "Paragraphs");
        object first = Get<object>(paragraphs, "First");
        if (bounds is { } candidate && paragraphsChecked is not null)
        {
            object paragraph = Get<object>(first, "Range");
            int end = Get<int>(paragraph, "End");
            // Reuse the result for sentences contained in this paragraph, excluding its end marker.
            if (candidate.End < end)
            {
                bool nearTable = AdjacentParagraphIsTable(first, -1) || AdjacentParagraphIsTable(first, 1);
                paragraphsChecked.Add((new WordRange(Get<int>(paragraph, "Start"), end - 1), nearTable));
                return nearTable;
            }
        }
        return AdjacentParagraphIsTable(first, -1) || AdjacentParagraphIsTable(Get<object>(paragraphs, "Last"), 1);
    }

    private static bool AdjacentParagraphIsTable(object paragraph, int direction)
    {
        // Skip blank spacer paragraphs without traversing long runs of empty document content.
        for (int index = 0; index < 8; index++)
        {
            if (Call(paragraph, direction < 0 ? "Previous" : "Next", 1) is not { } neighbor) return false;
            paragraph = neighbor;

            object range = Get<object>(paragraph, "Range");
            string text = Get<string?>(range, "Text") ?? "";
            // An end-of-row paragraph can contain a cell marker even when Word reports it as outside the table.
            if (text.Contains('\a') || Get<bool>(range, "Information", WdWithinTable)) return true;
            if (!text.All(IsSeparator)) return false;
        }
        return false;
    }

    private void RevealAtEdge(object previous, int direction, Rectangle viewport, Action onScroll)
    {
        var anchors = Anchors(ReadSelectionGeometry());
        if (VerticallyVisible(anchors.Start, viewport) && VerticallyVisible(anchors.End, viewport)) return;

        bool nearEdge = VerticallyVisible(anchors.Start, viewport) || VerticallyVisible(anchors.End, viewport);
        if (nearEdge)
            direction = VerticallyVisible(anchors.Start, viewport) ? 1 : -1;
        else
        {
            var origin = Anchors(ReadGeometry(previous));
            var edge = direction > 0 ? origin.End : origin.Start;
            nearEdge = VerticallyVisible(edge, viewport) && edge is Rectangle bounds &&
                (direction > 0 ? viewport.Bottom - bounds.Bottom : bounds.Top - viewport.Top) < viewport.Height / 3;
        }

        onScroll();
        if (nearEdge)
        {
            object pane = Get<object>(window, "ActivePane");
            for (int attempt = 0; attempt < 3; attempt++)
            {
                Scroll(pane, direction, lines: 2);
                var visible = Anchors(ReadSelectionGeometry());
                if (VerticallyVisible(direction > 0 ? visible.End : visible.Start, viewport)) return;
                if (anchors != (null, null) && visible == anchors) break;
                anchors = visible;
            }
        }

        // A range far from the viewport can still require Word to jump directly to it.
        Call(window, "ScrollIntoView", Sentence, direction < 0);
    }

    private static bool VerticallyVisible(Rectangle? rectangle, Rectangle viewport) =>
        rectangle is Rectangle bounds && bounds.Top >= viewport.Top && bounds.Bottom <= viewport.Bottom;

    private void Select(object range, WordRange bounds)
    {
        sentence = range;
        selected = bounds;
        InvalidatePrepared();
    }

    private static WordRange Offsets(object range) => new(Get<int>(range, "Start"), Get<int>(range, "End"));

    internal void PreloadNeighbors(nint root, int direction, bool autoScroll, Action<Action> post)
    {
        if (selected is not { } origin || measured is not { } frame || requestedFrom == origin) return;
        if (HasPreparedAhead(origin, frame.Layout, direction, Ahead) &&
            HasPreparedAhead(origin, frame.Layout, -direction, Behind)) return;

        TrimPrepared(prepared, origin);
        requestedFrom = origin;
        lock (preloadGate)
        {
            pending = new PrefetchRequest(origin, frame, root, direction, autoScroll, layoutVersion, post);
            if (preloadWorker is null)
            {
                preloadWorker = new Thread(PreloadLoop) { IsBackground = true, Name = "FocusHelper Word prefetch" };
                preloadWorker.SetApartmentState(ApartmentState.STA);
                preloadWorker.Start();
            }
            Monitor.Pulse(preloadGate);
        }
    }

    private bool HasPreparedAhead(WordRange range, Layout layout, int direction, int count)
    {
        while (count-- > 0)
        {
            if (!prepared.TryGetValue(range, out var node) ||
                (direction < 0 ? node.Previous : node.Next) is not { } neighbor ||
                !prepared.TryGetValue(neighbor, out var target) ||
                target.Frame.IsVisibleAt(layout) is not bool visible) return false;
            if (!visible) return true;
            range = neighbor;
        }
        return true;
    }

    private void PreloadLoop()
    {
        WordFocus? reader = null;
        var known = new Dictionary<WordRange, PreparedSentence>();
        int version = -1;
        while (true)
        {
            PrefetchRequest request;
            lock (preloadGate)
            {
                while (!disposed && pending is null) Monitor.Wait(preloadGate);
                if (disposed) return;
                request = pending!;
                pending = null;
            }
            if (version != request.Version)
            {
                known.Clear();
                version = request.Version;
            }
            try
            {
                reader ??= new WordFocus(Pane);
                reader.BuildPrefetch(this, request, known);
            }
            catch (Exception error) when (IsProviderError(error))
            {
                // A disconnected proxy must not poison future requests on this STA.
                reader = null;
                known.Clear();
                System.Diagnostics.Debug.WriteLine(error);
            }
        }
    }

    private void BuildPrefetch(WordFocus owner, PrefetchRequest request, Dictionary<WordRange, PreparedSentence> known)
    {
        var layout = request.Frame.Layout;
        bool Current() => Volatile.Read(ref owner.layoutVersion) == request.Version &&
            Native.GetForegroundWindow() == request.Root &&
            ReadLayout(Native.ClientBounds(Pane)) == layout;
        if (!Current()) return;
        object document = Get<object>(window, "Document");
        var origin = request.Origin;
        TrimPrepared(known, origin);
        var paragraphsChecked = new List<(WordRange Range, bool NearTable)>();
        if (!known.TryGetValue(origin, out var center))
        {
            bool nearTable = request.AutoScroll &&
                IsNearTable(GetRange(document, origin.Start, origin.End), origin, paragraphsChecked);
            known[origin] = center = new PreparedSentence(origin, nearTable, request.Frame);
        }
        else if (center.Frame.IsVisibleAt(layout) is null)
            center.Frame = request.Frame;

        int lineHeight = request.Frame.Anchors.Start?.Height ?? request.Frame.Anchors.End?.Height ?? 22;
        int? documentEnd = null;
        var forward = ReadNext(center, request.Direction);
        if (Current()) ReadNext(center, -request.Direction);
        if (forward is not null && Current()) ReadNext(forward, request.Direction);

        PreparedSentence? ReadNext(PreparedSentence source, int direction)
        {
            if ((direction > 0 ? source.Next : source.Previous) is { } adjacent &&
                known.TryGetValue(adjacent, out var existing))
            {
                bool? visible = existing.Frame.IsVisibleAt(layout);
                if (visible is null)
                {
                    object adjacentRange = GetRange(document, adjacent.Start, adjacent.End);
                    var frame = MeasurePrepared(document, adjacent, adjacentRange, layout, lineHeight);
                    if (!Current()) return null;
                    existing.Frame = frame;
                    visible = frame.IsVisible;
                    Publish(source, existing);
                }
                return visible.Value ? existing : null;
            }

            documentEnd ??= DocumentEnd(document);
            if (FindAdjacent(document, documentEnd.Value, source.Range, direction, attempts: 6) is not { } next)
                return null;
            var (candidate, range) = next;
            if (!known.TryGetValue(range, out var target))
            {
                Frame frame = MeasurePrepared(document, range, candidate, layout, lineHeight);
                if (!Current()) return null;
                bool nearTable = request.AutoScroll && IsNearTable(candidate, range, paragraphsChecked);
                if (!Current()) return null;
                known[range] = target = new PreparedSentence(range, nearTable, frame);
            }
            else
            {
                var frame = target.Frame.IsVisibleAt(layout) is null
                    ? MeasurePrepared(document, range, candidate, layout, lineHeight) : target.Frame;
                if (!Current()) return null;
                target.Frame = frame;
            }
            if (direction > 0) { source.Next = range; target.Previous = source.Range; }
            else { source.Previous = range; target.Next = source.Range; }
            Publish(source, target);
            return target.Frame.IsVisibleAt(layout) == true ? target : null;
        }

        void Publish(PreparedSentence source, PreparedSentence target)
        {
            var from = Copy(source);
            var to = Copy(target);
            request.Post(() =>
            {
                if (owner.layoutVersion != request.Version) return;
                owner.Store(from);
                owner.Store(to);
            });
        }
    }

    private Frame MeasurePrepared(object documentObject, WordRange bounds, object range, Layout layout, int lineHeight)
    {
        if (TryPoint(range) is Rectangle line && line.Height <= lineHeight + 2)
            return new Frame(layout, (line, line), [line]);
        var anchors = RangeAnchors(documentObject, bounds);
        return new Frame(layout, anchors, anchors == (null, null) ? [] : MeasureRange(documentObject, bounds, anchors));
    }

    private static PreparedSentence Copy(PreparedSentence sentence) =>
        new(sentence.Range, sentence.NearTable, sentence.Frame) { Previous = sentence.Previous, Next = sentence.Next };

    private static void TrimPrepared(Dictionary<WordRange, PreparedSentence> cache, WordRange origin)
    {
        if (cache.Count <= RetainedSentences * 2) return;
        foreach (var range in cache.Keys.OrderBy(range => Math.Abs(range.Start - origin.Start))
            .Skip(RetainedSentences).ToArray())
            cache.Remove(range);
    }

    private void Store(PreparedSentence value)
    {
        if (prepared.TryGetValue(value.Range, out var old))
        {
            value.Previous ??= old.Previous;
            value.Next ??= old.Next;
        }
        prepared[value.Range] = value;
    }

    public void Dispose()
    {
        InvalidatePrepared();
        lock (preloadGate)
        {
            disposed = true;
            pending = null;
            Monitor.Pulse(preloadGate);
        }
    }

    private static (object Range, WordRange Bounds)? FindAdjacent(object document, int limit, WordRange current, int direction,
        int attempts = int.MaxValue)
    {
        int position = direction > 0 ? current.End : current.Start - 1;

        while (position >= 0 && position < limit - 1 && attempts-- > 0)
        {
            object candidate = GetRange(document, position, position);
            Call(candidate, "Expand", 3);
            var bounds = Offsets(candidate);
            int next = direction > 0 ? Math.Max(position + 1, bounds.End) : Math.Min(position - 1, bounds.Start - 1);
            if (Trim(candidate, bounds, document) is { } trimmed &&
                (direction > 0 ? trimmed.Start > current.Start : trimmed.Start < current.Start))
                return (candidate, trimmed);
            position = next;
        }

        return null;
    }

    private static WordRange? Trim(object range, WordRange bounds, object? document = null)
    {
        // Word can return a two-character cell marker for one document position.
        string text = Get<string?>(range, "Text") ?? "";
        if (text.All(IsSeparator)) return null;
        if (!IsSeparator(text[0]) && !IsSeparator(text[^1])) return bounds;
        int start = bounds.Start;
        int end = bounds.End;
        document ??= Get<object>(range, "Document");
        if (IsSeparator(text[0]))
            while (start < end && IsSeparatorRange(Get<string?>(GetRange(document, start, start + 1), "Text"))) start++;
        if (IsSeparator(text[^1]))
            while (end > start && IsSeparatorRange(Get<string?>(GetRange(document, end - 1, end), "Text"))) end--;
        if (start >= end) return null;
        Call(range, "SetRange", start, end);
        return new WordRange(start, end);
    }

    private static bool IsSeparator(char value) => char.IsWhiteSpace(value) || value == '\a';
    private static bool IsSeparatorRange(string? text) => text is null || text.All(IsSeparator);

    private Rectangle? TryPoint(object range)
    {
        try
        {
            object[] args = [0, 0, 0, 0, range];
            window.GetType().InvokeMember("GetPoint", BindingFlags.InvokeMethod, null, window, args, GetPointByRef, null, null);
            int x = (int)args[0], y = (int)args[1], width = (int)args[2], height = (int)args[3];
            if (height <= 0) return null;
            return new Rectangle(x, y, Math.Max(width, 1), height);
        }
        catch (Exception error) when (error.GetBaseException() is COMException com &&
            !IsBusy(com) && com.HResult != unchecked((int)0x80010108))
        {
            // Offscreen ranges have no coordinates. Busy/disconnected calls must not be cached as offscreen.
            return null;
        }
    }

    private static ParameterModifier PointParameters()
    {
        var modifier = new ParameterModifier(5);
        for (int index = 0; index < 4; index++) modifier[index] = true;
        return modifier;
    }

    // Invoke Word's IDispatch directly so the first click does not initialize a dynamic binder at each call site.
    private static T Get<T>(object target, string property, params object[] args) =>
        (T)(target.GetType().InvokeMember(property, BindingFlags.GetProperty, null, target, args)
            ?? (property == "Text" ? "" : throw new InvalidOperationException("Word property unavailable.")));

    private static object? Call(object target, string method, params object?[] args) =>
        target.GetType().InvokeMember(method, BindingFlags.InvokeMethod, null, target, args);

    private static int DocumentEnd(object document) => Get<int>(Get<object>(document, "Content"), "End");

    private static object GetRange(object document, int start, int end) => Call(document, "Range", start, end)
        ?? throw new InvalidOperationException("Word range unavailable.");

    internal SelectionGeometry? ReadSelectionGeometry()
    {
        if (Sentence is not { } range) return null;
        var geometry = ReadGeometry(range);
        // A live Word range follows edits. Keep the prefetch origin in sync with it.
        var bounds = new WordRange(geometry.Start, geometry.End);
        if (selected != bounds)
        {
            InvalidatePrepared();
            if (geometry.Start >= geometry.End)
            {
                selected = null;
                sentence = null;
                return null;
            }
            selected = bounds;
        }
        return geometry;
    }

    private static SelectionGeometry ReadGeometry(object range)
    {
        var bounds = Offsets(range);
        return new SelectionGeometry(Get<object>(range, "Document"), bounds.Start, bounds.End);
    }

    internal (Rectangle? Start, Rectangle? End) Anchors(SelectionGeometry? geometry) => geometry is { } range
        ? RangeAnchors(range.Document, new WordRange(range.Start, range.End)) : (null, null);

    private (Rectangle? Start, Rectangle? End) RangeAnchors(object document, WordRange bounds) => bounds.Start < bounds.End
        ? (TryPoint(GetRange(document, bounds.Start, bounds.Start + 1)), TryPoint(GetRange(document, bounds.End - 1, bounds.End)))
        : (null, null);

    internal Rectangle[] Measure(SelectionGeometry? geometry, (Rectangle?, Rectangle?) anchors) => geometry is { } range
        ? MeasureRange(range.Document, new WordRange(range.Start, range.End), anchors) : [];

    private Rectangle[] MeasureRange(object document, WordRange bounds, (Rectangle? Start, Rectangle? End) anchors)
    {
        var fragments = new List<Rectangle>();
        MeasureSegment(document, bounds.Start, bounds.End, anchors.Start, anchors.End, fragments);
        return fragments.ToArray();
    }

    private void MeasureSegment(object document, int start, int end,
        Rectangle? first, Rectangle? last, List<Rectangle> fragments)
    {
        if (start >= end) return;
        if (end - start == 1)
        {
            if (first is Rectangle character) fragments.Add(character);
            return;
        }

        if (first is Rectangle a && last is Rectangle b)
        {
            int lineHeight = Math.Max(a.Height, b.Height) + 2;
            if (SameLine(a, b) && TryPoint(GetRange(document, start, end)) is Rectangle line && line.Height <= lineHeight)
            {
                fragments.Add(line);
                return;
            }
            if (b.Top >= a.Bottom && b.Top - a.Top <= lineHeight &&
                TryMeasureTwoLines(document, start, end, a, b, lineHeight) is { } lines)
            {
                fragments.Add(lines.First);
                fragments.Add(lines.Last);
                return;
            }
        }

        var middle = start + (end - start) / 2;
        var leftEnd = middle - start == 1 ? first : TryPoint(GetRange(document, middle - 1, middle));
        var rightStart = end - middle == 1 ? last : TryPoint(GetRange(document, middle, middle + 1));
        MeasureSegment(document, start, middle, first, leftEnd, fragments);
        MeasureSegment(document, middle, end, rightStart, last, fragments);
    }

    private (Rectangle First, Rectangle Last)? TryMeasureTwoLines(object document, int start, int end,
        Rectangle first, Rectangle last, int lineHeight)
    {
        // Find the wrap with one character probe per step, then ask Word for each complete line.
        int upperLine = start, lowerLine = end - 1;
        while (lowerLine - upperLine > 1)
        {
            int middle = upperLine + (lowerLine - upperLine) / 2;
            if (TryPoint(GetRange(document, middle, middle + 1)) is not Rectangle point) return null;
            bool upper = SameLine(first, point), lower = SameLine(last, point);
            if (upper == lower) return null;
            if (upper) upperLine = middle;
            else lowerLine = middle;
        }
        if (TryPoint(GetRange(document, start, lowerLine)) is Rectangle top && top.Height <= lineHeight &&
            top.Contains(first) && TryPoint(GetRange(document, lowerLine, end)) is Rectangle bottom &&
            bottom.Height <= lineHeight && bottom.Contains(last) && !SameLine(top, bottom))
            return (top, bottom);
        return null;
    }

    private static bool SameLine(Rectangle first, Rectangle last) => first.Top < last.Bottom && last.Top < first.Bottom;

    private void Center(Rectangle viewport, Action onScroll)
    {
        if (ReadSelectionGeometry() is not { } range) return;
        object paneObject = Get<object>(window, "ActivePane");
        var anchors = Anchors(range);
        bool scrolling = false;
        void BeforeScroll()
        {
            if (scrolling) return;
            scrolling = true;
            onScroll();
        }
        if (anchors.Start is null || anchors.End is null)
        {
            int middle = range.Start + (range.End - range.Start) / 2;
            BeforeScroll();
            Call(window, "ScrollIntoView", GetRange(range.Document, middle, middle + 1), true);
            anchors = Anchors(ReadSelectionGeometry());
        }

        int? previousOffset = null;
        int previousDirection = 0;

        for (int step = 0; step < 80; step++)
        {
            int? offset = (anchors.Start, anchors.End) switch
            {
                (Rectangle first, Rectangle last) => (first.Top + last.Bottom) / 2 - (viewport.Top + viewport.Height / 2),
                (Rectangle first, null) => first.Top >= viewport.Top ? viewport.Height : null,
                (null, Rectangle last) => last.Bottom <= viewport.Bottom ? -viewport.Height : null,
                _ => null
            };
            if (offset is null || Math.Abs(offset.Value) <= 2 || offset == previousOffset) return;

            int direction = Math.Sign(offset.Value);
            if (previousOffset is int before && direction != previousDirection)
            {
                if (Math.Abs(before) < Math.Abs(offset.Value)) Scroll(paneObject, -previousDirection);
                return;
            }

            BeforeScroll();
            Scroll(paneObject, direction);
            previousOffset = offset;
            previousDirection = direction;
            anchors = Anchors(ReadSelectionGeometry());
        }
    }

    private static void Scroll(object paneObject, int direction, int lines = 1)
    {
        Call(paneObject, "SmallScroll", direction > 0 ? lines : 0, direction < 0 ? lines : 0, 0, 0);
    }
}
