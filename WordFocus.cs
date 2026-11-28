using System.Runtime.InteropServices;

internal sealed class WordFocus(nint pane)
{
    private readonly dynamic window = Native.WordWindow(pane);
    private dynamic? sentence;

    internal nint Pane { get; } = pane;
    internal bool HasSentence => sentence is not null;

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
            sentence = candidate;
            return true;
        }
        catch (Microsoft.CSharp.RuntimeBinder.RuntimeBinderException)
        {
            return false; // RangeFromPoint can return a Shape.
        }
    }

    internal bool Move(int direction, Rectangle viewport)
    {
        if (sentence is null) return false;
        dynamic document = sentence.Document;
        int currentStart = sentence.Start;
        int currentEnd = sentence.End;
        int limit = document.Content.End;
        int position = direction > 0 ? currentEnd : currentStart - 1;

        while (position >= 0 && position < limit - 1)
        {
            dynamic candidate = document.Range(position, position);
            candidate.Expand(3);
            int next = direction > 0 ? Math.Max(position + 1, (int)candidate.End)
                : Math.Min(position - 1, (int)candidate.Start - 1);
            if (Trim(candidate) && (direction > 0 ? candidate.Start > currentStart : candidate.Start < currentStart))
            {
                sentence = candidate;
                Center(viewport);
                return true;
            }
            position = next;
        }

        return false;
    }

    private static bool Trim(dynamic range)
    {
        // Word includes spaces and paragraph marks at a sentence boundary.
        string text = range.Text ?? "";
        int left = 0;
        int right = text.Length;
        while (left < right && IsSeparator(text[left])) left++;
        while (right > left && IsSeparator(text[right - 1])) right--;
        if (left == right) return false;
        int start = range.Start;
        int end = range.End;
        range.SetRange(start + left, end - (text.Length - right));
        return true;
    }

    private static bool IsSeparator(char value) => char.IsWhiteSpace(value) || value == '\a';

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

    internal (Rectangle? Start, Rectangle? End) Anchors()
    {
        if (sentence is null) return (null, null);
        int start = sentence.Start;
        int end = sentence.End;
        if (end <= start) return (null, null);
        dynamic document = sentence.Document;
        return (TryPoint(document.Range(start, start + 1)), TryPoint(document.Range(end - 1, end)));
    }

    internal List<Rectangle> Measure() => sentence is null ? [] : Measure(sentence);

    private List<Rectangle> Measure(object range)
    {
        dynamic target = range;
        var fragments = new List<Rectangle>();
        int start = target.Start;
        int end = target.End;
        MeasureSegment(target.Document, start, end, fragments);
        return fragments;
    }

    private void MeasureSegment(object documentObject, int start, int end, List<Rectangle> fragments)
    {
        if (start >= end) return;
        dynamic document = documentObject;
        if (end - start == 1)
        {
            if (TryPoint(document.Range(start, end)) is Rectangle character) fragments.Add(character);
            return;
        }

        Rectangle? first = TryPoint(document.Range(start, start + 1));
        Rectangle? last = TryPoint(document.Range(end - 1, end));
        if (first is Rectangle a && last is Rectangle b &&
            a.Top < b.Bottom && b.Top < a.Bottom &&
            TryPoint(document.Range(start, end)) is Rectangle line &&
            line.Height <= Math.Max(a.Height, b.Height) + 2)
        {
            fragments.Add(line);
            return;
        }

        var middle = start + (end - start) / 2;
        MeasureSegment(documentObject, start, middle, fragments);
        MeasureSegment(documentObject, middle, end, fragments);
    }

    private void Center(Rectangle viewport)
    {
        if (sentence is null) return;
        dynamic paneObject = window.ActivePane;
        var anchors = Anchors();
        if (anchors.Start is null || anchors.End is null)
        {
            int start = sentence.Start;
            int end = sentence.End;
            int middle = start + (end - start) / 2;
            window.ScrollIntoView(sentence.Document.Range(middle, middle + 1), true);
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

            Scroll(paneObject, direction);
            previousOffset = offset;
            previousDirection = direction;
            anchors = Anchors();
        }
    }

    private static void Scroll(dynamic paneObject, int direction)
    {
        if (direction > 0) paneObject.SmallScroll(1, 0, 0, 0);
        else paneObject.SmallScroll(0, 1, 0, 0);
    }
}
