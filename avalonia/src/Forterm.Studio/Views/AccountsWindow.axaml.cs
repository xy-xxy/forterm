using Avalonia.Controls;
using Avalonia.Markup.Xaml;
using Forterm.Studio.ViewModels;

namespace Forterm.Studio.Views;

public sealed partial class AccountsWindow : Window
{
    AccountsViewModel? bound;

    public AccountsWindow()
    {
        AvaloniaXamlLoader.Load(this);
        DataContextChanged += (_, _) => Bind(DataContext as AccountsViewModel);
        Bind(DataContext as AccountsViewModel);
    }

    void Bind(AccountsViewModel? next)
    {
        if (ReferenceEquals(bound, next)) return;
        if (bound != null) bound.CloseRequested -= Close;
        bound = next;
        if (bound != null) bound.CloseRequested += Close;
    }

    protected override void OnClosed(EventArgs e)
    {
        Bind(null);
        base.OnClosed(e);
    }
}
