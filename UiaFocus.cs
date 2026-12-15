using System.Text.RegularExpressions;
using System.Windows.Automation;
using System.Windows.Automation.Text;

internal sealed class UiaFocus
{
    private static readonly Regex SentenceEnd = new("""[。！？؟]+[」』】”’"）)]*|[.!?]+[」』】”’"）)]*(?=\s|$)|\r\n?|\n""",
        RegexOptions.CultureInvariant);
    private static readonly Condition VisibleDocument = new AndCondition(
        new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Document),
        new PropertyCondition(AutomationElement.IsOffscreenProperty, false),
        new PropertyCondition(AutomationElement.IsTextPatternAvailableProperty, true));
    private readonly AutomationElement mainDocument;
    private readonly nint editorPane;
    private AutomationElement document;
    private AutomationElement scrollElement;
    private TextPattern text;
    private ScrollPattern? scroll;
    private TextPatternRange? sentence;
    private TextPatternRange? previousSentence;
    private string? sentenceText;
    private string? previousSentenceText;
    private int direction;
    private int remainingSteps;
    private double originalPercent;
    private long settleUntil;
    private (string Text, int Offset)[] phrases = [];
    private string fullText = "";
    private int sentenceIndex = -1;
    private long indexedAt;
    private TextPatternRange? measuredSentence;
    private Rectangle[] measuredBoxes = [];
    private Rectangle[] measuredFragments = [];
    internal bool IsCentering => remainingSteps > 0;

    internal void CancelCentering()
    {
        remainingSteps = 0;
        previousSentence = null;
        previousSentenceText = null;
        settleUntil = 0;
    }

    private UiaFocus(AutomationElement document, TextPattern text, nint editorPane)
    {
        mainDocument = this.document = scrollElement = document;
        this.text = text;
        this.editorPane = editorPane;
    }

    internal static UiaFocus? Connect(nint root)
    {
        var source = AutomationElement.FromHandle(root);
        var element = Native.ClassName(root) == "Notepad"
            ? source.FindFirst(TreeScope.Descendants, new AndCondition(VisibleDocument,
                new PropertyCondition(AutomationElement.ClassNameProperty, "RichEditD2DPT")))
            : source.FindFirst(TreeScope.Descendants, VisibleDocument);
        if (element is null || !element.TryGetCurrentPattern(TextPattern.Pattern, out var pattern)) return null;
        var pane = Native.ClassName(root) == "Notepad" ? (nint)element.Current.NativeWindowHandle : 0;
        if (pane != 0 && !Native.IsChild(root, pane)) return null;
        return new UiaFocus(element, (TextPattern)pattern, pane);
    }

    internal bool HasSentence => sentence is not null;
    internal bool CanMove => HasSentence && (editorPane == 0 || Native.DocumentHasKeyboardFocus(editorPane));
    internal Rectangle Viewport => mainDocument.Current.IsOffscreen
        ? Rectangle.Empty : ScreenRectangle(mainDocument.Current.BoundingRectangle);
    internal bool Pick(Point point)
    {
        var walker = TreeWalker.RawViewWalker;
        var screenPoint = new System.Windows.Point(point.X, point.Y);
        var clicked = AutomationElement.FromPoint(screenPoint);
        var pickedDocument = mainDocument;
        for (var element = clicked; element is not null; element = walker.GetParent(element))
        {
            if (element.Current.ControlType == ControlType.Document &&
                element.TryGetCurrentPattern(TextPattern.Pattern, out _))
            {
                pickedDocument = element;
                break;
            }
        }

        foreach (var candidate in DocumentsAt(pickedDocument, point))
        {
            if (!candidate.TryGetCurrentPattern(TextPattern.Pattern, out var pattern)) continue;
            var provider = (TextPattern)pattern;
            var hit = provider.RangeFromPoint(screenPoint);
            if (hit is null) continue;
            var paragraph = hit.Clone();
            paragraph.ExpandToEnclosingUnit(TextUnit.Paragraph);
            var range = FindAtPoint(paragraph, hit, point, out var phrase)
                ?? FindAtPoint(provider.DocumentRange, hit, point, out phrase);
            if (range is null) continue;

            document = candidate;
            text = provider;
            sentence = range;
            sentenceText = phrase;
            sentenceIndex = -1;
            indexedAt = 0;
            previousSentence = null;
            remainingSteps = 0;
            FindScrollContainer(range, clicked, point);
            return true;
        }
        return false;
    }

    private IEnumerable<AutomationElement> DocumentsAt(AutomationElement picked, Point point)
    {
        if (!picked.Equals(mainDocument)) yield return picked;
        var documents = mainDocument.FindAll(TreeScope.Descendants, VisibleDocument);
        for (int index = documents.Count - 1; index >= 0; index--)
        {
            var item = documents[index];
            if (!item.Equals(picked) && ScreenRectangle(item.Current.BoundingRectangle).Contains(point))
                yield return item;
        }
        yield return mainDocument;
    }

    private void FindScrollContainer(TextPatternRange range, AutomationElement? clicked, Point point)
    {
        var walker = TreeWalker.RawViewWalker;
        foreach (var start in ScrollAnchors(range, clicked))
        {
            for (var element = start; element is not null; element = walker.GetParent(element))
            {
                if (ScreenRectangle(element.Current.BoundingRectangle).Contains(point) &&
                    element.TryGetCurrentPattern(ScrollPattern.Pattern, out var pattern) &&
                    ((ScrollPattern)pattern).Current.VerticallyScrollable)
                {
                    scroll = (ScrollPattern)pattern;
                    scrollElement = element;
                    return;
                }
                if (mainDocument.Equals(element)) break;
            }
        }
        scroll = null;
        scrollElement = document;
    }

    private IEnumerable<AutomationElement?> ScrollAnchors(TextPatternRange range, AutomationElement? clicked)
    {
        yield return clicked;
        yield return range.GetEnclosingElement();
        yield return document;
    }

    private TextPatternRange? FindAtPoint(TextPatternRange scope, TextPatternRange hit, Point point,
        out string? selectedText)
    {
        var phrases = Split(scope.GetText(-1)).ToArray();
        var prefix = scope.Clone();
        prefix.MoveEndpointByRange(TextPatternRangeEndpoint.End, hit, TextPatternRangeEndpoint.Start);
        int offset = prefix.GetText(-1).Length;
        int index = Array.FindLastIndex(phrases, item => item.Offset <= offset);
        if (index >= 0)
        {
            var item = phrases[index];
            var candidate = AdjacentRange(hit, item.Offset - offset, item.Text.Length);
            if (candidate.GetText(-1).Trim() == item.Text &&
                candidate.GetBoundingRectangles().Any(rect => ScreenRectangle(rect).Contains(point)))
            {
                selectedText = item.Text;
                return candidate;
            }
        }

        var search = scope.Clone();
        selectedText = null;
        foreach (var (phrase, _) in phrases)
        {
            var found = search.FindText(phrase, false, false);
            if (found is null) continue;
            var match = MatchPhrase(found, phrase);
            if (match is null)
            {
                search.MoveEndpointByRange(TextPatternRangeEndpoint.Start, found, TextPatternRangeEndpoint.End);
                continue;
            }
            if (match.CompareEndpoints(TextPatternRangeEndpoint.Start, hit, TextPatternRangeEndpoint.Start) > 0)
                break;
            if (match.CompareEndpoints(TextPatternRangeEndpoint.End, hit, TextPatternRangeEndpoint.Start) >= 0 &&
                match.GetBoundingRectangles().Any(rect => ScreenRectangle(rect).Contains(point)))
            {
                selectedText = phrase;
                return match;
            }
            search.MoveEndpointByRange(TextPatternRangeEndpoint.Start, match, TextPatternRangeEndpoint.End);
        }
        return null;
    }

    internal bool Move(int step, bool autoScroll)
    {
        if (sentence is null || sentenceText is null) return false;
        var documentRange = text.DocumentRange;
        if (sentenceIndex < 0 || Environment.TickCount64 - indexedAt >= 8000)
            IndexDocument(documentRange);

        int target = sentenceIndex + step;
        if (sentenceIndex < 0 || target < 0 || target >= phrases.Length) return false;

        var item = phrases[target];
        var current = phrases[sentenceIndex];
        int offset = item.Offset - current.Offset;
        var next = AdjacentRange(sentence, offset, item.Text.Length);
        if (next.GetText(-1).Trim() != item.Text)
        {
            var found = documentRange.FindText(item.Text, step < 0, false);
            if (found is not null && phrases.Count(phrase => phrase.Text == item.Text) == 1)
                next = MatchPhrase(found, item.Text);
            else
                next = null;
            next ??= ResolveByOffset(documentRange, item.Offset, item.Text, fullText.Length);
        }

        if (next is null || next.CompareEndpoints(TextPatternRangeEndpoint.Start, sentence,
                TextPatternRangeEndpoint.Start) * step <= 0)
        {
            sentenceIndex = -1;
            return false;
        }
        if (!autoScroll && Measure(Viewport, next).Length == 0) return false;
        if (autoScroll && remainingSteps == 0)
        {
            previousSentence = sentence;
            previousSentenceText = sentenceText;
            originalPercent = scroll?.Current.VerticalScrollPercent ?? -1;
        }
        sentence = next;
        sentenceText = item.Text;
        sentenceIndex = target;
        direction = step;
        remainingSteps = autoScroll ? 14 : 0;
        settleUntil = 0;
        return true;
    }

    private void IndexDocument(TextPatternRange documentRange)
    {
        fullText = documentRange.GetText(-1);
        phrases = Split(fullText).ToArray();
        var prefix = documentRange.Clone();
        prefix.MoveEndpointByRange(TextPatternRangeEndpoint.End, sentence!, TextPatternRangeEndpoint.Start);
        int offset = prefix.GetText(-1).Length;
        sentenceIndex = -1;
        int nearest = int.MaxValue;
        for (int i = 0; i < phrases.Length; i++)
        {
            int distance = Math.Abs(phrases[i].Offset - offset);
            if (phrases[i].Text == sentenceText && distance < nearest)
            {
                sentenceIndex = i;
                nearest = distance;
            }
        }
        if (sentenceIndex < 0)
            sentenceIndex = Array.FindLastIndex(phrases, item => item.Offset <= offset);
        indexedAt = Environment.TickCount64;
    }

    private static TextPatternRange AdjacentRange(TextPatternRange current, int offset, int length)
    {
        var range = current.Clone();
        range.MoveEndpointByRange(TextPatternRangeEndpoint.End, current, TextPatternRangeEndpoint.Start);
        range.Move(TextUnit.Character, offset);
        range.MoveEndpointByUnit(TextPatternRangeEndpoint.End, TextUnit.Character, length);
        return range;
    }

    private static TextPatternRange? ResolveByOffset(TextPatternRange document, int offset, string phrase, int length)
    {
        var start = EndpointAt(document, offset, length);
        var end = EndpointAt(document, offset + phrase.Length, length);
        var range = start.Clone();
        range.MoveEndpointByRange(TextPatternRangeEndpoint.End, end, TextPatternRangeEndpoint.End);
        return MatchPhrase(range, phrase);
    }

    private static TextPatternRange EndpointAt(TextPatternRange document, int offset, int length)
    {
        int low = 0;
        int high = length;
        while (low < high)
        {
            int count = low + (high - low) / 2;
            var prefix = Prefix(document, count);
            if (prefix.GetText(-1).Length < offset) low = count + 1;
            else high = count;
        }
        var result = Prefix(document, low);
        result.MoveEndpointByRange(TextPatternRangeEndpoint.Start, result, TextPatternRangeEndpoint.End);
        return result;
    }

    private static TextPatternRange Prefix(TextPatternRange document, int count)
    {
        var range = document.Clone();
        range.MoveEndpointByRange(TextPatternRangeEndpoint.End, document, TextPatternRangeEndpoint.Start);
        if (count > 0) range.MoveEndpointByUnit(TextPatternRangeEndpoint.End, TextUnit.Character, count);
        return range;
    }

    private static TextPatternRange? MatchPhrase(TextPatternRange range, string phrase)
    {
        if (range.GetText(-1).Trim() == phrase) return range;

        // Chrome can return a match displaced by a character at an accessibility node boundary.
        // Correct it by checking nearby endpoints against the expected document text.
        int[] shifts = [-1, 0, 1, -2, 2];
        foreach (int start in shifts)
        foreach (int end in shifts)
        {
            if (start == 0 && end == 0) continue;
            var adjusted = range.Clone();
            if (start != 0)
                adjusted.MoveEndpointByUnit(TextPatternRangeEndpoint.Start, TextUnit.Character, start);
            if (end != 0)
                adjusted.MoveEndpointByUnit(TextPatternRangeEndpoint.End, TextUnit.Character, end);
            if (adjusted.GetText(-1).Trim() == phrase) return adjusted;
        }
        return null;
    }

    internal Rectangle[] Measure(Rectangle viewport) => sentence is null ? [] : Measure(viewport, sentence);

    private Rectangle[] Measure(Rectangle viewport, TextPatternRange range)
    {
        viewport = Rectangle.Intersect(viewport, ScreenRectangle(document.Current.BoundingRectangle));
        var boxes = range.GetBoundingRectangles()
            .Select(box => Rectangle.Intersect(ScreenRectangle(box), viewport))
            .Where(box => box.Width > 1 && box.Height > 1)
            .ToArray();
        if (ReferenceEquals(measuredSentence, range) && boxes.AsSpan().SequenceEqual(measuredBoxes))
            return measuredFragments;
        measuredSentence = range;
        measuredBoxes = boxes;
        var verified = new List<Rectangle>(boxes.Where(box => ContainsSentenceText(box, range)));
        // Chrome may fail the hit test for a style fragment even when its rectangle
        // belongs to the exact sentence range. Keep adjoining pieces on a verified
        // visual line, while dropping isolated rectangles from offscreen ranges.
        for (int index = 0; index < verified.Count; index++)
        {
            var anchor = verified[index];
            foreach (var box in boxes)
            {
                if (!verified.Contains(box) && TouchesSameLine(anchor, box))
                    verified.Add(box);
            }
        }
        measuredFragments = verified.ToArray();
        return measuredFragments;
    }

    private static bool TouchesSameLine(Rectangle left, Rectangle right)
    {
        int overlap = Math.Min(left.Bottom, right.Bottom) - Math.Max(left.Top, right.Top);
        return overlap * 2 >= Math.Min(left.Height, right.Height) &&
            left.Left <= right.Right + 2 && right.Left <= left.Right + 2;
    }

    private bool ContainsSentenceText(Rectangle fragment, TextPatternRange range)
    {
        // Chrome sometimes reports synthetic text boxes at the edge of an offscreen range.
        // The middle of a real fragment maps back to a character of this sentence.
        var hit = text.RangeFromPoint(new System.Windows.Point(
            fragment.Left + fragment.Width / 2.0, fragment.Top + fragment.Height / 2.0));
        return hit is not null &&
            hit.CompareEndpoints(TextPatternRangeEndpoint.Start, range, TextPatternRangeEndpoint.Start) >= 0 &&
            hit.CompareEndpoints(TextPatternRangeEndpoint.Start, range, TextPatternRangeEndpoint.End) < 0;
    }

    internal bool CenterStep(Rectangle viewport, Rectangle[] fragments)
    {
        if (remainingSteps <= 0) return false;
        if (editorPane != 0) return CenterEditor(viewport, fragments);
        if (scroll is null)
        {
            remainingSteps = 0;
            previousSentence = null;
            return false;
        }
        viewport = Rectangle.Intersect(viewport, ScreenRectangle(scrollElement.Current.BoundingRectangle));
        if (viewport.Width <= 0 || viewport.Height <= 0)
        {
            CancelCentering();
            return true;
        }
        if (Environment.TickCount64 < settleUntil) return false;
        remainingSteps--;
        var state = scroll.Current;
        if (!state.VerticallyScrollable || state.VerticalViewSize is <= 0 or >= 100)
        {
            remainingSteps = 0;
            return false;
        }

        var scrollable = viewport.Height * (100 - state.VerticalViewSize) / state.VerticalViewSize;
        double offset;
        if (fragments.Length > 0)
        {
            offset = (fragments.Min(box => box.Top) + fragments.Max(box => box.Bottom)) / 2.0
                - (viewport.Top + viewport.Height / 2.0);
        }
        else
        {
            // A visible UIA range is required before it can provide reliable pixel rectangles.
            // Advance relative to the previous sentence to avoid ScrollIntoView jumping to a page edge.
            offset = direction * viewport.Height * 0.75;
        }

        double next = Math.Clamp(state.VerticalScrollPercent + 100 * offset / scrollable, 0, 100);
        if (Math.Abs(offset) <= 2 || Math.Abs(next - state.VerticalScrollPercent) < 0.001 || remainingSteps == 0)
        {
            remainingSteps = 0;
            if (fragments.Length == 0 && previousSentence is not null && originalPercent >= 0)
            {
                sentence = previousSentence;
                sentenceText = previousSentenceText;
                sentenceIndex = -1;
                scroll.SetScrollPercent(ScrollPattern.NoScroll, originalPercent);
            }
            previousSentence = null;
            return fragments.Length == 0;
        }
        scroll.SetScrollPercent(ScrollPattern.NoScroll, next);
        settleUntil = Environment.TickCount64 + 100;
        return true; // The measured rectangles belong to the pre-scroll layout.
    }

    private bool CenterEditor(Rectangle viewport, Rectangle[] fragments)
    {
        if (Environment.TickCount64 < settleUntil) return false;
        remainingSteps--;
        if (fragments.Length == 0)
        {
            sentence!.ScrollIntoView(direction > 0);
            settleUntil = Environment.TickCount64 + 30;
            return true;
        }

        var top = fragments.Min(box => box.Top);
        var bottom = fragments.Max(box => box.Bottom);
        var lineHeight = fragments.Max(box => box.Height);
        double offset = (top + bottom - viewport.Top - viewport.Bottom) / 2.0;
        var lines = (int)Math.Round(offset / lineHeight);
        if (lines == 0 || remainingSteps == 0 ||
            !Native.ScrollEditorLines(editorPane, lines))
        {
            remainingSteps = 0;
            return false;
        }
        settleUntil = Environment.TickCount64 + 30;
        return true;
    }

    private static readonly Regex LeadingReferences = new(
        @"^\s*(?:(?:\[(?:[A-Z]{1,4}[0-9]+|[0-9]{1,3})\]|\uFFFC)\s*)+",
        RegexOptions.CultureInvariant);

    private IEnumerable<(string Text, int Offset)> Split(string value)
    {
        int start = 0;
        foreach (Match end in SentenceEnd.Matches(value))
        {
            int limit = end.Index + end.Length;
            var item = ReadSentence(value, start, limit);
            if (item.Text.Length > 0) yield return item;
            start = limit;
        }
        var tail = ReadSentence(value, start, value.Length);
        if (tail.Text.Length > 0) yield return tail;
    }

    private (string Text, int Offset) ReadSentence(string value, int start, int end)
    {
        string raw = value[start..end];
        int references = editorPane == 0 ? LeadingReferences.Match(raw).Length : 0;
        string text = raw[references..].Trim();
        if (references > 0 && text.Length == 1 && "。.!?！？".Contains(text[0]))
            return ("", start);
        return (text, start + references + raw.AsSpan(references).IndexOf(text));
    }


    private static Rectangle ScreenRectangle(System.Windows.Rect box)
    {
        if (box.IsEmpty) return Rectangle.Empty;
        return Rectangle.FromLTRB((int)Math.Floor(box.Left), (int)Math.Floor(box.Top),
            (int)Math.Ceiling(box.Right), (int)Math.Ceiling(box.Bottom));
    }
}
