using Avalonia;
using Avalonia.Media;
using AvaloniaEdit.Document;
using AvaloniaEdit.Editing;
using AvaloniaEdit.Rendering;
using AvaloniaEdit.Utils;
using Forterm.Studio.Services;

namespace Forterm.Studio.Controls;

/// <summary>The bracket beside the caret and the one that belongs to it. Looked for within <see cref="Reach"/> characters;
/// when there is none, nothing is drawn.</summary>
sealed class BracketPair(TextArea area) : IBackgroundRenderer
{
    public const int Reach = 8000;
    const string Opening = "([{", Closing = ")]}";

    public IBrush? Brush { get; set; }
    public IPen? Pen { get; set; }
    public KnownLayer Layer => KnownLayer.Background;

    (ITextSourceVersion? Version, int Caret, (int Open, int Close)? Pair) found;

    /// <summary>The pair at the caret as the text is now.</summary>
    internal (int Open, int Close)? Pair
    {
        get
        {
            if (area.Document is not { } document || area.Caret.Line > document.LineCount) return null;
            int caret = Math.Min(area.Caret.Offset, document.TextLength);
            if (found.Version == null || !ReferenceEquals(found.Version, document.Version) || found.Caret != caret) found = (document.Version, caret, Find(document, caret));
            return found.Pair;
        }
    }

    /// <summary>First what the caret is outside of: behind a closing bracket, before an opening one.</summary>
    internal static (int Open, int Close)? Find(TextDocument document, int caret)
    {
        char before = caret > 0 ? document.GetCharAt(caret - 1) : '\0', after = caret < document.TextLength ? document.GetCharAt(caret) : '\0';
        return (Closing.Contains(before) ? Match(document, caret - 1) : null) ?? (Opening.Contains(after) ? Match(document, caret) : null)
            ?? (Opening.Contains(before) ? Match(document, caret - 1) : null) ?? (Closing.Contains(after) ? Match(document, caret) : null);
    }

    static (int Open, int Close)? Match(TextDocument document, int at)
    {
        char own = document.GetCharAt(at);
        int kind = Opening.IndexOf(own), depth = 0;
        if (kind >= 0)
        {
            string text = document.GetText(at + 1, Math.Min(Reach, document.TextLength - at - 1));
            for (int i = 0; i < text.Length; i++)
                if (text[i] == own) depth++;
                else if (text[i] == Closing[kind] && depth-- == 0) return (at, at + 1 + i);
            return null;
        }
        kind = Closing.IndexOf(own);
        int from = Math.Max(0, at - Reach);
        string above = document.GetText(from, at - from);
        for (int i = above.Length - 1; i >= 0; i--)
            if (above[i] == own) depth++;
            else if (above[i] == Opening[kind] && depth-- == 0) return (from + i, at);
        return null;
    }

    public void Draw(TextView view, DrawingContext context)
    {
        if (!view.VisualLinesValid || Pair is not { } pair) return;
        Mark(pair.Open);
        Mark(pair.Close);

        void Mark(int offset)
        {
            var line = view.Document.GetLineByOffset(offset);
            // A place in a very long line takes too long to find; such lines are not coloured either.
            if (line.Length > EditorSyntax.LongestLine || view.GetVisualLine(line.LineNumber) == null) return;
            var pixel = PixelSnapHelpers.GetPixelSize(view);
            foreach (var rect in BackgroundGeometryBuilder.GetRectsForSegment(view, new TextSegment { StartOffset = offset, Length = 1 }))
                if (rect.Width > 1) context.DrawRectangle(Brush, Pen, PixelSnapHelpers.PixelAlign(new Rect(rect.X - 1, rect.Y, rect.Width + 1, rect.Height - 1), pixel), 2, 2);
        }
    }
}
