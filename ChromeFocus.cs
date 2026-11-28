using System.Text.RegularExpressions;
using System.Windows.Automation;
using System.Windows.Automation.Text;

internal sealed class ChromeFocus
{
    private static readonly Regex SentenceEnd = new("""[。！？]+[」』】”’"）)]*|[.!?]+[」』】”’"）)]*(?=\s|$)|\r\n?|\n""",
        RegexOptions.CultureInvariant);
    private static readonly Condition VisibleDocument = new AndCondition(
        new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Document),
        new PropertyCondition(AutomationElement.IsOffscreenProperty, false),
        new PropertyCondition(AutomationElement.IsTextPatternAvailableProperty, true));
    private readonly AutomationElement document;
    private readonly TextPattern text;
    private readonly ScrollPattern? scroll;
    private TextPatternRange? sentence;
    private TextPatternRange? previousSentence;
    private string? sentenceText;
    private string? previousSentenceText;
    private int direction;
    private int remainingSteps;
    private double originalPercent;
    private long settleUntil;

    private ChromeFocus(AutomationElement document, TextPattern text)
    {
        this.document = document;
        this.text = text;
        if (document.TryGetCurrentPattern(ScrollPattern.Pattern, out var provider))
            scroll = (ScrollPattern)provider;
    }

    internal static ChromeFocus? Connect(nint root)
    {
        var element = AutomationElement.FromHandle(root).FindFirst(TreeScope.Descendants, VisibleDocument);
        if (element is null || !element.TryGetCurrentPattern(TextPattern.Pattern, out var pattern)) return null;
        return new ChromeFocus(element, (TextPattern)pattern);
    }

    internal bool HasSentence => sentence is not null;
    internal Rectangle Viewport => document.Current.IsOffscreen
        ? Rectangle.Empty : ScreenRectangle(document.Current.BoundingRectangle);
    internal bool HasPageKeyboardFocus
    {
        get
        {
            var element = AutomationElement.FocusedElement;
            var walker = TreeWalker.RawViewWalker;
            for (int depth = 0; element is not null && depth < 40; depth++, element = walker.GetParent(element))
            {
                if (document.Equals(element)) return true;
                if (element.Current.ControlType is var type &&
                    (type == ControlType.Edit || type == ControlType.ComboBox ||
                     type == ControlType.ToolBar || type == ControlType.Window)) return false;
            }
            return false;
        }
    }

    internal bool Pick(Point point)
    {
        var hit = text.RangeFromPoint(new System.Windows.Point(point.X, point.Y));
        if (hit is null) return false;
        var paragraph = hit.Clone();
        paragraph.ExpandToEnclosingUnit(TextUnit.Paragraph);
        var candidate = FindAtPoint(paragraph, hit, point, out var phrase)
            ?? FindAtPoint(text.DocumentRange, hit, point, out phrase);
        if (candidate is null) return false;
        if (!HasPageKeyboardFocus) document.SetFocus();
        sentence = candidate;
        sentenceText = phrase;
        previousSentence = null;
        remainingSteps = 0;
        return true;
    }

    private static TextPatternRange? FindAtPoint(TextPatternRange scope, TextPatternRange hit, Point point,
        out string? selectedText)
    {
        var search = scope.Clone();
        selectedText = null;
        foreach (var (phrase, _) in Split(scope.GetText(-1)))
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

    internal bool Move(int step)
    {
        if (sentence is null || sentenceText is null) return false;
        var documentRange = text.DocumentRange;
        var phrases = Split(documentRange.GetText(-1)).ToArray();
        var prefix = documentRange.Clone();
        prefix.MoveEndpointByRange(TextPatternRangeEndpoint.End, sentence, TextPatternRangeEndpoint.Start);
        int approximateOffset = prefix.GetText(-1).Length;
        // Chrome can report a different string from the text used by FindText at a visual
        // boundary. Keep the phrase from the whole document and use the prefix only to
        // distinguish occurrences of the same phrase.
        int index = -1;
        int nearest = int.MaxValue;
        for (int i = 0; i < phrases.Length; i++)
        {
            int distance = Math.Abs(phrases[i].Offset - approximateOffset);
            if (phrases[i].Text == sentenceText && distance < nearest)
            {
                index = i;
                nearest = distance;
            }
        }
        int target = index + step;
        if (index < 0 || target < 0 || target >= phrases.Length) return false;

        string phrase = phrases[target].Text;
        var next = documentRange.FindText(phrase, step < 0, false);
        if (phrases.Count(item => item.Text == phrase) > 1)
        {
            var search = documentRange.Clone();
            if (step > 0)
            {
                search.MoveEndpointByRange(TextPatternRangeEndpoint.Start, sentence, TextPatternRangeEndpoint.Start);
                search.MoveEndpointByUnit(TextPatternRangeEndpoint.Start, TextUnit.Character, 1);
            }
            else
            {
                search.MoveEndpointByRange(TextPatternRangeEndpoint.End, sentence, TextPatternRangeEndpoint.Start);
            }
            next = search.FindText(phrase, step < 0, false);
        }
        if (next is not null) next = MatchPhrase(next, phrase);
        if (next is null || next.CompareEndpoints(TextPatternRangeEndpoint.Start, sentence,
                TextPatternRangeEndpoint.Start) * step <= 0) return false;
        if (remainingSteps == 0)
        {
            previousSentence = sentence;
            previousSentenceText = sentenceText;
            originalPercent = scroll?.Current.VerticalScrollPercent ?? -1;
        }
        sentence = next;
        sentenceText = phrase;
        direction = step;
        remainingSteps = 14;
        settleUntil = 0;
        return true;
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

    internal Rectangle[] Measure(Rectangle viewport)
    {
        if (sentence is null) return [];
        return sentence.GetBoundingRectangles()
            .Select(box => Rectangle.Intersect(ScreenRectangle(box), viewport))
            .Where(box => box.Width > 1 && box.Height > 1 && ContainsSentenceText(box))
            .ToArray();
    }

    private bool ContainsSentenceText(Rectangle fragment)
    {
        // Chrome sometimes reports synthetic text boxes at the edge of an offscreen range.
        // The middle of a real fragment maps back to a character of this sentence.
        var hit = text.RangeFromPoint(new System.Windows.Point(
            fragment.Left + fragment.Width / 2.0, fragment.Top + fragment.Height / 2.0));
        return hit is not null &&
            hit.CompareEndpoints(TextPatternRangeEndpoint.Start, sentence!, TextPatternRangeEndpoint.Start) >= 0 &&
            hit.CompareEndpoints(TextPatternRangeEndpoint.Start, sentence!, TextPatternRangeEndpoint.End) < 0;
    }

    internal bool CenterStep(Rectangle viewport, Rectangle[] fragments)
    {
        if (remainingSteps <= 0 || scroll is null) return false;
        if (Environment.TickCount64 < settleUntil) return true;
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
                scroll.SetScrollPercent(ScrollPattern.NoScroll, originalPercent);
            }
            previousSentence = null;
            return fragments.Length == 0;
        }
        scroll.SetScrollPercent(ScrollPattern.NoScroll, next);
        settleUntil = Environment.TickCount64 + 280;
        return true;
    }

    private static IEnumerable<(string Text, int Offset)> Split(string value)
    {
        int start = 0;
        foreach (Match end in SentenceEnd.Matches(value))
        {
            string sentence = value[start..(end.Index + end.Length)].Trim();
            if (sentence.Length > 0)
                yield return (sentence, start + value.AsSpan(start, end.Index + end.Length - start).IndexOf(sentence));
            start = end.Index + end.Length;
        }
        string tail = value[start..].Trim();
        if (tail.Length > 0) yield return (tail, start + value.AsSpan(start).IndexOf(tail));
    }

    private static Rectangle ScreenRectangle(System.Windows.Rect box)
    {
        if (box.IsEmpty) return Rectangle.Empty;
        return Rectangle.FromLTRB((int)Math.Floor(box.Left), (int)Math.Floor(box.Top),
            (int)Math.Ceiling(box.Right), (int)Math.Ceiling(box.Bottom));
    }
}
