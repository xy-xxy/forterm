using System.Diagnostics;
using System.Globalization;
using Avalonia;
using Avalonia.Controls.Documents;
using Avalonia.Media;
using AvaloniaEdit.Document;
using AvaloniaEdit.Editing;
using AvaloniaEdit.Rendering;
using AvaloniaEdit.Utils;

namespace Forterm.Studio.Controls;

/// <summary>"缩进参考线": a thin line at every step a line of the text is indented by; the one of the block the caret is in
/// stands out. Only for the lines in sight, only from the beginnings of lines, and for a limited time: a file comes from a
/// server.</summary>
sealed class IndentGuides(TextArea area) : IBackgroundRenderer
{
    static readonly TimeSpan Longest = TimeSpan.FromMilliseconds(15);
    /// <summary>How far outside of what is shown the caret may be for its block to stand out.</summary>
    const int Away = 500;

    public bool IsOn { get; set; }
    /// <summary>Blocks end where the indentation does (Python, YAML), not with a word or a bracket of their own.</summary>
    public bool ByIndentation { get; set; }
    public IBrush? Soft { get; set; }
    public IBrush? Strong { get; set; }
    public KnownLayer Layer => KnownLayer.Background;

    /// <summary>What was drawn last, for tests: line, step (0 = the first), place, and whether it stood out.</summary>
    internal List<(int Line, int Step, Rect Place, bool Strong)> Drawn { get; } = new();

    (Typeface Face, double Size, double Width) space;

    /// <summary>How wide a space is. The component takes the width of an "x" for a column and for what a tab is made of.</summary>
    double SpaceWidth(TextView view)
    {
        var face = new Typeface(view.GetValue(TextElement.FontFamilyProperty), view.GetValue(TextElement.FontStyleProperty), view.GetValue(TextElement.FontWeightProperty), view.GetValue(TextElement.FontStretchProperty));
        double size = view.GetValue(TextElement.FontSizeProperty);
        if (space.Width == 0 || space.Face != face || space.Size != size)
            space = (face, size, new FormattedText("        ", CultureInfo.InvariantCulture, FlowDirection.LeftToRight, face, size, null).WidthIncludingTrailingWhitespace / 8);
        return space.Width;
    }

    public void Draw(TextView view, DrawingContext context)
    {
        Drawn.Clear();
        if (!IsOn || view.Document is not { } document || !view.VisualLinesValid || view.VisualLines.Count == 0) return;
        var clock = Stopwatch.StartNew();
        int size = Math.Max(1, view.Options.IndentationSize);
        var indents = new Indents(document, size, ByIndentation, SpaceWidth(view), view.WideSpaceWidth);
        var (from, to, step) = Block(indents, document, view.VisualLines[0].FirstDocumentLine.LineNumber, view.VisualLines[^1].LastDocumentLine.LineNumber, clock);
        double pixel = PixelSnapHelpers.GetPixelSize(view).Width, thick = Math.Max(pixel, PixelSnapHelpers.Round(1, pixel)), height = view.Bounds.Height;
        foreach (var line in view.VisualLines)
        {
            if (clock.Elapsed > Longest) return;
            int number = line.FirstDocumentLine.LineNumber, steps = indents.Steps(number);
            if (steps == 0) continue;
            double top = line.VisualTop - view.VerticalOffset;
            bool first = true;
            // A line that is wrapped goes on below, indented like its beginning or, where there is no room for that, at the left.
            foreach (var row in line.TextLines)
            {
                double bottom = top + Math.Max(row.Height, view.DefaultLineHeight), begins = first ? double.MaxValue : row.Start;
                if (top > height) break;
                if (bottom >= 0)
                    for (int i = 0; i < steps; i++)
                    {
                        double x = indents.Place(number, i), at = x - view.HorizontalOffset;
                        if (x >= begins || at > view.Bounds.Width) break;
                        if (at < -thick) continue;
                        bool strong = i == step && number >= from && number <= to;
                        // Edges on whole pixels: rows that follow each other meet without a gap or an overlap.
                        double y = PixelSnapHelpers.Round(top, pixel);
                        var place = new Rect(PixelSnapHelpers.Round(at, pixel), y, thick, PixelSnapHelpers.Round(bottom, pixel) - y);
                        if ((strong ? Strong : Soft) is { } brush) context.FillRectangle(brush, place);
                        Drawn.Add((number, i, place, strong));
                    }
                top = bottom;
                first = false;
            }
        }
    }

    /// <summary>The block the caret is in, as far as it is in sight: its lines, and the step its line is at (-1 = none). On
    /// the line that begins or ends a block it is that block.</summary>
    (int From, int To, int Step) Block(Indents indents, TextDocument document, int first, int last, Stopwatch clock)
    {
        int caret = area.Caret.Line, up = caret, down = caret;
        if (caret > document.LineCount || caret > last + Away || caret < first - Away) return (0, 0, -1);
        int step = indents.Steps(caret) - 1;
        if (!indents.IsBlank(caret))
        {
            if (caret < document.LineCount && indents.Steps(caret + 1) > step + 1) { step++; up = caret + 1; down = caret + 1; }
            else if (caret > 1 && !ByIndentation && indents.Steps(caret - 1) > step + 1) { step++; up = caret - 1; down = caret - 1; }
        }
        if (step < 0) return (0, 0, -1);
        while (up > 1 && up > first && indents.Steps(up - 1) > step && clock.Elapsed < Longest) up--;
        while (down < document.LineCount && down < last && indents.Steps(down + 1) > step && clock.Elapsed < Longest) down++;
        return (up, down, step);
    }
}

/// <summary>How far the lines of a text are indented. Each is read once, and only its beginning.</summary>
sealed class Indents(TextDocument document, int size, bool byIndentation, double space, double wide)
{
    /// <summary>What is read of a line, and over how many empty lines in a row the guides go on.</summary>
    public const int Longest = 256, Reach = 30;

    /// <summary><paramref name="Columns"/> is -1 for a line with nothing but white space.</summary>
    sealed record Beginning(int Columns, string White);
    readonly Dictionary<int, Beginning> read = new();
    readonly Dictionary<int, (int Steps, int Like)> known = new();

    Beginning Read(int line)
    {
        if (read.TryGetValue(line, out var ready)) return ready;
        var place = document.GetLineByNumber(line);
        string text = document.GetText(place.Offset, Math.Min(place.Length, Longest));
        int columns = 0, i = 0;
        for (; i < text.Length && columns < Longest && text[i] is ' ' or '\t'; i++) columns = text[i] == '\t' ? (columns / size + 1) * size : columns + 1;
        bool blank = i == text.Length && place.Length <= Longest;
        return read[line] = new(blank ? -1 : Math.Min(columns, Longest), text[..i]);
    }

    public bool IsBlank(int line) => Read(line).Columns < 0;

    /// <summary>The next line with text above (-1) or below (1); 0 when it is too far away.</summary>
    int Beside(int line, int way)
    {
        for (int i = 1, at = line + way; i <= Reach && at >= 1 && at <= document.LineCount; i++, at += way) if (!IsBlank(at)) return at;
        return 0;
    }

    static int Up(int columns, int size) => (columns + size - 1) / size;

    /// <summary>How many lines are drawn through this one.</summary>
    public int Steps(int line) => Known(line).Steps;

    /// <summary>With <c>Like</c>, the line whose white space says where they are.</summary>
    (int Steps, int Like) Known(int line)
    {
        if (known.TryGetValue(line, out var ready)) return ready;
        if (Read(line) is { Columns: >= 0 } own) return known[line] = (Up(own.Columns, size), line);
        // An empty line belongs to the block around it: what the lines above and below have in common, and the block that
        // begins above it or ends below it. At the beginning and the end of the text there is none.
        int above = Beside(line, -1), below = above == 0 ? 0 : Beside(line, 1);
        if (below == 0 || below - above > Reach + 1) return known[line] = (0, 0);
        int a = Read(above).Columns, b = Read(below).Columns;
        int steps = a == b ? Up(a, size) : a < b ? 1 + a / size : byIndentation ? Up(b, size) : 1 + b / size;
        return known[line] = (steps, a >= b ? above : below);
    }

    /// <summary>Where a step is, from the left of the text. Columns are as wide as the component makes them; with a font whose
    /// spaces are narrower the lines stay within the white space.</summary>
    public double Place(int line, int step)
    {
        string white = Known(line).Like is var like and > 0 ? Read(like).White : "";
        int column = step * size, columns = 0;
        double x = 0;
        for (int i = 0; i < white.Length && columns < column; i++)
        {
            columns = white[i] == '\t' ? (columns / size + 1) * size : columns + 1;
            x += white[i] == '\t' ? size * wide : space;
        }
        return Math.Min(x, column * wide);
    }
}
