using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Forterm.Studio.Services;
using Iciclecreek.Terminal;

namespace Forterm.Studio.Controls;

/// <summary>"命令提示" (alpha.23; ↓ to choose, alpha.24): while the user types at a shell prompt, the best suggestion is
/// drawn grey after the cursor (the view's <see cref="TerminalView.GhostText"/>) and a few more are listed under it. ↓ goes
/// into the list and down it, ↑ back up (to the grey one, and from there ↑ is the shell's again); the grey text is always
/// the one chosen, and Tab types its rest. The list is only shown: the mouse does nothing to it. What was typed is read from the screen, after the
/// prompt, so shell history and completion count too; nothing is suggested in a full-screen program, at a question,
/// with text after the cursor (a shell's own suggestion, the user moving back) or at the last column.
/// <para>The screen is the truth, and it lags behind the keyboard (a server far away, a bastion in between). So: any key
/// hides the suggestion; one is shown again only once the screen has caught up: something came after the last key, the
/// characters typed since are all on the line, and nothing changed for one look (120 ms). Tab takes only a suggestion that
/// the view drew, that was made after the last key, whose line is still the line on the screen, and only once per press
/// (a held Tab goes to the shell). Enter records the line only when the screen has caught up too.</para>
/// <para>Nothing is sent by itself: only Tab or a click, through <see cref="AcceptHint"/>. The screen is looked at only
/// while this terminal has the keyboard.</para></summary>
public sealed partial class StudioTerminalControl
{
    /// <summary>Suggestions for what was typed after the prompt; null: none. Unset: no hints at all.</summary>
    public Func<string, CommandSuggestion?>? Suggest { get; set; }
    /// <summary>Types the rest of a suggestion the user took (Tab, a click).</summary>
    public Func<string, Task>? AcceptHint { get; set; }
    /// <summary>The line after the prompt when the user pressed Enter there.</summary>
    public Action<string>? CommandEntered { get; set; }

    DispatcherTimer? hintTimer;
    CommandSuggestion? hinted;
    /// <summary>What the screen was at the last look, and what a suggestion was last made for; one is made when the
    /// screen stayed the same for a look.</summary>
    (long, int, int) lastLook = (-2, 0, 0), madeFor = (-3, 0, 0);
    /// <summary>Output when the last key was pressed; keys pressed so far; keys pressed when the suggestion was made.</summary>
    long keyOutput = -1;
    long keys, keysAtHint;
    /// <summary>Characters typed since the screen was last caught up with; null after a key that is no character
    /// (Backspace, arrows, a control key): then only "something came, and stayed" counts.</summary>
    string? typed = "";
    bool tabHeld;
    /// <summary>Which of the list is chosen (↓, ↑): -1 the best, drawn grey.</summary>
    int chosen = -1;
    Canvas? hintLayer;
    Border? hintList;
    StackPanel? hintRows;
    TerminalView? hintView;

    /// <summary>The suggestion shown now (tests).</summary>
    internal CommandSuggestion? Hinted => hinted;
    internal bool IsHintListShown => hintList?.IsVisible == true;
    /// <summary>What the view draws after the cursor now (tests).</summary>
    internal string? GhostShown => View?.GhostText;
    /// <summary>The rows of the list (tests).</summary>
    internal IReadOnlyList<Control> HintRows => hintRows?.Children.ToList() ?? [];
    /// <summary>Which row of the list is chosen; -1: none, the best (tests).</summary>
    internal int Chosen => chosen;

    void InitHints()
    {
        AddHandler(KeyDownEvent, OnHintKey, RoutingStrategies.Tunnel);
        AddHandler(KeyUpEvent, (_, e) => { if (e.Key == Key.Tab) tabHeld = false; }, RoutingStrategies.Tunnel, handledEventsToo: true);
        AddHandler(TextInputEvent, OnHintText, RoutingStrategies.Tunnel, handledEventsToo: true);
        GotFocus += (_, _) =>
        {
            if (Suggest == null) return;
            hintTimer ??= new DispatcherTimer(TimeSpan.FromMilliseconds(120), DispatcherPriority.Background, (_, _) => RefreshHints());
            hintTimer.Start();
        };
        LostFocus += (_, _) => { hintTimer?.Stop(); HideHints(); };
        DetachedFromVisualTree += (_, _) => { hintTimer?.Stop(); HideHints(); };
    }

    static bool IsModifier(Key key) => key is Key.LeftShift or Key.RightShift or Key.LeftCtrl or Key.RightCtrl or Key.LeftAlt or Key.RightAlt or Key.LWin or Key.RWin;

    void OnHintKey(object? sender, KeyEventArgs e)
    {
        if (Suggest == null || IsModifier(e.Key)) return;
        // ↓ and ↑ choose in the list while it is shown for the line on the screen; otherwise they are the shell's (history).
        if (e.Key is Key.Down or Key.Up && e.KeyModifiers == KeyModifiers.None && hinted is { Others.Count: > 0 } list && keysAtHint == keys && IsHintListShown
            && (e.Key == Key.Down || chosen >= 0))
        {
            e.Handled = true;
            Choose(e.Key == Key.Down ? Math.Min(chosen + 1, list.Others.Count - 1) : chosen - 1);
            return;
        }
        if (e.Key == Key.Tab && e.KeyModifiers == KeyModifiers.None)
        {
            bool repeat = tabHeld;
            tabHeld = true;
            if (!repeat && Taken() is { } rest && AcceptHint is { } accept)
            {
                e.Handled = true;
                Pressed(null);
                _ = accept(rest);
                return;
            }
        }
        else if (e.Key is Key.Enter or Key.Return && e.KeyModifiers == KeyModifiers.None && CommandEntered is { } entered && CaughtUp() && ReadInput() is { } line && line.Trim().Length > 0)
            entered(line);
        // A key that types a character (its text follows as text input); anything else changes the line in ways only the
        // screen will tell.
        bool character = e.KeyModifiers is KeyModifiers.None or KeyModifiers.Shift && e.KeySymbol is { Length: > 0 } symbol && !symbol.Any(char.IsControl);
        Pressed(character ? "" : null);
    }

    /// <summary>A key went to the program: the suggestion goes, until the screen shows what the key did.
    /// <paramref name="character"/>: "" while its character (if any) is still to come as text input; null: no character.</summary>
    void Pressed(string? character)
    {
        HideHints();
        keys++;
        keyOutput = OutputWritten;
        if (character == null) typed = null;
    }

    void OnHintText(object? sender, TextInputEventArgs e)
    {
        if (Suggest == null || string.IsNullOrEmpty(e.Text)) return;
        if (typed != null && e.Text.All(c => !char.IsControl(c)) && typed.Length < 200) typed += e.Text;
        else typed = null;
    }

    /// <summary>The rest of the chosen suggestion (or the best).</summary>
    string? Rest(CommandSuggestion found) => chosen >= 0 && chosen < found.Others.Count ? found.Others[chosen].Text[found.Input.Length..] : found.Ghost;

    /// <summary>The rest of the suggestion Tab may take now, or null: the one chosen, drawn, made after the last key, its
    /// line still the line on the screen.</summary>
    string? Taken()
    {
        if (hinted is not { } taken || Rest(taken) is not { Length: > 0 } rest || keysAtHint != keys || View is not { GhostDrawn: true }) return null;
        return ReadInput() == taken.Input ? rest : null;
    }

    /// <summary>Chooses a row of the list (-1: the best): its rest is drawn grey, the row marked.</summary>
    void Choose(int row)
    {
        if (hinted is not { } found || View is not { } view) return;
        chosen = Math.Clamp(row, -1, found.Others.Count - 1);
        view.GhostText = Rest(found);
        for (int i = 0; hintRows != null && i < hintRows.Children.Count; i++)
            if (hintRows.Children[i] is Border marked)
            {
                if (i == chosen) marked.Bind(Border.BackgroundProperty, marked.GetResourceObservable("St.Selected"));
                else marked.Background = Brushes.Transparent;
            }
    }

    /// <summary>Something came after the last key, and every character typed since is on the line.</summary>
    bool CaughtUp() => OutputWritten != keyOutput && (typed is not { Length: > 0 } run || ReadInput() is { } input && input.EndsWith(run, StringComparison.Ordinal));

    /// <summary>What was typed after the prompt, when the cursor is at its end on the normal screen, not in the last
    /// column; null otherwise.</summary>
    internal string? ReadInput()
    {
        if (!templateApplied || View is not { Terminal: not null } view) return null;
        var line = view.ReadCursorLine();
        if (line.Alternate || line.Column >= view.Terminal.Cols - 1) return null;
        var row = line.Rows[line.Row];
        string before = string.Concat(line.Rows.Take(line.Row).SelectMany(r => r).Concat(row.Take(line.Column)));
        string after = string.Concat(row.Skip(line.Column).Concat(line.Rows.Skip(line.Row + 1).SelectMany(r => r)));
        if (after.Trim().Length > 0) return null;
        return CommandHints.Split(before)?.Input;
    }

    /// <summary>One look at the screen (the timer, while this terminal has the keyboard).</summary>
    internal void RefreshHints()
    {
        if (Suggest is not { } suggest || !templateApplied || View is not { Terminal: not null } view || !IsEffectivelyVisible || !view.IsKeyboardFocusWithin)
        {
            if (hinted != null) HideHints();
            return;
        }
        var cell = view.CursorCell();
        var look = (OutputWritten, (int)(cell?.X ?? -1), (int)(cell?.Y ?? -1));
        bool steady = look == lastLook;
        lastLook = look;
        // Changed since the last look: wait for it to stay. Already looked at as it is: nothing new.
        if (!steady || look == madeFor) return;
        madeFor = look;
        if (keyOutput >= 0 && OutputWritten == keyOutput) return;
        string? input = cell == null ? null : ReadInput();
        if (typed is { Length: > 0 } run)
        {
            // The rest of what was typed is still on its way.
            if (input == null || !input.EndsWith(run, StringComparison.Ordinal)) { madeFor = (-3, 0, 0); return; }
        }
        typed = "";
        var found = input == null ? null : suggest(input);
        if (found == null) { ClearShown(); return; }
        hinted = found;
        keysAtHint = keys;
        chosen = -1;
        view.GhostText = found.Ghost;
        ShowList(view, found, cell!.Value);
    }

    void ClearShown()
    {
        hinted = null;
        chosen = -1;
        if (View is { } view) view.GhostText = null;
        if (hintList != null) hintList.IsVisible = false;
    }

    /// <summary>Hides the suggestion; the next steady look at the screen may show one again.</summary>
    public void HideHints()
    {
        ClearShown();
        madeFor = (-3, 0, 0);
    }

    void ShowList(TerminalView view, CommandSuggestion found, Rect cell)
    {
        if (found.Others.Count == 0) { if (hintList != null) hintList.IsVisible = false; return; }
        if (!ReferenceEquals(hintView, view) || hintLayer == null)
        {
            hintView = view;
            hintRows = new StackPanel { Spacing = 0 };
            var footer = new TextBlock { Text = "↓ ↑ 选择 · Tab 填入", FontSize = 10.5, Opacity = 0.55, Margin = new Thickness(6, 3, 6, 1) };
            hintList = new Border
            {
                Classes = { "hint-list" },
                Child = new StackPanel { Children = { hintRows, footer } },
                IsHitTestVisible = false,
                CornerRadius = new CornerRadius(5),
                Padding = new Thickness(3),
                BorderThickness = new Thickness(1),
                IsVisible = false,
                Focusable = false,
            };
            hintList.Bind(Border.BackgroundProperty, hintList.GetResourceObservable("St.Menu"));
            hintList.Bind(Border.BorderBrushProperty, hintList.GetResourceObservable("St.Line"));
            hintList.Bind(TextElement.ForegroundProperty, hintList.GetResourceObservable("St.Text"));
            // Only shown: clicks and drags go to the screen below.
            hintLayer = new Canvas { IsHitTestVisible = false, Background = null, Children = { hintList } };
            AdornerLayer.SetAdorner(view, hintLayer);
        }
        hintRows!.Children.Clear();
        foreach (var hint in found.Others)
        {
            var text = new TextBlock { Text = hint.Text, FontFamily = view.FontFamily, FontSize = Math.Max(10, view.FontSize - 1), TextTrimming = TextTrimming.CharacterEllipsis, MaxWidth = 360 };
            var note = new TextBlock { Text = hint.Note, FontSize = 11, Opacity = 0.6, Margin = new Thickness(14, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis, MaxWidth = 220 };
            var row = new Border { Padding = new Thickness(6, 2), CornerRadius = new CornerRadius(3), Background = Brushes.Transparent, Child = new StackPanel { Orientation = Orientation.Horizontal, Children = { text, note } } };
            hintRows.Children.Add(row);
        }
        hintList!.IsVisible = true;
        hintList.Measure(Size.Infinity);
        var size = hintList.DesiredSize;
        double x = Math.Max(0, Math.Min(cell.X, view.Bounds.Width - size.Width - 4));
        // Under the line; above it where there is no room below.
        double y = cell.Bottom + size.Height + 2 <= view.Bounds.Height ? cell.Bottom + 2 : Math.Max(0, cell.Y - size.Height - 2);
        Canvas.SetLeft(hintList, x);
        Canvas.SetTop(hintList, y);
    }
}
