using System.Globalization;
using Avalonia;
using Avalonia.Media;
using AvaloniaEdit.Editing;
using AvaloniaEdit.Rendering;
using AvaloniaEdit.Utils;

namespace Forterm.Studio.Controls;

/// <summary>The line numbers of the editor: room on both sides, a line between them and the text, and the numbers of the
/// lines the caret or the selection is in stand out. Takes the place of the component's own margin, which it still is one
/// of: <see cref="AvaloniaEdit.TextEditor.ShowLineNumbers"/> finds and removes it.</summary>
sealed class EditorGutter : LineNumberMargin
{
    /// <summary>Before the numbers, between them and the line, between the line and the text.</summary>
    internal const double Before = 12, After = 10, Gap = 6;

    IBrush? plain, strong, line, current;

    public EditorGutter() { MinWidthInDigits = 3; Cursor = new Avalonia.Input.Cursor(Avalonia.Input.StandardCursorType.Arrow); }

    /// <summary>Of the numbers, of those that stand out, of the line, and behind the number of the caret's line.</summary>
    public void Colour(IBrush plain, IBrush strong, IBrush line, IBrush current)
    {
        (this.plain, this.strong, this.line, this.current) = (plain, strong, line, current);
        InvalidateVisual();
    }

    internal (IBrush? Plain, IBrush? Strong, IBrush? Line) Colours => (plain, strong, line);
    /// <summary>Where the line is, from the left.</summary>
    internal double LineAt => Bounds.Width - Gap - 1;

    protected override Size MeasureOverride(Size availableSize) => new(Before + Math.Ceiling(base.MeasureOverride(availableSize).Width) + After + 1 + Gap, 0);

    /// <summary>The first and the last line whose numbers stand out: those of the selection, otherwise the caret's.</summary>
    internal static (int First, int Last) Marked(TextArea area)
    {
        int caret = area.Caret.Line;
        if (area.Selection is not RectangleSelection && area.Selection.IsEmpty) return (caret, caret);
        var (from, to) = (area.Selection.StartPosition, area.Selection.EndPosition);
        if (from.Location > to.Location) (from, to) = (to, from);
        // Whole lines are selected up to the start of the next one, in which nothing is.
        int last = area.Selection is not RectangleSelection && to.Line > from.Line && to.Column == 1 ? to.Line - 1 : to.Line;
        return (Math.Min(from.Line, caret), Math.Max(last, caret));
    }

    public override void Render(DrawingContext context)
    {
        if (TextView is not { } view || TextArea is not { } area) return;
        double at = PixelSnapHelpers.Round(LineAt, PixelSnapHelpers.GetPixelSize(this).Width);
        // Something to click between the numbers; beside the text a click is one into the text.
        context.FillRectangle(Brushes.Transparent, new Rect(0, 0, at, Bounds.Height));
        if (line != null) context.FillRectangle(line, new Rect(at, 0, 1, Bounds.Height));
        if (!view.VisualLinesValid || area.Document == null) return;
        var (first, last) = Marked(area);
        var other = plain ?? GetValue(Avalonia.Controls.TextBlock.ForegroundProperty);
        foreach (var shown in view.VisualLines)
        {
            int number = shown.FirstDocumentLine.LineNumber;
            bool marked = shown.LastDocumentLine.LineNumber >= first && number <= last;
            if (current != null && area.Caret.Line >= number && area.Caret.Line <= shown.LastDocumentLine.LineNumber)
                context.FillRectangle(current, new Rect(0, shown.VisualTop - view.VerticalOffset, at, shown.Height));
            var text = new FormattedText(number.ToString(CultureInfo.InvariantCulture), CultureInfo.InvariantCulture, FlowDirection.LeftToRight, Typeface, EmSize, marked ? strong ?? other : other);
            context.DrawText(text, new Point(at - After - text.Width, shown.GetTextLineVisualYPosition(shown.TextLines[0], VisualYPosition.TextTop) - view.VerticalOffset));
        }
    }
}
