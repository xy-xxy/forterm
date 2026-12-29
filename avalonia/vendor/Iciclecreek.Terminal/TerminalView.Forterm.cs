using System;
using System.Collections.Generic;
using System.Text;
using System.Globalization;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Media;
using Avalonia.Threading;
using XTerm.Buffer;
using XTerm.Common;

namespace Iciclecreek.Terminal
{
    /// <summary>A run of characters of one line to draw in <paramref name="Brush"/>. Positions are UTF-16
    /// indices into the text the provider was given.</summary>
    public readonly record struct TextHighlight(int Start, int Length, IBrush Brush);

    /// <summary>The line the cursor is on, as its screen rows: one text per column, empty for the second
    /// column of a wide character. <paramref name="Written"/> is <see cref="TerminalView.OutputWritten"/>
    /// at that moment.</summary>
    public sealed record TerminalCursorLine(IReadOnlyList<IReadOnlyList<string>> Rows, int Row, int Column, bool Alternate, long Written);

    // Forterm additions, kept apart from the upstream source. All are null by default, which leaves every
    // upstream behaviour as it was.
    public partial class TerminalView
    {
        private Func<string, IReadOnlyList<TextHighlight>>? _highlightProvider;

        /// <summary>
        /// Reviews clipboard text before <see cref="PasteAsync"/> sends it. Gets the raw text and returns
        /// what to send, or null to send nothing. Every paste path of this view goes through PasteAsync.
        /// </summary>
        /// <remarks>
        /// With a filter set the paste is always sent as text: the bracketed-paste MIME announcement
        /// (mode 5522) is not used, because it would hand the program formats the filter never saw.
        /// </remarks>
        public Func<string, Task<string?>>? PasteFilter { get; set; }

        /// <summary>
        /// Sends a paste that <see cref="PasteFilter"/> let through, instead of the view writing it. Gets what
        /// goes in front of it (the keys that delete a keyboard selection the paste replaces, or ""), the
        /// text, and whether the program asked for bracketed paste; the text is not wrapped yet. Lets the host
        /// send a long paste in a way that can be stopped. It is called in turn with the view's own input, which waits until
        /// it returns. Without it the view writes the paste itself.
        /// </summary>
        public Func<string, string, bool, Task>? PasteSender { get; set; }

        /// <summary>
        /// Adjusts the selected text before <see cref="CopyAsync"/> puts it on the clipboard.
        /// </summary>
        public Func<string, string>? CopyFilter { get; set; }

        /// <summary>
        /// Colours for text the program printed in the default foreground. Called with the text of one
        /// physical row whenever that row is rebuilt; earlier spans win where spans overlap. Cells with a
        /// text or background colour of their own, inverse cells, the alternate screen and reverse video are left alone.
        /// </summary>
        public Func<string, IReadOnlyList<TextHighlight>>? HighlightProvider
        {
            get => _highlightProvider;
            set
            {
                if (ReferenceEquals(_highlightProvider, value))
                    return;
                _highlightProvider = value;
                InvalidateRunCaches();
            }
        }

        /// <summary>Bytes of output the emulator has taken in so far. <see cref="OutputReceived"/> is raised
        /// for a chunk just before that chunk is added.</summary>
        public long OutputWritten => System.Threading.Interlocked.Read(ref Counters.Bytes);

        /// <summary>The line the cursor is on, over all the rows it wraps across.</summary>
        public TerminalCursorLine ReadCursorLine()
        {
            lock (_terminalLock)
            {
                var buffer = _terminal.Buffer;
                int at = buffer.YBase + buffer.Y, first = at, last = at;
                while (first > 0 && at - first < _terminal.Rows && buffer.Lines[first] is { IsWrapped: true })
                    first--;
                while (last + 1 < buffer.Lines.Length && last - at < _terminal.Rows && buffer.Lines[last + 1] is { IsWrapped: true })
                    last++;

                var rows = new List<IReadOnlyList<string>>();
                for (int r = first; r <= last; r++)
                {
                    var cells = new List<string>();
                    if (buffer.Lines[r] is { } line)
                    {
                        int end = Math.Min(_terminal.Cols, line.Length);
                        // Blank cells at the end of the line are not text; inside a wrapped line they are.
                        while (r == last && end > 0 && line[end - 1] is { Width: <= 1, CodePoint: 0 or ' ' } && (r > at || end > buffer.X))
                            end--;
                        for (int x = 0; x < end; x++)
                            cells.Add(line[x] is var cell && cell.Width == 0 ? "" : cell.CodePoint == 0 ? " " : cell.Content);
                    }
                    rows.Add(cells);
                }
                return new TerminalCursorLine(rows, at - first, buffer.X, _terminal.IsAlternateBufferActive, OutputWritten);
            }
        }

        /// <summary>How many matches the search holds; one that wrapped counts once.</summary>
        public int SearchMatchCount
        {
            get { lock (_terminalLock) return _search?.MatchCount ?? 0; }
        }

        /// <summary>Index of the current match within <see cref="SearchMatchCount"/>, or -1.</summary>
        public int SearchCurrentMatch
        {
            get { lock (_terminalLock) return _search?.CurrentMatch ?? -1; }
        }

        /// <summary>Searches again for the same text, staying on the current match when it is still there.</summary>
        public int RefreshSearch()
        {
            int count = 0;
            lock (_terminalLock)
            {
                if (_search is { } search)
                {
                    count = search.Refresh();
                    _currentMatchId = search.CurrentMatchId;
                }
            }
            InvalidateVisual();
            return count;
        }

        /// <summary>The highlight brush of each column of a row, or null when nothing on it is highlighted.</summary>
        private IBrush?[]? HighlightColumns(BufferLine line)
        {
            var provider = _highlightProvider;
            if (provider is null || _terminal.ReverseVideo || _terminal.IsAlternateBufferActive)
                return null;

            int cols = Math.Min(_terminal.Cols, line.Length);
            int last = cols - 1;
            while (last >= 0 && line[last] is { Width: <= 1, CodePoint: 0 or ' ' })
                last--;
            if (last < 0)
                return null;

            var text = new StringBuilder(last + 1);
            var columns = new List<int>(last + 1);
            for (int x = 0; x <= last; x++)
            {
                var cell = line[x];
                if (cell.Width == 0)
                    continue;
                string content = cell.CodePoint == 0 ? " " : cell.Content;
                text.Append(content);
                for (int i = 0; i < content.Length; i++)
                    columns.Add(x);
            }

            IReadOnlyList<TextHighlight> spans;
            try { spans = provider(text.ToString()); }
            catch (Exception) { return null; } // a host callback must not cost the frame
            if (spans.Count == 0)
                return null;

            var result = new IBrush?[cols];
            foreach (var span in spans)
            {
                int end = (int)Math.Min(columns.Count, (long)span.Start + span.Length);
                for (int i = Math.Max(0, span.Start); i < end; i++)
                    result[columns[i]] ??= span.Brush;
            }
            return result;
        }

        /// <summary>The brush of a column; the grid may have grown since the row was read.</summary>
        private static IBrush? HighlightAt(IBrush?[]? highlights, int column) =>
            highlights is not null && column < highlights.Length ? highlights[column] : null;

        /// <summary>Whether a highlight may recolour this cell: only text in the default colours. On a
        /// background the program chose, the highlight could be the very same colour.</summary>
        private static bool TakesHighlight(BufferCell cell) =>
            cell.Attributes.GetFgColor() == 256 && cell.Attributes.GetBgColor() == 257 && !cell.Attributes.IsInverse();

        /// <summary>The filtered paste: see <see cref="PasteFilter"/>.</summary>
        private async Task PasteFilteredAsync(string? text, Func<string, Task<string?>> filter)
        {
            if (string.IsNullOrEmpty(text))
                return;

            var session = SessionId;
            var review = filter(text);
            // A keyboard selection is replaced only when nothing could have happened in between: its
            // deletion is keystrokes counted from where the cursor was.
            bool immediate = review.IsCompletedSuccessfully;
            var reviewed = await review;

            // Reviewed for the process the user was looking at, not for one attached since.
            if (string.IsNullOrEmpty(reviewed) || _ptyConnection == null || SessionId != session)
                return;

            var deletion = immediate ? TakeKeyboardSelectionDeletion() : string.Empty;
            if (PasteSender is { } sender)
            {
                // In line with the keys typed before it, and ahead of those typed after it, as SendToPtyAsync would be.
                var connection = _ptyConnection;
                bool bracketed = _terminal.BracketedPasteMode;
                // On the caller's thread: the sender is the host's, and may touch its own UI.
                await _semaphore.WaitAsync();
                try
                {
                    if (ReferenceEquals(_ptyConnection, connection))
                        await sender(deletion, reviewed, bracketed);
                }
                finally
                {
                    _semaphore.Release();
                }
                return;
            }

            if (_terminal.BracketedPasteMode)
                reviewed = $"\u001b[200~{reviewed}\u001b[201~";
            await SendToPtyAsync(deletion + reviewed);
        }

        private bool _steadyCursorOnMove;
        // The cursor's own half of the blink, apart from _cursorBlinkOn, which blinking text (SGR 5) goes on
        // following. UI thread only: Render, the blink timer, keys and focus.
        private bool _cursorDark;
        private (int Column, int AbsoluteRow) _cursorSeenAt;
        private long _cursorMovedAt;

        /// <summary>
        /// Keeps a blinking cursor lit while it moves: from the moment it is somewhere else, or a key is typed, until it
        /// has stood still for a whole <see cref="CursorBlinkRate"/>. Then it blinks as before. Blinking text (SGR 5)
        /// keeps its own rhythm. False by default: the cursor goes dark at every other tick, wherever it is.
        /// </summary>
        /// <remarks>
        /// Where the cursor is is looked at when a frame is drawn and when the blink timer ticks, never by the reader:
        /// output costs nothing more, however much of it there is, and the timer is never restarted.
        /// </remarks>
        public bool SteadyCursorOnMove
        {
            get => _steadyCursorOnMove;
            set
            {
                if (_steadyCursorOnMove == value)
                    return;
                _steadyCursorOnMove = value;
                _cursorDark = false;
                InvalidateVisual();
            }
        }

        /// <summary>Whether the frame being drawn shows the cursor, as far as blinking goes.</summary>
        private bool IsCursorLit()
        {
            if (!_steadyCursorOnMove)
                return _cursorBlinkOn;
            WatchCursor();
            // Without the focus, or with blinking off, nothing ticks: always lit.
            return !_cursorDark || !CursorBlink || !IsFocused;
        }

        /// <summary>The blink timer's tick, for the cursor.</summary>
        private void BlinkCursor()
        {
            if (!_steadyCursorOnMove)
                return;
            // One the program hides is not seen to move; where it is shown again counts then.
            if (_terminal.CursorVisible)
                WatchCursor();
            _cursorDark = !_cursorDark && System.Diagnostics.Stopwatch.GetElapsedTime(_cursorMovedAt) >= _cursorBlinkTimer.Interval;
        }

        private void WatchCursor()
        {
            var at = CaretPosition;
            if (at == _cursorSeenAt)
                return;
            _cursorSeenAt = at;
            _cursorMovedAt = System.Diagnostics.Stopwatch.GetTimestamp();
            _cursorDark = false;
        }

        /// <summary>Lights the cursor for something the user did, before any answer to it moves the cursor.</summary>
        private void HoldCursor()
        {
            if (!_steadyCursorOnMove)
                return;
            _cursorMovedAt = System.Diagnostics.Stopwatch.GetTimestamp();
            if (!_cursorDark)
                return;
            _cursorDark = false;
            RequestPaint();
        }

        private bool _keepScrollbackOnClear;

        /// <summary>
        /// Clearing empties the page, not the session: what was on the screen goes into the scrollback, and the
        /// scrollback stays. Holds for <see cref="ClearScreen"/> and for what a program sends (<c>clear</c>, Ctrl+L,
        /// <c>cls</c>, <c>reset</c>); full-screen programs on the alternate screen are not touched. False by default:
        /// <see cref="ClearScreen"/> and <c>CSI 3 J</c> drop the scrollback.
        /// See <see cref="XTerm.Terminal.KeepScrollbackOnClear"/>.
        /// </summary>
        public bool KeepScrollbackOnClear
        {
            get => _terminal?.KeepScrollbackOnClear ?? _keepScrollbackOnClear;
            set
            {
                _keepScrollbackOnClear = value;
                if (_terminal != null)
                    _terminal.KeepScrollbackOnClear = value;
            }
        }

        /// <summary><see cref="ClearScreen"/> with <see cref="KeepScrollbackOnClear"/>: an empty page with the cursor at its
        /// top, shown even when the view was scrolled back. Nothing is sent to the program.</summary>
        private void ClearPage()
        {
            int oldMax, oldY, newMax, newY;
            lock (_terminalLock)
            {
                oldMax = MaxScrollback;
                oldY = _terminal.Buffer.ViewportY;

                System.Threading.Interlocked.Increment(ref _liveWriteGeneration);
                _terminal.Write("\u001b[H\u001b[2J");   // home, and the screen into the scrollback
                _terminal.Buffer.ScrollToBottom();
                _followBottom = _isAlternateBuffer || _autoScroll;

                // A selection made with the keyboard is of the line the shell is editing: typing would replace what is no
                // longer to be seen. Where that line began is not on the page either. A mouse selection goes with its text.
                if (_kbSelAnchor is not null)
                {
                    _kbSelAnchor = null;
                    _kbSelWholeInput = false;
                    _terminal.Selection.ClearSelection();
                }
                _inputStartRow = -1;
                _lastOutputRow = _terminal.Buffer.YBase + _terminal.Buffer.Y;

                newMax = MaxScrollback;
                newY = _terminal.Buffer.ViewportY;
            }

            // Now, not with the next output: the scroll bar has a longer way up already.
            if (Dispatcher.UIThread.CheckAccess())
                Notify();
            else
                Dispatcher.UIThread.Post(Notify);
            RequestPaint();

            void Notify()
            {
                if (oldMax != newMax)
                    RaisePropertyChanged(MaxScrollbackProperty, oldMax, newMax);
                if (oldY != newY)
                    RaisePropertyChanged(ViewportYProperty, oldY, newY);
            }
        }

        private string? _ghostText;
        private IBrush? _ghostBrush;

        /// <summary>
        /// Text drawn right after the cursor, in <see cref="GhostBrush"/>: something the host suggests the user may
        /// type next. Drawn only on the normal screen, while no IME composition is shown, when the cursor is on screen,
        /// clipped to the right edge. It is not in the buffer and nothing is sent; null draws nothing.
        /// </summary>
        public string? GhostText
        {
            get => _ghostText;
            set
            {
                if (_ghostText == value)
                    return;
                _ghostText = value;
                GhostDrawn = false;
                // At once, not through the throttle: it is set on the UI thread, seldom, and Tab takes only what was drawn.
                InvalidateVisual();
            }
        }

        /// <summary>The last frame drew <see cref="GhostText"/> (at least its first character): what the user sees is
        /// what the host would take. False until a frame has, and again as soon as it changes or a frame did not.</summary>
        public bool GhostDrawn { get; private set; }

        /// <summary>The brush of <see cref="GhostText"/>; null is the foreground at 45% opacity.</summary>
        public IBrush? GhostBrush
        {
            get => _ghostBrush;
            set
            {
                _ghostBrush = value;
                InvalidateVisual();
            }
        }

        /// <summary>The cell the cursor is in, in this view's coordinates (the gutter included); null when the cursor is
        /// not in the rows on screen (scrolled back).</summary>
        public Rect? CursorCell()
        {
            lock (_terminalLock)
            {
                var buffer = _terminal.Buffer;
                int absolute = buffer.YBase + buffer.Y, viewportY = buffer.ViewportY;
                if (absolute < viewportY || absolute >= viewportY + _terminal.Rows)
                    return null;
                double x = buffer.X * _charWidth * RowCellScale(absolute) + Math.Max(0, GutterWidth);
                return new Rect(x, (absolute - viewportY) * _charHeight, _charWidth, _charHeight);
            }
        }

        /// <summary>Draws <see cref="GhostText"/> after the cursor (see there for when).</summary>
        private void RenderGhostText(DrawingContext context, int viewportY, double scale)
        {
            GhostDrawn = false;
            var ghost = _ghostText;
            if (string.IsNullOrEmpty(ghost) || _terminal.IsAlternateBufferActive || !string.IsNullOrEmpty(_inputMethodClient?.PreeditText))
                return;

            int cursorX = _terminal.Buffer.X;
            int absoluteCursorY = _terminal.Buffer.YBase + _terminal.Buffer.Y;
            if (absoluteCursorY < viewportY || absoluteCursorY >= viewportY + _terminal.Rows)
                return;

            int screenY = absoluteCursorY - viewportY;
            var cellScale = RowCellScale(absoluteCursorY);
            double posX = Snap(cursorX * _charWidth * cellScale, scale);
            double posY = Snap(screenY * _charHeight, scale);
            double cellHeight = Snap((screenY + 1) * _charHeight, scale) - posY;

            var brush = _ghostBrush ?? new SolidColorBrush((GetValue(ForegroundProperty) as ISolidColorBrush)?.Color ?? Colors.Gray, 0.45);
            var formattedText = new FormattedText(ghost, CultureInfo.CurrentCulture, FlowDirection.LeftToRight,
                new Typeface(FontFamily, FontStyle, FontWeight), EffectiveFontSize, brush);
            ApplyLigatureSetting(formattedText);

            double textWidth = FitWidth(posX, formattedText.Width * cellScale, _terminal.Cols * _charWidth);
            // Not even its first character fits: not drawn, and not to be taken.
            if (textWidth < _charWidth * cellScale * 0.9)
                return;

            GhostDrawn = true;
            using (context.PushClip(new Rect(posX, posY, textWidth, cellHeight)))
            {
                if (cellScale == 1.0)
                {
                    context.DrawText(formattedText, new Point(posX, posY));
                }
                else
                {
                    var toOrigin = Matrix.CreateTranslation(-posX, -posY);
                    var widen = Matrix.CreateScale(cellScale, 1.0);
                    var back = Matrix.CreateTranslation(posX, posY);
                    using (context.PushTransform(toOrigin * widen * back))
                        context.DrawText(formattedText, new Point(posX, posY));
                }
            }
        }
    }
}
