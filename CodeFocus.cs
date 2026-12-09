using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using System.Windows.Automation;
using Windows.Graphics.Imaging;
using Windows.Media.Ocr;
using Windows.Storage.Streams;

internal sealed class CodeFocus
{
    private const double WheelUnitsPerPixel = 120.0 / 50;
    private readonly nint root;
    private readonly AutomationElement panel;
    private readonly TextPattern editor;
    private readonly OcrEngine recognizer;
    private string? selectedDocument;
    private CodeSelection? selected;
    private Rectangle selectedLine;

    private CodeFocus(nint root, AutomationElement panel, TextPattern editor, OcrEngine recognizer)
    {
        this.root = root;
        this.panel = panel;
        this.editor = editor;
        this.recognizer = recognizer;
    }

    internal Rectangle Viewport
    {
        get
        {
            var bounds = panel.Current.BoundingRectangle;
            return panel.Current.IsOffscreen || bounds.IsEmpty ? Rectangle.Empty :
                Rectangle.FromLTRB((int)bounds.Left, (int)bounds.Top, (int)bounds.Right, (int)bounds.Bottom);
        }
    }

    internal static CodeFocus? Connect(nint root)
    {
        var source = AutomationElement.FromHandle(root);
        var condition = new AndCondition(
            new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Edit),
            new PropertyCondition(AutomationElement.IsTextPatternAvailableProperty, true));
        var walker = TreeWalker.RawViewWalker;
        foreach (AutomationElement input in source.FindAll(TreeScope.Descendants, condition))
        {
            var editorClass = input.Current.ClassName;
            if (editorClass != "native-edit-context" &&
                !editorClass.StartsWith("inputarea ", StringComparison.Ordinal)) continue;
            var panel = walker.GetParent(input);
            if (panel?.Current.ClassName != "overflow-guard" || panel.Current.IsOffscreen) continue;
            if (input.TryGetCurrentPattern(TextPattern.Pattern, out var provider) &&
                provider is TextPattern text && text.DocumentRange.GetText(1).Length > 0 &&
                OcrEngine.TryCreateFromUserProfileLanguages() is { } recognizer)
                return new CodeFocus(root, panel, text, recognizer);
        }
        return null;
    }

    internal async Task<Rectangle[]> PickAsync(Point point, Func<bool> isCurrent)
    {
        var viewport = Viewport;
        if (!viewport.Contains(point)) return [];
        string document = editor.DocumentRange.GetText(-1);
        if (string.IsNullOrWhiteSpace(document)) return [];
        var runs = await ReadAsync(viewport);
        if (!isCurrent() || Viewport != viewport) return [];
        var picked = CodeTextLayout.Pick(document, runs, point);
        if (picked is null) return [];
        selectedDocument = document;
        selected = picked.Selection;
        selectedLine = picked.LineBounds;
        return picked.Fragments;
    }

    internal async Task<Rectangle[]?> MoveAsync(int step, bool autoScroll, Func<bool> isCurrent, Action onScrolled)
    {
        if (selected is not { } previous || selectedDocument is not { } document) return null;
        if (!string.Equals(document, editor.DocumentRange.GetText(-1), StringComparison.Ordinal))
        {
            selected = null;
            return [];
        }
        var target = CodeTextLayout.Adjacent(document, previous, step);
        if (target is null) return null;

        var viewport = Viewport;
        if (viewport.IsEmpty) return null;
        var runs = await ReadAsync(viewport);
        if (!isCurrent() || Viewport != viewport) return null;
        int lineHeight = CodeTextLayout.LineHeight(runs);
        int lineDelta = target.Value.Line - previous.Line;
        int? expectedY = Math.Abs(lineDelta) == 1
            ? step > 0 ? selectedLine.Bottom + lineHeight / 2 : selectedLine.Top - lineHeight / 2
            : null;
        var displayed = CodeTextLayout.LocateMatch(document, runs, target.Value, expectedY, step);
        bool targetVisible = displayed is { Fragments.Length: > 0 };
        if (!autoScroll && !targetVisible) return null;

        double center = viewport.Top + viewport.Height / 2.0;
        double targetCenter;
        if (targetVisible)
        {
            targetCenter = (displayed!.Fragments.Min(box => box.Top) +
                displayed.Fragments.Max(box => box.Bottom)) / 2.0;
        }
        else
        {
            if (lineDelta == 0) return null;
            // Estimate the first offscreen row from the visible end of the previous line.
            double edge = step > 0 ? selectedLine.Bottom : selectedLine.Top;
            targetCenter = edge + (lineDelta - step * 0.5) * lineHeight;
            if (step > 0 ? targetCenter + lineHeight < viewport.Bottom :
                targetCenter - lineHeight > viewport.Top) return null;
        }

        var point = new Point(viewport.Left + viewport.Width / 2, (int)center);
        double distance = center - targetCenter;
        int wheel = (int)Math.Clamp(Math.Round(distance * WheelUnitsPerPixel), -2400, 2400);
        if (autoScroll && Math.Abs(distance) > 8 && Native.ScrollCodeWindow(root, point, wheel))
        {
            // Correcting an under- or overshoot with another wheel event visibly moves the editor again.
            onScrolled();
            await Task.Delay(100);
            if (!isCurrent() || Viewport != viewport) return null;
            var settledRuns = await ReadAsync(viewport);
            if (!isCurrent() || Viewport != viewport) return null;
            expectedY = displayed is { } before
                ? (step > 0 ? before.LineBounds.Top : before.LineBounds.Bottom) + (int)Math.Round(distance)
                : null;
            displayed = CodeTextLayout.LocateMatch(document, settledRuns, target.Value, expectedY, step);
            if (displayed is not { Fragments.Length: > 0 })
                displayed = CodeTextLayout.LocateMatch(document, settledRuns, previous, null, step);
            if (displayed is not { Fragments.Length: > 0 })
            {
                selected = null;
                return [];
            }
        }

        if (displayed is not { Fragments.Length: > 0 })
            return null;
        selected = displayed.Selection;
        selectedLine = displayed.LineBounds;
        return displayed.Fragments;
    }

    private async Task<CodeTextRun[]> ReadAsync(Rectangle viewport)
    {

        using var image = Capture(root, viewport);
        if (image is null) return [];
        using var encoded = new System.IO.MemoryStream();
        image.Save(encoded, System.Drawing.Imaging.ImageFormat.Png);
        using var stream = new InMemoryRandomAccessStream();
        using (var writer = new DataWriter(stream.GetOutputStreamAt(0)))
        {
            writer.WriteBytes(encoded.ToArray());
            await writer.StoreAsync();
            writer.DetachStream().Dispose();
        }
        stream.Seek(0);
        var decoder = await BitmapDecoder.CreateAsync(stream);
        using var pixels = await decoder.GetSoftwareBitmapAsync();
        var result = await recognizer.RecognizeAsync(pixels);
        return result.Lines.SelectMany(line => line.Words).Select(word =>
        {
            var bounds = word.BoundingRect;
            return new CodeTextRun(word.Text, Rectangle.FromLTRB(
                viewport.Left + (int)bounds.Left, viewport.Top + (int)bounds.Top,
                viewport.Left + (int)Math.Ceiling(bounds.Right), viewport.Top + (int)Math.Ceiling(bounds.Bottom)));
        }).ToArray();
    }

    [DllImport("user32.dll")]
    private static extern bool PrintWindow(nint window, nint deviceContext, uint flags);

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(nint window, out Native.Rect rectangle);

    private static Bitmap? Capture(nint window, Rectangle viewport)
    {
        if (!GetWindowRect(window, out var bounds) || !bounds.Bounds.Contains(viewport)) return null;
        using var snapshot = new Bitmap(bounds.Bounds.Width, bounds.Bounds.Height);
        using var graphics = Graphics.FromImage(snapshot);
        var dc = graphics.GetHdc();
        try
        {
            if (!PrintWindow(window, dc, 2)) return null;
        }
        finally
        {
            graphics.ReleaseHdc(dc);
        }
        viewport.Offset(-bounds.Left, -bounds.Top);
        return snapshot.Clone(viewport, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
    }
}

internal readonly record struct CodeSelection(int Line, int Sentence);
internal sealed record CodeMatch(CodeSelection Selection, Rectangle LineBounds, Rectangle[] Fragments);
internal readonly record struct CodeTextRun(string Text, Rectangle Bounds);

internal static class CodeTextLayout
{
    private static readonly Regex SentenceEnd = new("""[。！？]+[」』】”’"）)]*|[.!?]+[」』】”’"）)]*(?=\s|$)""",
        RegexOptions.CultureInvariant);

    internal static CodeMatch? Pick(string document, IEnumerable<CodeTextRun> runs, Point point)
        => Match(document, runs, point, null);

    internal static CodeMatch? LocateMatch(string document, IEnumerable<CodeTextRun> runs,
        CodeSelection target, int? expectedY, int direction)
        => Match(document, runs, null, target, expectedY, direction);

    internal static int LineHeight(IEnumerable<CodeTextRun> runs)
    {
        var offsets = RowsFrom(runs).Select(row => row[0].Bounds.Top).ToArray();
        var distances = offsets.Zip(offsets.Skip(1), (first, second) => second - first)
            .Where(distance => distance is >= 13 and <= 70)
            .GroupBy(distance => distance)
            .OrderByDescending(group => group.Count());
        return distances.FirstOrDefault()?.Key ?? 24;
    }

    internal static CodeSelection? Adjacent(string document, CodeSelection selection, int step)
    {
        var lines = document.Split('\n');
        int line = selection.Line;
        int sentence = selection.Sentence + step;
        while (line >= 0 && line < lines.Length)
        {
            var ends = SentenceEnds(lines[line].Trim());
            if (sentence >= 0 && sentence < ends.Length) return new CodeSelection(line, sentence);
            line += step;
            if (line < 0 || line >= lines.Length) break;
            sentence = step > 0 ? 0 : SentenceEnds(lines[line].Trim()).Length - 1;
        }
        return null;
    }

    private static List<List<CodeTextRun>> RowsFrom(IEnumerable<CodeTextRun> runs)
    {
        var rows = new List<List<CodeTextRun>>();
        foreach (var run in runs.OrderBy(run => run.Bounds.Top))
        {
            if (rows.Count == 0 || run.Bounds.Top > rows[^1][0].Bounds.Top + 12)
                rows.Add([]);
            rows[^1].Add(run);
        }
        return rows;
    }

    private static CodeMatch? Match(string document, IEnumerable<CodeTextRun> runs, Point? point, CodeSelection? target,
        int? expectedY = null, int direction = 0)
    {
        var rows = RowsFrom(runs);
        int hitRow = point is { } location ? rows.FindIndex(row => row.Any(run =>
            run.Bounds.Top - 3 <= location.Y && run.Bounds.Bottom + 3 >= location.Y)) : -1;
        if (point is not null && hitRow < 0) return null;

        var rowSymbols = rows.Select(RowSymbols).ToArray();
        var lines = document.Split('\n');
        var documentLines = lines.Select(Normalize).ToArray();
        int[] displayedLineNumbers = rows.Select(GutterLineNumber).ToArray();
        int alignedGutters = displayedLineNumbers.Select((number, index) => (number, index))
            .Count(entry => entry.number > 0 && entry.number <= lines.Length &&
                SupportsGutter(lines[entry.number - 1], rowSymbols[entry.index]));
        var candidates = new List<(int Score, int Line, Symbol[] Symbols, int[] Mapping)>();
        int firstLine = target?.Line ?? 0;
        int lastLine = target?.Line ?? lines.Length - 1;
        for (int line = firstLine; line <= lastLine; line++)
        {
            var normalized = documentLines[line];
            if (normalized.Length is 0 or > 1600) continue;
            bool singleSentence = expectedY is not null && SentenceEnds(lines[line].Trim()).Length == 1;
            int expectedRowMargin = singleSentence ? Math.Max(7, LineHeight(runs) / 2 - 2) : 0;
            int firstRow = hitRow < 0 ? 0 : Math.Max(0, hitRow - 19);
            int lastRow = hitRow < 0 ? rowSymbols.Length - 1 : hitRow;
            for (int first = firstRow; first <= lastRow; first++)
            {
                var firstSymbols = rowSymbols[first];
                if (firstSymbols.Length == 0) continue;
                var anchor = new string(firstSymbols.Take(8).Select(symbol => symbol.Character).ToArray());
                var tail = new string(firstSymbols.TakeLast(8).Select(symbol => symbol.Character).ToArray());
                if (!normalized.Contains(anchor, StringComparison.Ordinal) &&
                    !normalized.Contains(tail, StringComparison.Ordinal)) continue;

                bool gutterMatches = alignedGutters >= 3 && displayedLineNumbers[first] == line + 1;
                int length = 0;
                for (int last = first; last < rowSymbols.Length && last < first + 20; last++)
                {
                    if (rowSymbols[last].Length == 0) continue;
                    length += rowSymbols[last].Length;
                    if (length > normalized.Length * 1.14 + 2) break;
                    int anchorY = direction > 0 ? firstSymbols[0].Row :
                        rowSymbols[last].Max(symbol => symbol.Bounds.Bottom);
                    bool predicted = singleSentence && Math.Abs(anchorY - expectedY!.Value) <= expectedRowMargin;
                    if (last < hitRow || length < normalized.Length * (predicted ? 0.65 : 0.86) - 2) continue;
                    var symbols = rowSymbols[first..(last + 1)].SelectMany(row => row).ToArray();
                    var (cost, mapping) = Align(normalized, symbols);
                    if (cost <= normalized.Length * (predicted || gutterMatches ? 0.31 : 0.13) + 1)
                    {
                        int context = first == last && normalized.Length <= 200
                            ? ContextCost(documentLines, rowSymbols, line, first) : 0;
                        int order = cost * 2 + context - (gutterMatches ? 8 : 0);
                        if (predicted) order -= 4;
                        candidates.Add((order, line, symbols, mapping));
                    }
                }
            }
        }
        if (candidates.Count == 0) return null;

        candidates.Sort((left, right) => left.Score.CompareTo(right.Score));
        var best = candidates[0];
        if (candidates.Count > 1 && candidates[1].Score <= best.Score + 1) return null;
        var ends = SentenceEnds(lines[best.Line].Trim());
        int sentence = target?.Sentence ?? -1;
        if (point is { } click)
        {
            int hit = Array.FindIndex(best.Symbols, symbol => Rectangle.Inflate(symbol.Bounds, 3, 3).Contains(click));
            if (hit < 0 || best.Mapping[hit] < 0) return null;
            sentence = Array.FindIndex(ends, end => best.Mapping[hit] < end);
        }
        if (sentence < 0 || sentence >= ends.Length) return null;
        int start = sentence == 0 ? 0 : ends[sentence - 1];
        var fragments = best.Symbols.Where((_, index) => best.Mapping[index] >= start && best.Mapping[index] < ends[sentence])
            .GroupBy(symbol => symbol.Row)
            .Select(row => Rectangle.Inflate(row.Select(symbol => symbol.Bounds).Aggregate(Rectangle.Union), 0, 2))
            .ToArray();
        var lineBounds = best.Symbols.Select(symbol => symbol.Bounds).Aggregate(Rectangle.Union);
        return new CodeMatch(new CodeSelection(best.Line, sentence), lineBounds, fragments);
    }

    private static int[] SentenceEnds(string source)
    {
        int length = Normalize(source).Length;
        if (length == 0) return [];
        var ends = SentenceEnd.Matches(source)
            .Select(match => Normalize(source[..(match.Index + match.Length)]).Length)
            .ToList();
        if (ends.Count == 0 || ends[^1] < length) ends.Add(length);
        return ends.ToArray();
    }

    private readonly record struct Symbol(char Character, Rectangle Bounds, int Row);

    private static string Normalize(string value) => new(value.Normalize(System.Text.NormalizationForm.FormKC)
        .ToLowerInvariant().Where(character => !char.IsWhiteSpace(character)).ToArray());

    private static int ContextCost(string[] document, Symbol[][] display, int line, int row)
    {
        // A digit misread on one row often matches several near-identical lines. Score the
        // visible neighboring rows against their consecutive document lines as well.
        int total = 0;
        for (int offset = -7; offset <= 7; offset++)
        {
            if (offset == 0 || line + offset < 0 || line + offset >= document.Length ||
                row + offset < 0 || row + offset >= display.Length) continue;
            string text = document[line + offset];
            var symbols = display[row + offset];
            if (text.Length is < 8 or > 200 || symbols.Length is < 8 or > 200 ||
                Math.Abs(text.Length - symbols.Length) > 6) continue;

            int cost = 0;
            for (int index = 0; index < Math.Min(text.Length, symbols.Length); index++)
                if (text[index] != symbols[index].Character) cost++;
            total += Math.Min(cost + Math.Abs(text.Length - symbols.Length), 5);
        }
        return total;
    }

    private static bool SupportsGutter(string source, Symbol[] observed)
    {
        string line = Normalize(source);
        if (line.Length < 12 || observed.Length < 10 ||
            Math.Abs(observed.Length - line.Length) > line.Length * 0.3) return false;
        string start = new(observed.Take(5).Select(symbol => symbol.Character).ToArray());
        string end = new(observed.TakeLast(5).Select(symbol => symbol.Character).ToArray());
        return line.StartsWith(start, StringComparison.Ordinal) && line.EndsWith(end, StringComparison.Ordinal);
    }

    private static int GutterLineNumber(List<CodeTextRun> row)
    {
        if (row.Count < 2 || row[1].Bounds.Left - row[0].Bounds.Right <= 12 ||
            !row[0].Text.All(char.IsAsciiDigit)) return -1;
        return int.TryParse(row[0].Text, out int line) ? line : -1;
    }

    private static Symbol[] RowSymbols(List<CodeTextRun> row)
    {
        row.Sort((left, right) => left.Bounds.Left.CompareTo(right.Bounds.Left));
        int y = row.Min(run => run.Bounds.Top);
        var symbols = new List<Symbol>();
        for (int index = 0; index < row.Count; index++)
        {
            var run = row[index];
            if (index == 0 && row.Count > 1 && run.Text.All(char.IsAsciiDigit) &&
                row[1].Bounds.Left - run.Bounds.Right > 12) continue;

            string text = Normalize(run.Text);
            for (int i = 0; i < text.Length; i++)
            {
                int left = run.Bounds.Left + run.Bounds.Width * i / text.Length;
                int right = run.Bounds.Left + run.Bounds.Width * (i + 1) / text.Length;
                symbols.Add(new Symbol(text[i], Rectangle.FromLTRB(left, run.Bounds.Top, right, run.Bounds.Bottom), y));
            }
        }
        return symbols.ToArray();
    }

    private static (int Cost, int[] Mapping) Align(string source, Symbol[] observed)
    {
        var costs = new int[source.Length + 1, observed.Length + 1];
        for (int i = 1; i <= source.Length; i++) costs[i, 0] = i;
        for (int j = 1; j <= observed.Length; j++) costs[0, j] = j;
        for (int i = 1; i <= source.Length; i++)
            for (int j = 1; j <= observed.Length; j++)
            {
                int replace = source[i - 1] == observed[j - 1].Character ? 0 : 1;
                costs[i, j] = Math.Min(costs[i - 1, j - 1] + replace,
                    Math.Min(costs[i - 1, j], costs[i, j - 1]) + 1);
            }

        var mapping = Enumerable.Repeat(-1, observed.Length).ToArray();
        int row = source.Length;
        int column = observed.Length;
        while (row > 0 && column > 0)
        {
            int replace = source[row - 1] == observed[column - 1].Character ? 0 : 1;
            if (costs[row, column] == costs[row - 1, column - 1] + replace)
                mapping[--column] = --row;
            else if (costs[row, column] == costs[row, column - 1] + 1)
                column--;
            else
                row--;
        }
        return (costs[source.Length, observed.Length], mapping);
    }
}
