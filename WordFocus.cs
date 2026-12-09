using System.Runtime.InteropServices;

internal sealed class WordFocus(nint pane) : IDisposable
{
    private const int WdWithinTable = 12;
    private const int RetainedSentences = 64;
    private const int Ahead = 3;
    private const int Behind = 2;

    private readonly dynamic window = Native.WordWindow(pane);
    private readonly (nint Vertical, nint Horizontal) scrollbars = Native.WordScrollbars(pane);
    private dynamic? sentence;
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
    private sealed record PrefetchRequest(WordRange Origin, Frame Frame, nint Root, int Direction, int Ahead, int Behind,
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

    private dynamic? Sentence => sentence ??= selected is { } range
        ? window.Document.Range(range.Start, range.End) : null;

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
        Sentence is { } range && TryPoint((object)range) is Rectangle box &&
        box.Height <= lineHeight + 2 && box.IntersectsWith(viewport) ? [box] : [];

    internal void ShowIfStillOutside(Rectangle viewport, int direction)
    {
        if (Sentence is { } range &&
            (TryPoint((object)range) is not Rectangle box || !box.IntersectsWith(viewport)))
            window.ScrollIntoView(range, direction < 0);
    }

    internal bool Pick(Point point)
    {
        dynamic hit = window.RangeFromPoint(point.X, point.Y);
        if (hit is null) return false;
        try
        {
            if ((int)hit.StoryType != 1) return false; // wdMainTextStory
            dynamic candidate = hit.Duplicate;
            candidate.Collapse(1); // wdCollapseStart
            candidate.Expand(3); // wdSentence
            if (!Trim(candidate)) return false;
            Select(candidate);
            return true;
        }
        catch (Microsoft.CSharp.RuntimeBinder.RuntimeBinderException)
        {
            return false; // RangeFromPoint can return a Shape.
        }
    }

    internal bool Move(int direction, Rectangle viewport, bool autoScroll, Action onScroll)
    {
        if (Sentence is not { } current) return false;
        dynamic document = current.Document;
        int currentStart = current.Start;
        int currentEnd = current.End;
        dynamic? candidate = FindAdjacent((object)document, (int)document.Content.End, currentStart, currentEnd, direction);
        if (candidate is null || !autoScroll && !Measure((object)candidate).Any(box => box.IntersectsWith(viewport)))
            return false;

        object previous = current;
        bool nearTable = autoScroll && (IsNearTable((object)current) || IsNearTable((object)candidate));
        Select(candidate);
        if (nearTable) RevealAtEdge(previous, direction, viewport, onScroll);
        else if (autoScroll) Center(viewport, onScroll);
        return true;
    }

    private static bool IsNearTable(object rangeObject, WordRange? bounds = null,
        List<(WordRange Range, bool NearTable)>? paragraphsChecked = null)
    {
        if (bounds is { } sentence && paragraphsChecked is not null)
            foreach (var entry in paragraphsChecked)
                if (entry.Range.Start <= sentence.Start && sentence.End <= entry.Range.End) return entry.NearTable;

        dynamic range = rangeObject;
        if ((bool)range.Information[WdWithinTable]) return true;

        dynamic paragraphs = range.Paragraphs;
        dynamic first = paragraphs.First;
        if (bounds is { } candidate && paragraphsChecked is not null)
        {
            dynamic paragraph = first.Range;
            int end = paragraph.End;
            // Reuse the result for sentences contained in this paragraph, excluding its end marker.
            if (candidate.End < end)
            {
                bool nearTable = AdjacentParagraphIsTable(first, -1) || AdjacentParagraphIsTable(first, 1);
                paragraphsChecked.Add((new WordRange((int)paragraph.Start, end - 1), nearTable));
                return nearTable;
            }
        }
        return AdjacentParagraphIsTable(first, -1) || AdjacentParagraphIsTable(paragraphs.Last, 1);
    }

    private static bool AdjacentParagraphIsTable(dynamic paragraph, int direction)
    {
        // Skip blank spacer paragraphs without traversing long runs of empty document content.
        for (int index = 0; index < 8; index++)
        {
            paragraph = direction < 0 ? paragraph.Previous(1) : paragraph.Next(1);
            if (paragraph is null) return false;

            dynamic range = paragraph.Range;
            string text = range.Text ?? "";
            // An end-of-row paragraph can contain a cell marker even when Word reports it as outside the table.
            if (text.Contains('\a') || (bool)range.Information[WdWithinTable]) return true;
            if (!text.All(IsSeparator)) return false;
        }
        return false;
    }

    private void RevealAtEdge(object previous, int direction, Rectangle viewport, Action onScroll)
    {
        var anchors = Anchors();
        if (VerticallyVisible(anchors.Start, viewport) && VerticallyVisible(anchors.End, viewport)) return;

        bool nearEdge = VerticallyVisible(anchors.Start, viewport) || VerticallyVisible(anchors.End, viewport);
        if (nearEdge)
            direction = VerticallyVisible(anchors.Start, viewport) ? 1 : -1;
        else
        {
            var origin = RangeAnchors(previous);
            var edge = direction > 0 ? origin.End : origin.Start;
            nearEdge = VerticallyVisible(edge, viewport) && edge is Rectangle bounds &&
                (direction > 0 ? viewport.Bottom - bounds.Bottom : bounds.Top - viewport.Top) < viewport.Height / 3;
        }

        onScroll();
        if (nearEdge)
        {
            dynamic pane = window.ActivePane;
            for (int attempt = 0; attempt < 3; attempt++)
            {
                Scroll(pane, direction, lines: 2);
                var visible = Anchors();
                if (VerticallyVisible(direction > 0 ? visible.End : visible.Start, viewport)) return;
                if (anchors != (null, null) && visible == anchors) break;
                anchors = visible;
            }
        }

        // A range far from the viewport can still require Word to jump directly to it.
        window.ScrollIntoView(Sentence, direction < 0);
    }

    private static bool VerticallyVisible(Rectangle? rectangle, Rectangle viewport) =>
        rectangle is Rectangle bounds && bounds.Top >= viewport.Top && bounds.Bottom <= viewport.Bottom;

    private void Select(object range)
    {
        sentence = range;
        selected = Offsets((dynamic)range);
        InvalidatePrepared();
    }

    private static WordRange Offsets(dynamic range) => new((int)range.Start, (int)range.End);

    internal void PreloadNeighbors(nint root, int direction, bool autoScroll, bool afterScroll, Action<Action> post)
    {
        if (selected is not { } origin || measured is not { } frame || requestedFrom == origin) return;
        if (HasPreparedAhead(origin, frame.Layout, direction, Ahead - 1) &&
            HasPreparedAhead(origin, frame.Layout, -direction, Behind - 1)) return;

        TrimPrepared(prepared, origin);
        requestedFrom = origin;
        lock (preloadGate)
        {
            pending = new PrefetchRequest(origin, frame, root, direction, afterScroll ? Ahead - 1 : Ahead,
                afterScroll ? Behind - 1 : Behind, autoScroll, layoutVersion, post);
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
            catch (Exception error) when (error is COMException or InvalidOperationException or InvalidCastException or
                Microsoft.CSharp.RuntimeBinder.RuntimeBinderException)
            {
                // The document may be changing or Word may be busy in the foreground.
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
        dynamic document = window.Document;
        var origin = request.Origin;
        TrimPrepared(known, origin);
        var paragraphsChecked = new List<(WordRange Range, bool NearTable)>();
        if (!known.TryGetValue(origin, out var center))
        {
            bool nearTable = request.AutoScroll &&
                IsNearTable((object)document.Range(origin.Start, origin.End), origin, paragraphsChecked);
            known[origin] = center = new PreparedSentence(origin, nearTable, request.Frame);
        }
        else if (center.Frame.IsVisibleAt(layout) is null)
            center.Frame = request.Frame;

        var forward = center;
        var backward = center;
        int lineHeight = request.Frame.Anchors.Start?.Height ?? request.Frame.Anchors.End?.Height ?? 22;
        int? documentEnd = null;
        for (int distance = 0; distance < request.Ahead && (forward is not null || distance < request.Behind && backward is not null) &&
            Current(); distance++)
        {
            if (forward is not null)
                forward = ReadNext(forward, request.Direction);
            if (distance < request.Behind && backward is not null && Current())
                backward = ReadNext(backward, -request.Direction);
        }

        PreparedSentence? ReadNext(PreparedSentence source, int direction)
        {
            if ((direction > 0 ? source.Next : source.Previous) is { } adjacent &&
                known.TryGetValue(adjacent, out var existing))
            {
                bool? visible = existing.Frame.IsVisibleAt(layout);
                if (visible is null)
                {
                    object adjacentRange = document.Range(adjacent.Start, adjacent.End);
                    var frame = MeasurePrepared((object)document, adjacent, adjacentRange, layout, lineHeight);
                    if (!Current()) return null;
                    existing.Frame = frame;
                    visible = frame.IsVisible;
                    Publish(source, existing);
                }
                return visible.Value ? existing : null;
            }

            documentEnd ??= (int)document.Content.End;
            object? candidate = FindAdjacent((object)document, documentEnd.Value, source.Range.Start, source.Range.End,
                direction, attempts: 6);
            if (candidate is null) return null;
            WordRange range = Offsets((dynamic)candidate);
            if (!known.TryGetValue(range, out var target))
            {
                Frame frame = MeasurePrepared((object)document, range, candidate, layout, lineHeight);
                bool nearTable = request.AutoScroll && IsNearTable(candidate, range, paragraphsChecked);
                if (!Current()) return null;
                known[range] = target = new PreparedSentence(range, nearTable, frame);
            }
            else
            {
                var frame = target.Frame.IsVisibleAt(layout) is null
                    ? MeasurePrepared((object)document, range, candidate, layout, lineHeight) : target.Frame;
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
        var anchors = RangeAnchors(documentObject, bounds.Start, bounds.End);
        var fragments = new List<Rectangle>();
        if (anchors != (null, null))
            MeasureSegment(documentObject, bounds.Start, bounds.End, anchors.Start, anchors.End, fragments);
        return new Frame(layout, anchors, fragments.ToArray());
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

    private static object? FindAdjacent(object documentObject, int limit, int currentStart, int currentEnd, int direction,
        int attempts = int.MaxValue)
    {
        dynamic document = documentObject;
        int position = direction > 0 ? currentEnd : currentStart - 1;

        while (position >= 0 && position < limit - 1 && attempts-- > 0)
        {
            dynamic candidate = document.Range(position, position);
            candidate.Expand(3);
            int next = direction > 0 ? Math.Max(position + 1, (int)candidate.End)
                : Math.Min(position - 1, (int)candidate.Start - 1);
            if (Trim(candidate) && (direction > 0 ? candidate.Start > currentStart : candidate.Start < currentStart))
                return candidate;
            position = next;
        }

        return null;
    }

    private static bool Trim(dynamic range)
    {
        // Word can return a two-character cell marker for one document position.
        string text = range.Text ?? "";
        if (text.All(IsSeparator)) return false;
        if (!IsSeparator(text[0]) && !IsSeparator(text[^1])) return true;
        int start = range.Start;
        int end = range.End;
        dynamic document = range.Document;
        if (IsSeparator(text[0]))
            while (start < end && IsSeparatorRange(document.Range(start, start + 1).Text)) start++;
        if (IsSeparator(text[^1]))
            while (end > start && IsSeparatorRange(document.Range(end - 1, end).Text)) end--;
        range.SetRange(start, end);
        return start < end;
    }

    private static bool IsSeparator(char value) => char.IsWhiteSpace(value) || value == '\a';
    private static bool IsSeparatorRange(string? text) => text is null || text.All(IsSeparator);

    private Rectangle? TryPoint(object range)
    {
        try
        {
            int x = 0, y = 0, width = 0, height = 0;
            window.GetPoint(ref x, ref y, ref width, ref height, range);
            if (height <= 0) return null;
            return new Rectangle(x, y, Math.Max(width, 1), height);
        }
        catch (COMException)
        {
            return null; // Word reports an error for ranges outside the viewport.
        }
    }

    internal (Rectangle? Start, Rectangle? End) Anchors() =>
        Sentence is { } range ? RangeAnchors((object)range) : (null, null);

    private (Rectangle? Start, Rectangle? End) RangeAnchors(object rangeObject)
    {
        dynamic range = rangeObject;
        int start = range.Start;
        int end = range.End;
        return RangeAnchors((object)range.Document, start, end);
    }

    private (Rectangle? Start, Rectangle? End) RangeAnchors(object documentObject, int start, int end)
    {
        if (end <= start) return (null, null);
        dynamic document = documentObject;
        return (TryPoint(document.Range(start, start + 1)), TryPoint(document.Range(end - 1, end)));
    }

    internal Rectangle[] Measure((Rectangle?, Rectangle?) anchors) =>
        Sentence is { } range ? Measure((object)range, anchors).ToArray() : [];

    private List<Rectangle> Measure(object range, (Rectangle? Start, Rectangle? End)? anchors = null)
    {
        dynamic target = range;
        var fragments = new List<Rectangle>();
        int start = target.Start;
        int end = target.End;
        var endpoints = anchors ?? RangeAnchors(range);
        MeasureSegment(target.Document, start, end, endpoints.Start, endpoints.End, fragments);
        return fragments;
    }

    private void MeasureSegment(object documentObject, int start, int end,
        Rectangle? first, Rectangle? last, List<Rectangle> fragments)
    {
        if (start >= end) return;
        dynamic document = documentObject;
        if (end - start == 1)
        {
            if (first is Rectangle character) fragments.Add(character);
            return;
        }

        if (first is Rectangle a && last is Rectangle b &&
            a.Top < b.Bottom && b.Top < a.Bottom &&
            TryPoint(document.Range(start, end)) is Rectangle line &&
            line.Height <= Math.Max(a.Height, b.Height) + 2)
        {
            fragments.Add(line);
            return;
        }

        var middle = start + (end - start) / 2;
        var leftEnd = middle - start == 1 ? first : TryPoint(document.Range(middle - 1, middle));
        var rightStart = end - middle == 1 ? last : TryPoint(document.Range(middle, middle + 1));
        MeasureSegment(documentObject, start, middle, first, leftEnd, fragments);
        MeasureSegment(documentObject, middle, end, rightStart, last, fragments);
    }

    private void Center(Rectangle viewport, Action onScroll)
    {
        if (Sentence is not { } range) return;
        dynamic paneObject = window.ActivePane;
        var anchors = Anchors();
        bool scrolling = false;
        void BeforeScroll()
        {
            if (scrolling) return;
            scrolling = true;
            onScroll();
        }
        if (anchors.Start is null || anchors.End is null)
        {
            int start = range.Start;
            int end = range.End;
            int middle = start + (end - start) / 2;
            BeforeScroll();
            window.ScrollIntoView(range.Document.Range(middle, middle + 1), true);
            anchors = Anchors();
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
            anchors = Anchors();
        }
    }

    private static void Scroll(dynamic paneObject, int direction, int lines = 1)
    {
        if (direction > 0) paneObject.SmallScroll(lines, 0, 0, 0);
        else paneObject.SmallScroll(0, lines, 0, 0);
    }
}
