using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Markup.Xaml;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;
using AvaloniaEdit;
using AvaloniaEdit.Document;
using AvaloniaEdit.Editing;
using AvaloniaEdit.Rendering;
using Forterm.Studio.Controls;
using Forterm.Studio.Services;
using Forterm.Studio.ViewModels;

namespace Forterm.Studio.Views;

/// <summary>The editor's colours are those of the terminal scheme: background, text, selection and syntax.</summary>
public sealed partial class EditorView : UserControl
{
    readonly TextEditor editor;
    readonly TextBox findText, replaceText, lineText;
    readonly TextBlock position, selection, size, numbers, guidesText, wrap;
    readonly FoundRenderer found = new();
    readonly IndentGuides guides;
    readonly BracketPair brackets;
    readonly ColumnSelecting columns;
    /// <summary>The line numbers; null while they are not shown.</summary>
    EditorGutter? gutter;
    EditorTabViewModel? model;

    public EditorView()
    {
        AvaloniaXamlLoader.Load(this);
        editor = this.FindControl<TextEditor>("Editor")!;
        findText = this.FindControl<TextBox>("FindText")!;
        replaceText = this.FindControl<TextBox>("ReplaceText")!;
        lineText = this.FindControl<TextBox>("LineText")!;
        position = this.FindControl<TextBlock>("PositionText")!;
        selection = this.FindControl<TextBlock>("SelectionText")!;
        size = this.FindControl<TextBlock>("SizeText")!;
        numbers = this.FindControl<TextBlock>("NumbersText")!;
        guidesText = this.FindControl<TextBlock>("GuidesText")!;
        wrap = this.FindControl<TextBlock>("WrapText")!;
        editor.Options.EnableHyperlinks = false;
        editor.Options.EnableEmailHyperlinks = false;
        editor.Options.HighlightCurrentLine = true;
        guides = new IndentGuides(editor.TextArea);
        brackets = new BracketPair(editor.TextArea);
        editor.TextArea.TextView.BackgroundRenderers.Add(guides);
        editor.TextArea.TextView.BackgroundRenderers.Add(brackets);
        editor.TextArea.TextView.BackgroundRenderers.Add(found);
        columns = new ColumnSelecting(editor.TextArea, FocusText);
        // The component's own search panel has patterns without limits; ours takes its place and its keys.
        editor.TemplateApplied += (_, _) => Dispatcher.UIThread.Post(() => { try { editor.SearchPanel?.Uninstall(); } catch (InvalidOperationException) { } });
        editor.TextArea.Caret.PositionChanged += (_, _) => OnMoved();
        editor.TextArea.SelectionChanged += (_, _) => OnMoved();
        DataContextChanged += (_, _) => Bind(DataContext as EditorTabViewModel);
        ActualThemeVariantChanged += (_, _) => ApplyColours();
        AddHandler(KeyDownEvent, OnKeys, RoutingStrategies.Tunnel);
        AddHandler(PointerWheelChangedEvent, OnWheel, RoutingStrategies.Tunnel);
        this.FindControl<Button>("FindButton")!.Click += (_, _) => model?.Find.Open(replace: false);
        this.FindControl<Button>("PositionButton")!.Click += (_, _) => model?.Find.OpenLine();
        this.FindControl<Button>("NumbersButton")!.Click += (_, _) => Save(p => p with { EditorLineNumbers = !p.EditorLineNumbers });
        this.FindControl<Button>("GuidesButton")!.Click += (_, _) => Save(p => p with { EditorIndentGuides = !p.EditorIndentGuides });
        this.FindControl<Button>("WrapButton")!.Click += (_, _) => Save(p => p with { EditorWrap = !p.EditorWrap });
        followText = new DispatcherTimer(TimeSpan.FromMilliseconds(200), DispatcherPriority.Background, (_, _) => { followText!.Stop(); model?.Find.FollowText(); }) { IsEnabled = false };
    }

    readonly DispatcherTimer followText;

    void Save(Func<StudioPreferences, StudioPreferences> change)
    {
        if (model?.SavePreferences is { } save) save(change); else Appearance.Apply(change(Appearance.Current));
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        Appearance.Changed += OnAppearance;
        OnAppearance(Appearance.Current);
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        Appearance.Changed -= OnAppearance;
        followText.Stop();
        columns.End();
    }

    void OnAppearance(StudioPreferences p)
    {
        editor.FontFamily = p.EditorFont.Length > 0 ? new FontFamily(p.EditorFont + "," + Appearance.MonospaceStack) : Appearance.TerminalFontFamily(p);
        editor.FontSize = p.EditorFontSize;
        editor.WordWrap = p.EditorWrap;
        ShowNumbers(p.EditorLineNumbers);
        guides.IsOn = p.EditorIndentGuides;
        editor.TextArea.TextView.InvalidateVisual();
        editor.Options.ShowSpaces = p.EditorWhitespace;
        editor.Options.ShowTabs = p.EditorWhitespace;
        editor.Options.IndentationSize = p.EditorTab;
        editor.Options.ConvertTabsToSpaces = p.EditorSpaces;
        model?.FollowSettings();
        numbers.Text = p.EditorLineNumbers ? "行号：开" : "行号：关";
        guidesText.Text = p.EditorIndentGuides ? "缩进线：开" : "缩进线：关";
        wrap.Text = p.EditorWrap ? "自动换行：开" : "自动换行：关";
        ApplyColours();
        ShowPositionSoon();
    }

    /// <summary>The component puts its own margin and a dotted line there; ours takes the place of both.</summary>
    void ShowNumbers(bool shown)
    {
        editor.ShowLineNumbers = shown;
        // With the numbers the text begins behind their line, which goes from edge to edge; without them it needs some room of its own.
        editor.Padding = new Thickness(shown ? 0 : 8, 0, 0, 0);
        if (!shown) { gutter = null; return; }
        if (gutter != null) return;
        var margins = editor.TextArea.LeftMargins;
        for (int i = margins.Count - 1; i >= 0; i--) if (margins[i] is LineNumberMargin || DottedLineMargin.IsDottedLineMargin(margins[i])) margins.RemoveAt(i);
        margins.Insert(0, gutter = new EditorGutter());
        ColourNumbers();
    }

    /// <summary>The number of the line, its block and its bracket stand out: they are drawn again when the caret moves. How
    /// the text looks does not change.</summary>
    void OnMoved()
    {
        gutter?.InvalidateVisual();
        editor.TextArea.TextView.InvalidateVisual();
        ShowPositionSoon();
    }

    void Bind(EditorTabViewModel? next)
    {
        if (model != null)
        {
            model.PropertyChanged -= OnModelChanged;
            model.Document.Changed -= OnTextChanged;
            model.Find.FocusWanted -= OnFocusWanted;
            model.Find.Updated -= OnFound;
            model.Find.Closed -= OnFindClosed;
            model.Find.Selection = null;
            model.Find.Select = null;
        }
        columns.End();
        model = next;
        found.Find = next?.Find;
        if (model != null)
        {
            model.PropertyChanged += OnModelChanged;
            model.Document.Changed += OnTextChanged;
            model.Find.FocusWanted += OnFocusWanted;
            model.Find.Updated += OnFound;
            model.Find.Closed += OnFindClosed;
            model.Find.Selection = () => (editor.SelectionStart, editor.SelectionLength);
            model.Find.Select = Go;
        }
        ApplyColours();
        ShowPositionSoon();
    }

    void OnModelChanged(object? sender, PropertyChangedEventArgs e) { if (e.PropertyName == nameof(EditorTabViewModel.ColouredLanguage)) ApplyColours(); }

    void OnTextChanged(object? sender, DocumentChangeEventArgs e)
    {
        ShowPositionSoon();
        if (model?.Find.IsOpen == true) { followText.Stop(); followText.Start(); }
    }

    // ---------- find ----------

    void OnFocusWanted() => Dispatcher.UIThread.Post(() =>
    {
        if (model is not { } m || KeyboardFocus.IsElsewhere(this)) return;
        var box = m.Find.IsGoingToLine ? lineText : findText;
        box.Focus();
        box.SelectAll();
    });

    void OnFound() => editor.TextArea.TextView.InvalidateLayer(KnownLayer.Selection);
    void OnFindClosed() => Dispatcher.UIThread.Post(FocusText);

    void Go(int offset, int length)
    {
        if (model == null) return;
        offset = Math.Clamp(offset, 0, model.Document.TextLength);
        editor.Select(offset, Math.Clamp(length, 0, model.Document.TextLength - offset));
        var at = model.Document.GetLocation(offset);
        editor.ScrollTo(at.Line, at.Column);
    }

    static readonly bool Mac = OperatingSystem.IsMacOS();
    static KeyModifiers Main => Mac ? KeyModifiers.Meta : KeyModifiers.Control;

    void OnKeys(object? sender, KeyEventArgs e)
    {
        if (model is not { } m) return;
        bool inFind = ReferenceEquals(e.Source, findText) || ReferenceEquals(e.Source, replaceText), inLine = ReferenceEquals(e.Source, lineText);
        bool composing = e.Key == Key.ImeProcessed || e.Source is TextBox box && box.FindDescendantPreedit();
        if (composing) return;
        var find = m.Find;
        if (e.Key == Key.F && e.KeyModifiers == Main || Shortcuts.Matches(Shortcuts.Find, e)) find.Open(replace: false);
        else if (Mac ? e.Key == Key.F && e.KeyModifiers == (KeyModifiers.Meta | KeyModifiers.Alt) : e.Key == Key.H && e.KeyModifiers == KeyModifiers.Control) find.Open(replace: true);
        else if (e.Key == Key.G && e.KeyModifiers == KeyModifiers.Control) find.OpenLine();
        else if (e.Key == Key.F3 && find.IsOpen || Mac && e.Key == Key.G && e.KeyModifiers.HasFlag(KeyModifiers.Meta) && find.IsOpen) (e.KeyModifiers.HasFlag(KeyModifiers.Shift) ? find.PreviousCommand : find.NextCommand).Execute(null);
        else if (e.Key == Key.Escape && (find.IsOpen || find.IsGoingToLine)) find.Close();
        else if (e.Key == Key.Enter && ReferenceEquals(e.Source, findText)) (e.KeyModifiers.HasFlag(KeyModifiers.Shift) ? find.PreviousCommand : find.NextCommand).Execute(null);
        else if (e.Key == Key.Enter && ReferenceEquals(e.Source, replaceText)) find.ReplaceCommand.Execute(null);
        else if (e.Key == Key.Enter && inLine) find.GoCommand.Execute(null);
        else return;
        e.Handled = true;
    }

    double turned;

    /// <summary>Cmd / Ctrl + wheel changes the size of the text; a touchpad turns by fractions.</summary>
    void OnWheel(object? sender, PointerWheelEventArgs e)
    {
        if (e.Delta.Y == 0 || e.KeyModifiers != Main) return;
        e.Handled = true;
        if (Math.Sign(turned) != Math.Sign(e.Delta.Y)) turned = 0;
        turned += e.Delta.Y;
        if (Math.Abs(turned) < 1) return;
        int by = Math.Sign(turned);
        turned = 0;
        Save(p => p with { EditorFontSize = p.EditorFontSize + by });
    }

    bool positionWanted;

    /// <summary>Not while the text is being changed: caret and selection are still those of the text before.</summary>
    void ShowPositionSoon()
    {
        if (positionWanted) return;
        positionWanted = true;
        Dispatcher.UIThread.Post(() => { positionWanted = false; ShowPosition(); }, DispatcherPriority.Background);
    }

    void ShowPosition()
    {
        if (model == null || !ReferenceEquals(editor.Document, model.Document)) return;
        var caret = editor.TextArea.Caret;
        position.Text = $"行 {caret.Line}，列 {caret.Column}";
        var selected = editor.TextArea.Selection;
        int length = selected.Length, lines = Math.Abs(selected.EndPosition.Line - selected.StartPosition.Line) + 1;
        string rows = lines == ColumnSelecting.Most ? $"{lines} 行（最多）" : $"{lines} 行";
        selection.Text = selected is RectangleSelection ? length > 0 ? $"列选 {rows}，{length} 个字符" : $"列选 {rows}，同时输入"
            : length > 0 ? $"已选 {length} 个字符" + (selected.IsMultiline ? $"，{lines} 行" : "") : "";
        size.Text = $"共 {model.Document.LineCount} 行，{model.Document.TextLength} 个字符";
    }

    /// <summary>Marks what was found, and the current one more.</summary>
    sealed class FoundRenderer : IBackgroundRenderer
    {
        public EditorFindViewModel? Find { get; set; }
        public IBrush? Brush { get; set; }
        public IPen? Pen { get; set; }
        public KnownLayer Layer => KnownLayer.Selection;

        const int LongLine = 1000;
        static readonly TimeSpan Longest = TimeSpan.FromMilliseconds(25);

        /// <summary>Only what is in sight, and for a limited time: a place in a long line is expensive to find.</summary>
        public void Draw(TextView textView, DrawingContext context)
        {
            if (Find is not { IsOpen: true, Matches: { Count: > 0 } matches } find || !textView.VisualLinesValid || textView.VisualLines.Count == 0) return;
            var clock = System.Diagnostics.Stopwatch.StartNew();
            foreach (var line in textView.VisualLines)
            {
                var (from, to) = InSight(textView, line);
                int low = 0, high = matches.Count;
                while (low < high) { int middle = (low + high) / 2; if (matches[middle].EndOffset < from) low = middle + 1; else high = middle; }
                for (int i = low; i < matches.Count && matches[i].StartOffset <= to; i++)
                {
                    if (matches[i].Length == 0 || i != find.Current && clock.Elapsed > Longest) continue;
                    foreach (var rect in BackgroundGeometryBuilder.GetRectsForSegment(textView, matches[i]))
                        context.DrawRectangle(Brush, i == find.Current ? Pen : null, new Rect(rect.X, rect.Y, Math.Max(2, rect.Width), rect.Height), 2, 2);
                }
            }
        }

        static (int From, int To) InSight(TextView textView, VisualLine line)
        {
            int first = line.FirstDocumentLine.Offset, last = line.LastDocumentLine.EndOffset;
            if (last - first <= LongLine) return (first, last);
            double top = Math.Max(textView.VerticalOffset, line.VisualTop), bottom = Math.Min(textView.VerticalOffset + textView.Bounds.Height, line.VisualTop + line.Height) - 1;
            int At(double x, double y, int otherwise) => textView.GetPositionFloor(new Point(x, y)) is { } p ? Math.Clamp(textView.Document.GetOffset(p.Location), first, last) : otherwise;
            return (At(textView.HorizontalOffset, top, first), At(textView.HorizontalOffset + textView.Bounds.Width, bottom, last));
        }
    }

    // ---------- colours ----------

    string applied = "";
    EditorTabViewModel? colouredModel;
    GuardedColorizer? colorizer;
    /// <summary>The definition that colours the text now.</summary>
    internal AvaloniaEdit.Highlighting.IHighlightingDefinition? Definition { get; private set; }

    public void FocusText() { if (!KeyboardFocus.IsElsewhere(this)) editor.TextArea.Focus(); }

    /// <summary>In place of <see cref="TextEditor.SyntaxHighlighting"/>, which has no limits.</summary>
    void Colour(AvaloniaEdit.Highlighting.IHighlightingDefinition? definition)
    {
        var transformers = editor.TextArea.TextView.LineTransformers;
        if (colorizer != null) transformers.Remove(colorizer);
        colorizer = null;
        Definition = definition;
        if (definition == null || model is not { } shown) return;
        colorizer = new GuardedColorizer(definition, shown.StopColouring);
        transformers.Insert(0, colorizer);
    }

    IBrush? numberStrong, numberLine, numberCurrent;
    void ColourNumbers() { if (gutter != null && numberStrong != null) gutter.Colour(editor.LineNumbersForeground, numberStrong, numberLine!, numberCurrent!); }

    void ApplyColours()
    {
        // Also without colours; drawn again at once, since nothing below may change then.
        bool byIndentation = model?.Language?.Id is "Python" or "YAML";
        if (guides.ByIndentation != byIndentation) { guides.ByIndentation = byIndentation; editor.TextArea.TextView.InvalidateVisual(); }
        bool dark = ActualThemeVariant != ThemeVariant.Light;
        string scheme = Appearance.Current.TerminalScheme, key = scheme == TerminalSchemes.Auto ? "auto-" + (dark ? "dark" : "light") : scheme;
        string state = key + "|" + (model?.ColouredLanguage.Id ?? "");
        if (state == applied && ReferenceEquals(model, colouredModel)) return; // typing in the settings changes the preferences on every key
        applied = state;
        colouredModel = model;
        var palette = TerminalSchemes.PaletteFor(scheme, dark);
        Color background = Color.Parse(palette.Background!), foreground = Color.Parse(palette.Foreground!);
        editor.Background = new SolidColorBrush(background);
        editor.Foreground = new SolidColorBrush(foreground);
        // Between the scheme's background and its text: numbers one can read, the caret's more than the others.
        IBrush Ink(double share, double least = 1) => new SolidColorBrush(EditorSyntax.Readable(EditorSyntax.Between(background, foreground, share), foreground, background, least));
        editor.LineNumbersForeground = Ink(0.5, EditorSyntax.LeastContrast + 0.5);
        (numberStrong, numberLine, numberCurrent) = (Ink(1, 7.5), Ink(0.22), new SolidColorBrush(foreground, 0.06));
        ColourNumbers();
        guides.Soft = Ink(0.17);
        guides.Strong = Ink(0.5);
        var beside = EditorSyntax.Readable(Color.Parse(palette.Cyan!), foreground, background, 3);
        brackets.Brush = new SolidColorBrush(beside, 0.22);
        brackets.Pen = new Pen(new SolidColorBrush(beside, 0.8), 1);
        columns.Caret = new SolidColorBrush(Color.Parse(palette.Cursor ?? palette.Foreground!));
        editor.TextArea.Caret.CaretBrush = new SolidColorBrush(Color.Parse(palette.Cursor ?? palette.Foreground!));
        editor.TextArea.SelectionBrush = new SolidColorBrush(TerminalSchemes.SelectionOverlay(palette));
        editor.TextArea.SelectionForeground = null;
        editor.TextArea.SelectionBorder = null;
        editor.TextArea.TextView.CurrentLineBackground = new SolidColorBrush(foreground, 0.06);
        editor.TextArea.TextView.CurrentLineBorder = new Pen(Brushes.Transparent, 0);
        found.Brush = new SolidColorBrush(Color.Parse(palette.Yellow!), 0.32);
        found.Pen = new Pen(new SolidColorBrush(EditorSyntax.Readable(Color.Parse(palette.Yellow!), foreground, background, 3)), 1.5);
        Colour(model == null ? null : EditorSyntax.Definition(model.ColouredLanguage, palette, key));
    }
}
