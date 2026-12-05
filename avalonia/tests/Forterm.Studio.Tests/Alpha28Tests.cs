using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Forterm.Studio.Library;
using Forterm.Studio.ViewModels;
using Forterm.Studio.Views;
using Xunit;

namespace Forterm.Studio.Tests;

/// <summary>Studio 0.4.0-alpha.28: the bastion's kind is chosen when an account is added (user 2026-12-02: "添加堡垒机账号的
/// 时候让用户选择堡垒机类型"). Which portal version is spoken still follows from the tenant, so the kind is shown from it
/// and saved as it: nothing new on disk.</summary>
public sealed class Alpha28Tests
{
    static async Task Pump(Func<bool> until, int seconds = 5)
    {
        var end = DateTime.UtcNow + TimeSpan.FromSeconds(seconds);
        while (DateTime.UtcNow < end && !until()) { Dispatcher.UIThread.RunJobs(); await Task.Delay(10); }
        Dispatcher.UIThread.RunJobs();
    }

    static AccountsViewModel Accounts(StudioHarness h, AccountStore store) => new(store, h.Credentials, h.Interaction, startTimer: false);

    static void Fill(AccountsViewModel accounts)
    {
        accounts.EditName = "合成堡垒机";
        accounts.EditUrl = "https://bastion.example";
        accounts.EditUser = "synthetic-user";
    }

    /// <summary>A new account has no kind until the user chooses one, and is not saved without; the kind with a tenant
    /// asks for the tenant, and it is kept.</summary>
    [AvaloniaFact]
    public async Task ANewAccountIsSavedOnlyWithItsKind()
    {
        using var h = new StudioHarness();
        var store = new AccountStore(h.Data);
        using var accounts = Accounts(h, store);
        accounts.AddCommand.Execute(null);
        Assert.Null(accounts.EditKind);
        Assert.False(accounts.EditNeedsTenant);
        Assert.Contains("看堡垒机网页的登录页", accounts.EditKindHint);
        Assert.Equal([BastionKind.WithTenant, BastionKind.WithoutTenant, BastionKind.Yab], accounts.KindChoices);
        Fill(accounts);
        accounts.SaveCommand.Execute(null);
        await Pump(() => accounts.HasError);
        Assert.Equal("请选择堡垒机类型", accounts.Error);
        Assert.Empty(store.Accounts);

        accounts.EditKind = BastionKind.WithTenant;
        Assert.True(accounts.EditNeedsTenant);
        Assert.Equal(BastionKind.WithTenant.Hint, accounts.EditKindHint);
        accounts.SaveCommand.Execute(null);
        await Pump(() => accounts.Error != "请选择堡垒机类型");
        Assert.Equal("请填写租户名称（堡垒机登录页上的“租户名称”）", accounts.Error);
        Assert.Empty(store.Accounts);

        accounts.EditTenant = "  synthetic-tenant ";
        accounts.SaveCommand.Execute(null);
        await Pump(() => !accounts.IsEditing);
        Assert.Equal("synthetic-tenant", Assert.Single(store.Accounts).TenantName);
        Assert.Equal(BastionKind.WithTenant.Label, accounts.SelectedKind);
    }

    /// <summary>The kind without a tenant saves none, also when one was typed before switching; editing shows the kind an
    /// account has, and switching an account's kind keeps its kept logins.</summary>
    [AvaloniaFact]
    public async Task EditingShowsAndChangesTheKind()
    {
        using var h = new StudioHarness();
        var store = new AccountStore(h.Data);
        using var accounts = Accounts(h, store);
        accounts.AddCommand.Execute(null);
        Fill(accounts);
        accounts.EditKind = BastionKind.WithTenant;
        accounts.EditTenant = "typed-before";
        accounts.EditKind = BastionKind.WithoutTenant;
        Assert.False(accounts.EditNeedsTenant);
        accounts.SaveCommand.Execute(null);
        await Pump(() => !accounts.IsEditing);
        var saved = Assert.Single(store.Accounts);
        Assert.Equal("", saved.TenantName);
        Assert.Equal(BastionKind.WithoutTenant.Label, accounts.SelectedKind);

        accounts.EditCommand.Execute(null);
        Assert.Same(BastionKind.WithoutTenant, accounts.EditKind);
        accounts.CancelEditCommand.Execute(null);

        // An account kept with a tenant (as every older one is read): its kind is the one with a tenant.
        var login = new BastionLogin { Name = "合成", User = "root" };
        store.Upsert(saved with { TenantName = "synthetic-tenant", Logins = [login] });
        await Pump(() => accounts.Selected?.TenantName == "synthetic-tenant");
        Assert.Equal(BastionKind.WithTenant.Label, accounts.SelectedKind);
        accounts.EditCommand.Execute(null);
        Assert.Same(BastionKind.WithTenant, accounts.EditKind);
        Assert.Equal("synthetic-tenant", accounts.EditTenant);
        accounts.EditKind = BastionKind.WithoutTenant;
        accounts.SaveCommand.Execute(null);
        await Pump(() => !accounts.IsEditing);
        var changed = Assert.Single(store.Accounts);
        Assert.Equal("", changed.TenantName);
        Assert.Equal([login], changed.Logins);
    }

    /// <summary>Drawn: the form asks for the kind first (nothing chosen, its placeholder, both kinds in the list), and the
    /// tenant field is there only for the kind that has one.</summary>
    [AvaloniaFact]
    public async Task TheFormAsksForTheKind()
    {
        using var h = new StudioHarness();
        using var accounts = Accounts(h, new AccountStore(h.Data));
        accounts.AddCommand.Execute(null);
        var window = new AccountsWindow { DataContext = accounts, Width = 860, Height = 620 };
        window.Show();
        void Settle() { for (int i = 0; i < 3; i++) { window.UpdateLayout(); Dispatcher.UIThread.RunJobs(); } }
        T Named<T>(string name) where T : Control => window.GetVisualDescendants().OfType<T>().Single(c => AutomationProperties.GetName(c) == name);
        try
        {
            Settle();
            var kind = Named<ComboBox>("堡垒机类型");
            var tenant = Named<TextBox>("租户");
            Assert.True(kind.IsEffectivelyVisible);
            Assert.Null(kind.SelectedItem);
            Assert.Equal("请选择堡垒机类型", kind.PlaceholderText);
            Assert.Equal(3, kind.ItemCount);
            Assert.False(tenant.IsEffectivelyVisible);
            // The kind comes before the address.
            double Top(Control c) => Avalonia.VisualExtensions.TranslatePoint(c, new Avalonia.Point(0, 0), window)!.Value.Y;
            Assert.True(Top(kind) < Top(Named<TextBox>("门户地址")));
            window.CaptureRenderedFrame()!.Save(Path.Combine(Paths.Evidence, "account-kind-none.png"));

            kind.SelectedItem = BastionKind.WithTenant;
            Settle();
            Assert.Same(BastionKind.WithTenant, accounts.EditKind);
            Assert.True(tenant.IsEffectivelyVisible);
            Assert.Contains(window.GetVisualDescendants().OfType<TextBlock>(), t => t.Text == BastionKind.WithTenant.Hint && t.IsEffectivelyVisible);
            window.CaptureRenderedFrame()!.Save(Path.Combine(Paths.Evidence, "account-kind-tenant.png"));

            kind.SelectedItem = BastionKind.WithoutTenant;
            Settle();
            Assert.False(tenant.IsEffectivelyVisible);
            await Task.CompletedTask;
        }
        finally { window.Close(); }
    }

    /// <summary>The "堡垒机" tab names the kind of the account chosen, before it logs in; the tenant row only for the kind
    /// that has one. Nothing is sent: no one logs in.</summary>
    [AvaloniaFact]
    public void TheTabNamesTheKindBeforeLogin()
    {
        using var h = new StudioHarness();
        var window = new MainWindow { Width = 1280, Height = 760, DataContext = h.Model };
        window.Show();
        void Settle() { for (int i = 0; i < 3; i++) { window.UpdateLayout(); Dispatcher.UIThread.RunJobs(); } }
        TextBlock Kind() => window.GetVisualDescendants().OfType<TextBlock>().Single(t => AutomationProperties.GetName(t) == "堡垒机类型（登录前）");
        bool TenantShown() => window.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text == "租户" && t.IsEffectivelyVisible);
        try
        {
            h.Model.Home.ShowBastions();
            var account = new BastionAccount { Name = "合成堡垒机", PortalUrl = "https://bastion.example", Username = "synthetic-user" };
            h.Model.Accounts.Upsert(account);
            Settle();
            Assert.Equal(BastionKind.WithoutTenant.Label, Kind().Text);
            Assert.True(Kind().IsEffectivelyVisible);
            Assert.False(TenantShown());

            h.Model.Accounts.Upsert(account with { TenantName = "synthetic-tenant" });
            Settle();
            Assert.Equal(BastionKind.WithTenant.Label, Kind().Text);
            Assert.True(TenantShown());
            Assert.True(h.Model.Bastions.Selected!.NeedsTenant);
            window.CaptureRenderedFrame()!.Save(Path.Combine(Paths.Evidence, "bastion-tab-kind.png"));
        }
        finally { window.Close(); }
    }
}
