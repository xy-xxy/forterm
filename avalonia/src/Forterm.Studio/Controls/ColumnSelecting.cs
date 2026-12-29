using System.Diagnostics;
using Avalonia;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Threading;
using AvaloniaEdit;
using AvaloniaEdit.Document;
using AvaloniaEdit.Editing;
using AvaloniaEdit.Rendering;
using AvaloniaEdit.Utils;

namespace Forterm.Studio.Controls;

/// <summary>Holding the middle button and moving selects a column (a <see cref="RectangleSelection"/>), as in IntelliJ
/// IDEA; what is typed then goes into every line of it. A click with it only places the caret. Also draws a caret in every
/// line of a column that has no width.</summary>
sealed class ColumnSelecting : IBackgroundRenderer
{
    /// <summary>The most lines of a column. The component looks for every line of it among all the others, whenever it
    /// changes: twice as many take four times as long.</summary>
    internal const int Most = 2000;
    /// <summary>From how many lines on a column is let go of while the text changes.</summary>
    const int Tall = 30;
    /// <summary>How far the pointer moves before it is more than a click.</summary>
    const double Still = 4;

    readonly TextArea area;
    readonly TextView view;
    readonly Action focus;
    /// <summary>Goes on while the pointer is held outside of the text and does not move.</summary>
    readonly DispatcherTimer beyond;
    IPointer? pointer;
    TextViewPosition start, reached;
    Point pressed, last;
    bool moved, revealing, waiting;
    TimeSpan took;

    public ColumnSelecting(TextArea area, Action focus)
    {
        this.area = area;
        this.focus = focus;
        view = area.TextView;
        beyond = new DispatcherTimer(TimeSpan.FromMilliseconds(40), DispatcherPriority.Input, (_, _) => { if (!new Rect(view.Bounds.Size).Contains(last)) Extend(); }) { IsEnabled = false };
        // Before anything else sees them: the middle button must not paste, move the caret by itself or begin something else.
        area.AddHandler(InputElement.PointerPressedEvent, OnPressed, RoutingStrategies.Tunnel);
        area.AddHandler(InputElement.PointerMovedEvent, OnMoved, RoutingStrategies.Tunnel);
        area.AddHandler(InputElement.PointerReleasedEvent, OnReleased, RoutingStrategies.Tunnel);
        area.AddHandler(InputElement.PointerCaptureLostEvent, (_, _) => End(), RoutingStrategies.Direct | RoutingStrategies.Bubble, handledEventsToo: true);
        area.DocumentChanged += (_, e) =>
        {
            End();
            // Weak, as the component's own: a document lives longer than the view that shows it.
            if (e.OldDocument != null) TextDocumentWeakEventManager.Changing.RemoveHandler(e.OldDocument, OnChanging);
            if (e.NewDocument != null) TextDocumentWeakEventManager.Changing.AddHandler(e.NewDocument, OnChanging);
        };
        if (area.Document != null) TextDocumentWeakEventManager.Changing.AddHandler(area.Document, OnChanging);
        // The wheel turned while the button is held: another line is under the pointer.
        view.ScrollOffsetChanged += (_, _) => { if (pointer != null && moved && !revealing) Later(); };
        view.BackgroundRenderers.Add(this);
    }

    public IBrush? Caret { get; set; }
    public KnownLayer Layer => KnownLayer.Background;
    internal bool IsSelecting => pointer != null;

    void OnPressed(object? sender, PointerPressedEventArgs e)
    {
        var now = e.GetCurrentPoint(view);
        if (pointer != null) { e.Handled = true; return; } // another button meanwhile
        if (now.Properties.PointerUpdateKind != PointerUpdateKind.MiddleButtonPressed) return;
        e.Handled = true;
        // While something is being selected with the left button the middle one does nothing.
        if (now.Properties.IsLeftButtonPressed || now.Properties.IsRightButtonPressed || Line(now.Position) is not { } line) return;
        focus();
        area.ClearSelection();
        area.Caret.Position = line.GetTextViewPosition(InText(now.Position), allowVirtualSpace: false);
        area.Caret.DesiredXPos = double.NaN;
        if (Column(now.Position) is not { } at) return;
        start = reached = at;
        pressed = last = now.Position;
        moved = false;
        took = default;
        e.Pointer.Capture(area);
        if (!ReferenceEquals(e.Pointer.Captured, area)) return;
        pointer = e.Pointer;
        beyond.Start();
    }

    void OnMoved(object? sender, PointerEventArgs e)
    {
        if (pointer == null || !ReferenceEquals(e.Pointer, pointer)) return;
        e.Handled = true;
        var now = e.GetCurrentPoint(view);
        if (!now.Properties.IsMiddleButtonPressed) { End(); return; } // let go where nobody told us
        last = now.Position;
        // A tall column takes its time: then once for all the moves that have come meanwhile.
        if (took < TimeSpan.FromMilliseconds(15)) Extend(); else Later();
    }

    void OnReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (pointer == null || !ReferenceEquals(e.Pointer, pointer)) return;
        e.Handled = true;
        if (e.InitialPressMouseButton != MouseButton.Middle) return;
        last = e.GetPosition(view);
        Extend();
        End();
    }

    /// <summary>What has been selected stays.</summary>
    public void End()
    {
        beyond.Stop();
        if (pointer is not { } held) return;
        pointer = null;
        if (ReferenceEquals(held.Captured, area)) held.Capture(null);
    }

    void Later()
    {
        if (waiting) return;
        waiting = true;
        Dispatcher.UIThread.Post(() => { waiting = false; Extend(); }, DispatcherPriority.Background);
    }

    void Extend()
    {
        if (pointer == null || area.Document is not { } document || start.Line > document.LineCount) return;
        if (!moved && Math.Abs(last.X - pressed.X) < Still && Math.Abs(last.Y - pressed.Y) < Still) return;
        if (Column(last) is not { } at || at == reached) return;
        long began = Stopwatch.GetTimestamp();
        moved = true;
        reached = at;
        // The selection first: only with it the caret may be behind the end of a line.
        if (at == start) area.ClearSelection(); else area.Selection = new RectangleSelection(area, start, at);
        area.Caret.Position = at;
        area.Caret.DesiredXPos = double.NaN;
        Reveal();
        took = Stopwatch.GetElapsedTime(began);
    }

    /// <summary>Within what is shown, in the coordinates of the whole text.</summary>
    Point InText(Point at) => new(Math.Clamp(at.X, 0, Math.Max(0, view.Bounds.Width)) + view.HorizontalOffset,
        Math.Min(Math.Clamp(at.Y, 0, Math.Max(0, view.Bounds.Height - 1)) + view.VerticalOffset, Math.Max(0, view.DocumentHeight - 0.01)));

    VisualLine? Line(Point at) => area.Document == null ? null : view.GetVisualLineFromVisualTop(InText(at).Y);

    /// <summary>The line and column under the pointer, also behind the end of the line. Of a wrapped line it is the first
    /// row: a column does not reach the others. No further from where the column began than it may be tall.</summary>
    TextViewPosition? Column(Point at)
    {
        if (Line(at) is not { } line) return null;
        int number = line.FirstDocumentLine.LineNumber;
        if (pointer != null && Math.Abs(number - start.Line) >= Most)
            line = view.GetOrConstructVisualLine(area.Document.GetLineByNumber(number < start.Line ? start.Line - Most + 1 : start.Line + Most - 1));
        int column = line.GetVisualColumn(line.TextLines[0], InText(at).X, allowVirtualSpace: true);
        return new TextViewPosition(area.Document.GetLocation(line.FirstDocumentLine.Offset + line.GetRelativeOffset(column)), column) { IsAtEndOfLine = true };
    }

    /// <summary>Like <see cref="AvaloniaEdit.Editing.Caret.BringCaretToView()"/>, further the further outside the pointer is, and never
    /// to the right of the longest line: there is nothing to scroll to, and the view would jump back.</summary>
    void Reveal()
    {
        double outside = Math.Max(Math.Max(-last.Y, last.Y - view.Bounds.Height), 0), border = Math.Clamp(outside / 2, 5, Math.Max(5, view.Bounds.Height / 4));
        var caret = area.Caret.CalculateCaretRectangle();
        double right = Math.Max(view.HorizontalOffset + view.Bounds.Width, ((ILogicalScrollable)view).Extent.Width), x = Math.Max(0, caret.X - 5);
        revealing = true;
        try { view.MakeVisible(new Rect(Math.Min(x, right), caret.Y - border, Math.Max(0, Math.Min(caret.Right + 5, right) - Math.Min(x, right)), caret.Height + 2 * border)); }
        finally { revealing = false; }
    }

    /// <summary>The component makes the whole selection anew after every single change, and typing into a column is one change
    /// for each of its lines: with some hundred of them every key took a second. So a tall one is let go of before the first
    /// change. What is typed into it, deleted from it or undone makes the new column at the end all the same; only an edit that
    /// is not about the column (Tab, which indents the lines) leaves none.</summary>
    void OnChanging(object? sender, DocumentChangeEventArgs e)
    {
        if (area.Selection is RectangleSelection column && Math.Abs(column.EndPosition.Line - column.StartPosition.Line) >= Tall) area.ClearSelection();
    }

    // ---------- carets ----------

    /// <summary>One in every line in sight: the component draws only its own, in the last one.</summary>
    public void Draw(TextView textView, DrawingContext context)
    {
        if (Caret == null || !view.VisualLinesValid || view.VisualLines.Count == 0 || area.Selection is not RectangleSelection { Length: 0 } column) return;
        int from = view.VisualLines[0].FirstDocumentLine.Offset, to = view.VisualLines[^1].LastDocumentLine.EndOffset;
        double pixel = PixelSnapHelpers.GetPixelSize(view).Width;
        foreach (var part in column.Segments)
        {
            if (part.StartOffset < from || part.StartOffset > to || part.StartVisualColumn != part.EndVisualColumn) continue;
            if (view.GetVisualLine(view.Document.GetLineByOffset(part.StartOffset).LineNumber) is not { } line) continue;
            var row = line.TextLines[0];
            double x = line.GetTextLineVisualXPosition(row, part.StartVisualColumn) - view.HorizontalOffset, y = line.GetTextLineVisualYPosition(row, VisualYPosition.LineTop) - view.VerticalOffset;
            context.FillRectangle(Caret, new Rect(PixelSnapHelpers.Round(x, pixel), y, Math.Max(1, pixel), Math.Max(row.Height, view.DefaultLineHeight)));
        }
    }
}
