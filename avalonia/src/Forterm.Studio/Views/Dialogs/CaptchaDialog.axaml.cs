using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Markup.Xaml;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Forterm.Studio.Mvvm;
using Forterm.Studio.Services;
using Forterm.Studio.Services.Bastion;

namespace Forterm.Studio.Views.Dialogs;

/// <summary>The captcha of a bastion's login page, typed by the user. One picture at a time: while another is fetched
/// nothing can be confirmed, because the one before no longer counts.</summary>
public sealed class CaptchaDialogModel : ObservableObject, IDisposable
{
    readonly Func<CancellationToken, Task<byte[]>> another;
    readonly CancellationTokenSource lifetime = new();
    Bitmap? picture;
    string typed = "", notice;
    bool refreshing, closed;
    int disposed;

    public CaptchaDialogModel(CaptchaQuestion question)
    {
        Context = question.Context;
        another = question.Another;
        notice = question.Notice ?? "";
        Show(question.Picture);
    }

    public string Context { get; }
    public Bitmap? Picture { get => picture; private set { if (Set(ref picture, value)) Raise(nameof(CanConfirm)); } }
    public string Typed { get => typed; set { if (Set(ref typed, value ?? "")) Raise(nameof(CanConfirm)); } }
    public string Notice { get => notice; private set { if (Set(ref notice, value)) Raise(nameof(HasNotice)); } }
    public bool HasNotice => notice.Length > 0;
    public bool IsRefreshing { get => refreshing; private set { if (Set(ref refreshing, value)) { Raise(nameof(CanConfirm)); Raise(nameof(CanRefresh)); } } }
    public bool CanRefresh => !refreshing && !closed;
    public bool CanConfirm => !refreshing && !closed && picture != null && typed.Trim().Length > 0;
    /// <summary>The picture being fetched, if any: the login goes on only after it has ended.</summary>
    internal Task Pending { get; private set; } = Task.CompletedTask;

    public Task RefreshAsync() => CanRefresh ? Pending = FetchAsync() : Pending;

    async Task FetchAsync()
    {
        IsRefreshing = true;
        Typed = "";
        Notice = "";
        Clear();
        try
        {
            byte[] next = await another(lifetime.Token);
            if (!closed) Show(next);
        }
        catch (Exception e) when (closed || e is OperationCanceledException) { if (!closed) Notice = "没有换成，请再试一次"; }
        catch (FortPortalException e) { Notice = "没有换成：" + e.Message; }
        catch (Exception) { Notice = "没有换成，请再试一次"; }
        finally { IsRefreshing = false; }
    }

    void Show(byte[] bytes)
    {
        Clear();
        Picture = CaptchaPicture.Decode(bytes);
        if (Picture == null) Notice = "这张图片显示不出来，请换一张";
    }

    void Clear()
    {
        var old = picture;
        Picture = null;
        old?.Dispose();
    }

    /// <summary>The dialog is gone: a picture still being fetched is given up, and nothing typed stays.</summary>
    internal void Close()
    {
        if (closed) return;
        closed = true;
        lifetime.Cancel();
        Clear();
        Typed = "";
    }

    public void Dispose()
    {
        Close();
        if (Interlocked.Exchange(ref disposed, 1) == 0) lifetime.Dispose();
    }
}

/// <summary>Shows a captcha with "换一张"; Enter confirms, Escape cancels.</summary>
public sealed partial class CaptchaDialog : Window
{
    string? result;

    public CaptchaDialog()
    {
        AvaloniaXamlLoader.Load(this);
        this.FindControl<Button>("OkButton")!.Click += (_, _) => Finish(true);
        this.FindControl<Button>("CancelButton")!.Click += (_, _) => Finish(false);
        this.FindControl<Button>("CloseButton")!.Click += (_, _) => Finish(false);
        this.FindControl<Button>("AnotherButton")!.Click += async (_, _) =>
        {
            if (DataContext is not CaptchaDialogModel model) return;
            await model.RefreshAsync();
            FocusField();
        };
        this.FindControl<Grid>("Header")!.PointerPressed += (_, e) => { if (e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) BeginMoveDrag(e); };
        KeyDown += (_, e) => { if (e.Key == Key.Escape) Finish(false); };
        Opened += (_, _) => Dispatcher.UIThread.Post(FocusField);
        // Opened while the user was in another window: the field has the keyboard once they come to this one.
        Activated += (_, _) => Dispatcher.UIThread.Post(() => { if (KeyboardFocus.IsFree(this)) FocusField(); });
        Closed += (_, _) => (DataContext as CaptchaDialogModel)?.Close();
    }

    void FocusField()
    {
        if (IsVisible && this.FindControl<TextBox>("Typed") is { } field) KeyboardFocus.FocusText(field);
    }

    void Finish(bool ok)
    {
        if (ok)
        {
            if (DataContext is not CaptchaDialogModel { CanConfirm: true } model) return;
            result = model.Typed.Trim();
        }
        Close();
    }

    public static async Task<string?> AskAsync(Window? owner, CaptchaQuestion question, CancellationToken ct)
    {
        var model = new CaptchaDialogModel(question);
        var dialog = new CaptchaDialog { DataContext = model };
        try { await DialogHost.ShowAsync(dialog, owner, ct); }
        finally
        {
            model.Close();
            await model.Pending;
            model.Dispose();
        }
        return dialog.result;
    }
}
