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

    /// <summary>A new account has no kind until the user chooses one, and is not saved without; Sangfor defaults to no
    /// tenant and can be saved directly, while checking "租户" asks for a non-empty tenant and trims it.</summary>
    [AvaloniaFact]
    public async Task ANewAccountIsSavedOnlyWithItsKind()
    {
        using var h = new StudioHarness();
        var store = new AccountStore(h.Data);
        using var accounts = Accounts(h, store);
        accounts.AddCommand.Execute(null);
        Assert.Null(accounts.EditKind);
        Assert.False(accounts.EditSupportsTenant);
        Assert.False(accounts.EditUseTenant);
        Assert.False(accounts.EditNeedsTenant);
        Assert.Equal("选择堡垒机厂商", accounts.EditKindHint);
        Assert.Equal("能打开 SSH、SFTP，Windows 机器的远程桌面和其他机器的 VNC。", BastionKind.Sangfor.Hint);
        Assert.Equal("能打开 SSH 和 SFTP。", BastionKind.Sangfor.TenantHint);
        Assert.Equal([BastionKind.Sangfor, BastionKind.Yab, BastionKind.Huawei], accounts.KindChoices);
        Fill(accounts);
        accounts.SaveCommand.Execute(null);
        await Pump(() => accounts.HasError);
        Assert.Equal("请选择堡垒机类型", accounts.Error);
        Assert.Empty(store.Accounts);

        accounts.EditKind = BastionKind.Sangfor;
        Assert.True(accounts.EditSupportsTenant);
        Assert.False(accounts.EditUseTenant);
        Assert.False(accounts.EditNeedsTenant);
        Assert.Equal(BastionKind.Sangfor.Hint, accounts.EditKindHint);

        accounts.EditUseTenant = true;
        Assert.True(accounts.EditNeedsTenant);
        Assert.Equal(BastionKind.Sangfor.TenantHint, accounts.EditKindHint);
        accounts.SaveCommand.Execute(null);
        await Pump(() => accounts.Error != "请选择堡垒机类型");
        Assert.Equal("请填写租户名称（堡垒机登录页上的“租户名称”）", accounts.Error);
        Assert.Empty(store.Accounts);

        accounts.EditKind = null;
        accounts.SaveCommand.Execute(null);
        await Pump(() => accounts.Error == "请选择堡垒机类型");
        accounts.EditKind = BastionKind.Sangfor;
        accounts.EditUseTenant = true;
        accounts.EditTenant = "   ";
        accounts.SaveCommand.Execute(null);
        await Pump(() => accounts.Error == "请填写租户名称（堡垒机登录页上的“租户名称”）");
        Assert.Equal("请填写租户名称（堡垒机登录页上的“租户名称”）", accounts.Error);
        Assert.Empty(store.Accounts);

        accounts.EditTenant = "  synthetic-tenant ";
        accounts.SaveCommand.Execute(null);
        await Pump(() => !accounts.IsEditing);
        var withTenant = Assert.Single(store.Accounts);
        Assert.Equal(Services.Bastion.BastionVendor.Fort, withTenant.Vendor);
        Assert.Equal("synthetic-tenant", withTenant.TenantName);
        Assert.Equal(BastionKind.Sangfor.Label, accounts.SelectedKind);

        // Choosing Sangfor without checking "租户" saves a tenantless account directly.
        accounts.AddCommand.Execute(null);
        accounts.EditName = "无租户深信服";
        accounts.EditUrl = "https://bastion2.example";
        accounts.EditUser = "synthetic-user";
        accounts.EditKind = BastionKind.Sangfor;
        Assert.True(accounts.EditSupportsTenant);
        Assert.False(accounts.EditUseTenant);
        Assert.False(accounts.EditNeedsTenant);
        accounts.SaveCommand.Execute(null);
        await Pump(() => !accounts.IsEditing);
        Assert.Equal(2, store.Accounts.Count);
        var withoutTenant = store.Accounts.Single(a => a.Name == "无租户深信服");
        Assert.Equal(Services.Bastion.BastionVendor.Fort, withoutTenant.Vendor);
        Assert.Equal("", withoutTenant.TenantName);
        Assert.Equal(BastionKind.Sangfor.Label, accounts.SelectedKind);
    }

    /// <summary>Unchecking "租户" or switching to a vendor without tenants drops any typed tenant; editing old accounts
    /// (tenantless Sangfor, tenant Sangfor, and Yab) restores EditKind and EditUseTenant while keeping logins, choices
    /// and certificate pins per existing rules.</summary>
    [AvaloniaFact]
    public async Task EditingShowsAndChangesTheKind()
    {
        using var h = new StudioHarness();
        var store = new AccountStore(h.Data);
        using var accounts = Accounts(h, store);
        accounts.AddCommand.Execute(null);
        Fill(accounts);
        accounts.EditKind = BastionKind.Sangfor;
        accounts.EditUseTenant = true;
        accounts.EditTenant = "typed-before";
        accounts.EditUseTenant = false;
        Assert.True(accounts.EditSupportsTenant);
        Assert.False(accounts.EditUseTenant);
        Assert.False(accounts.EditNeedsTenant);
        Assert.Equal(BastionKind.Sangfor.Hint, accounts.EditKindHint);
        accounts.SaveCommand.Execute(null);
        await Pump(() => !accounts.IsEditing);
        var saved = Assert.Single(store.Accounts);
        Assert.Equal("", saved.TenantName);
        Assert.Equal(BastionKind.Sangfor.Label, accounts.SelectedKind);

        accounts.EditCommand.Execute(null);
        Assert.Same(BastionKind.Sangfor, accounts.EditKind);
        Assert.True(accounts.EditSupportsTenant);
        Assert.False(accounts.EditUseTenant);
        Assert.False(accounts.EditNeedsTenant);
        accounts.EditUseTenant = true;
        accounts.EditTenant = "typed-before-yab";
        accounts.EditKind = BastionKind.Yab;
        Assert.False(accounts.EditSupportsTenant);
        Assert.False(accounts.EditUseTenant);
        Assert.False(accounts.EditNeedsTenant);
        Assert.Equal(BastionKind.Yab.Hint, accounts.EditKindHint);
        accounts.SaveCommand.Execute(null);
        await Pump(() => !accounts.IsEditing);
        var yabSaved = Assert.Single(store.Accounts);
        Assert.Equal(Services.Bastion.BastionVendor.Yab, yabSaved.Vendor);
        Assert.Equal("", yabSaved.TenantName);
        Assert.Equal(BastionKind.Yab.Label, accounts.SelectedKind);

        accounts.EditCommand.Execute(null);
        Assert.Same(BastionKind.Yab, accounts.EditKind);
        Assert.False(accounts.EditSupportsTenant);
        Assert.False(accounts.EditUseTenant);
        Assert.False(accounts.EditNeedsTenant);
        accounts.CancelEditCommand.Execute(null);

        // An account kept with a tenant (as every older one is read): Sangfor with "租户" checked.
        string pin = new('a', 64);
        var login = new BastionLogin { Name = "合成", User = "root" };
        store.Upsert(saved with
        {
            Vendor = Services.Bastion.BastionVendor.Fort,
            TenantName = "synthetic-tenant",
            CertificatePin = pin,
            Logins = [login],
            Choices = new Dictionary<string, string> { ["res-1"] = "account:root" },
        });
        await Pump(() => accounts.Selected?.TenantName == "synthetic-tenant");
        Assert.Equal(BastionKind.Sangfor.Label, accounts.SelectedKind);
        accounts.EditCommand.Execute(null);
        Assert.Same(BastionKind.Sangfor, accounts.EditKind);
        Assert.True(accounts.EditSupportsTenant);
        Assert.True(accounts.EditUseTenant);
        Assert.True(accounts.EditNeedsTenant);
        Assert.Equal("synthetic-tenant", accounts.EditTenant);
        accounts.EditUseTenant = false;
        accounts.SaveCommand.Execute(null);
        await Pump(() => !accounts.IsEditing);
        var changed = Assert.Single(store.Accounts);
        Assert.Equal(Services.Bastion.BastionVendor.Fort, changed.Vendor);
        Assert.Equal("", changed.TenantName);
        Assert.Equal([login], changed.Logins);
        Assert.Equal("account:root", changed.Choices["res-1"]);
        Assert.Equal(pin, changed.CertificatePin);
    }

    /// <summary>Drawn: the form asks for the vendor first (nothing chosen, its placeholder, all three vendors in the list),
    /// shows the "租户" checkbox beside it only for Sangfor (unchecked by default), and reveals the tenant input only when checked.</summary>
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
            var useTenant = Named<CheckBox>("租户复选框");
            var tenant = Named<TextBox>("租户");
            Assert.True(kind.IsEffectivelyVisible);
            Assert.Null(kind.SelectedItem);
            Assert.Equal("请选择堡垒机类型", kind.PlaceholderText);
            Assert.Equal(3, kind.ItemCount);
            Assert.False(useTenant.IsEffectivelyVisible);
            Assert.False(tenant.IsEffectivelyVisible);
            // The kind comes before the address.
            double Top(Control c) => Avalonia.VisualExtensions.TranslatePoint(c, new Avalonia.Point(0, 0), window)!.Value.Y;
            double Left(Control c) => Avalonia.VisualExtensions.TranslatePoint(c, new Avalonia.Point(0, 0), window)!.Value.X;
            Assert.True(Top(kind) < Top(Named<TextBox>("门户地址")));
            Assert.Contains(window.GetVisualDescendants().OfType<TextBlock>(), t => t.Text == "选择堡垒机厂商" && t.IsEffectivelyVisible);
            window.CaptureRenderedFrame()!.Save(Path.Combine(Paths.Evidence, "account-kind-none.png"));

            kind.SelectedItem = BastionKind.Sangfor;
            Settle();
            Assert.Same(BastionKind.Sangfor, accounts.EditKind);
            Assert.True(useTenant.IsEffectivelyVisible);
            Assert.Equal("租户", useTenant.Content);
            Assert.Equal(false, useTenant.IsChecked);
            Assert.False(tenant.IsEffectivelyVisible);
            Assert.True(Left(useTenant) > Left(kind));
            Assert.Contains(window.GetVisualDescendants().OfType<TextBlock>(), t => t.Text == BastionKind.Sangfor.Hint && t.IsEffectivelyVisible);
            window.CaptureRenderedFrame()!.Save(Path.Combine(Paths.Evidence, "account-kind-sangfor.png"));

            useTenant.IsChecked = true;
            Settle();
            Assert.True(accounts.EditUseTenant);
            Assert.True(accounts.EditNeedsTenant);
            Assert.True(tenant.IsEffectivelyVisible);
            Assert.Contains(window.GetVisualDescendants().OfType<TextBlock>(), t => t.Text == BastionKind.Sangfor.TenantHint && t.IsEffectivelyVisible);
            window.CaptureRenderedFrame()!.Save(Path.Combine(Paths.Evidence, "account-kind-tenant.png"));

            useTenant.IsChecked = false;
            Settle();
            Assert.False(tenant.IsEffectivelyVisible);
            Assert.Contains(window.GetVisualDescendants().OfType<TextBlock>(), t => t.Text == BastionKind.Sangfor.Hint && t.IsEffectivelyVisible);

            useTenant.IsChecked = true;
            Settle();
            Assert.True(tenant.IsEffectivelyVisible);

            kind.SelectedItem = BastionKind.Yab;
            Settle();
            Assert.Same(BastionKind.Yab, accounts.EditKind);
            Assert.False(accounts.EditUseTenant);
            Assert.False(useTenant.IsEffectivelyVisible);
            Assert.False(tenant.IsEffectivelyVisible);
            Assert.Contains(window.GetVisualDescendants().OfType<TextBlock>(), t => t.Text == BastionKind.Yab.Hint && t.IsEffectivelyVisible);
            window.CaptureRenderedFrame()!.Save(Path.Combine(Paths.Evidence, "account-kind-yab.png"));

            kind.SelectedItem = BastionKind.Huawei;
            Settle();
            Assert.Same(BastionKind.Huawei, accounts.EditKind);
            Assert.False(accounts.EditUseTenant);
            Assert.False(useTenant.IsEffectivelyVisible);
            Assert.False(tenant.IsEffectivelyVisible);
            Assert.Contains(window.GetVisualDescendants().OfType<TextBlock>(), t => t.Text == BastionKind.Huawei.Hint && t.IsEffectivelyVisible);
            await Task.CompletedTask;
        }
        finally { window.Close(); }
    }

    /// <summary>Drawn: the details card shows the vendor label and hides or shows the tenant row per EffectiveTenant;
    /// clicking Edit on existing accounts (Sangfor with tenant, Sangfor without tenant, and Yab) populates the real
    /// ComboBox, "租户" CheckBox and "租户" TextBox controls accurately.</summary>
    [AvaloniaFact]
    public void DetailsCardAndEditingExistingAccountsRenderCorrectly()
    {
        using var h = new StudioHarness();
        var store = new AccountStore(h.Data);
        var withTenant = new BastionAccount { Name = "1-深信服有租户", Vendor = Services.Bastion.BastionVendor.Fort, TenantName = "synthetic-tenant", PortalUrl = "https://bastion1.example", Username = "user1" };
        var withoutTenant = new BastionAccount { Name = "2-深信服无租户", Vendor = Services.Bastion.BastionVendor.Fort, TenantName = "", PortalUrl = "https://bastion2.example", Username = "user2" };
        var yab = new BastionAccount { Name = "3-云安宝", Vendor = Services.Bastion.BastionVendor.Yab, TenantName = "", PortalUrl = "https://bastion3.example", Username = "user3" };
        store.Upsert(withTenant);
        store.Upsert(withoutTenant);
        store.Upsert(yab);

        using var accounts = Accounts(h, store);
        var window = new AccountsWindow { DataContext = accounts, Width = 860, Height = 620 };
        window.Show();
        void Settle() { for (int i = 0; i < 3; i++) { window.UpdateLayout(); Dispatcher.UIThread.RunJobs(); } }
        T Named<T>(string name) where T : Control => window.GetVisualDescendants().OfType<T>().Single(c => AutomationProperties.GetName(c) == name);
        bool DetailTextShown(string text) => window.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text == text && t.IsEffectivelyVisible);
        try
        {
            // 1. Sangfor with tenant: details show vendor + tenant row; Edit checks "租户" and shows filled TextBox.
            accounts.Selected = accounts.Accounts.Single(a => a.Id == withTenant.Id);
            Settle();
            Assert.True(accounts.ShowDetails);
            var detailKind = Named<TextBlock>("堡垒机类型（账户）");
            Assert.True(detailKind.IsEffectivelyVisible);
            Assert.Equal(BastionKind.Sangfor.Label, detailKind.Text);
            Assert.True(DetailTextShown("租户"));
            Assert.True(DetailTextShown("synthetic-tenant"));

            accounts.EditCommand.Execute(null);
            Settle();
            var kindCombo = Named<ComboBox>("堡垒机类型");
            var useTenantCheck = Named<CheckBox>("租户复选框");
            var tenantBox = Named<TextBox>("租户");
            Assert.Same(BastionKind.Sangfor, kindCombo.SelectedItem);
            Assert.True(useTenantCheck.IsEffectivelyVisible);
            Assert.Equal(true, useTenantCheck.IsChecked);
            Assert.True(tenantBox.IsEffectivelyVisible);
            Assert.Equal("synthetic-tenant", tenantBox.Text);
            accounts.CancelEditCommand.Execute(null);
            Settle();

            // 2. Sangfor without tenant: details show vendor and hide tenant row; Edit shows unchecked "租户" and hides TextBox.
            accounts.Selected = accounts.Accounts.Single(a => a.Id == withoutTenant.Id);
            Settle();
            Assert.True(accounts.ShowDetails);
            Assert.True(detailKind.IsEffectivelyVisible);
            Assert.Equal(BastionKind.Sangfor.Label, detailKind.Text);
            Assert.False(DetailTextShown("租户"));
            Assert.False(DetailTextShown("synthetic-tenant"));

            accounts.EditCommand.Execute(null);
            Settle();
            Assert.Same(BastionKind.Sangfor, kindCombo.SelectedItem);
            Assert.True(useTenantCheck.IsEffectivelyVisible);
            Assert.Equal(false, useTenantCheck.IsChecked);
            Assert.False(tenantBox.IsEffectivelyVisible);
            Assert.Equal("", tenantBox.Text);
            accounts.CancelEditCommand.Execute(null);
            Settle();

            // 3. Yab: details show vendor and hide tenant row; Edit hides both "租户" CheckBox and "租户" TextBox.
            accounts.Selected = accounts.Accounts.Single(a => a.Id == yab.Id);
            Settle();
            Assert.True(accounts.ShowDetails);
            Assert.True(detailKind.IsEffectivelyVisible);
            Assert.Equal(BastionKind.Yab.Label, detailKind.Text);
            Assert.False(DetailTextShown("租户"));

            accounts.EditCommand.Execute(null);
            Settle();
            Assert.Same(BastionKind.Yab, kindCombo.SelectedItem);
            Assert.False(useTenantCheck.IsEffectivelyVisible);
            Assert.Equal(false, useTenantCheck.IsChecked);
            Assert.False(tenantBox.IsEffectivelyVisible);
            Assert.Equal("", tenantBox.Text);
            accounts.CancelEditCommand.Execute(null);
        }
        finally { window.Close(); }
    }

    /// <summary>The "堡垒机" tab names the vendor of the account chosen, before it logs in; the tenant row only when a
    /// tenant is configured on a vendor that supports it. Nothing is sent: no one logs in.</summary>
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
            Assert.Equal(BastionKind.Sangfor.Label, Kind().Text);
            Assert.True(Kind().IsEffectivelyVisible);
            Assert.False(TenantShown());
            Assert.False(h.Model.Bastions.Selected!.NeedsTenant);

            h.Model.Accounts.Upsert(account with { Vendor = Services.Bastion.BastionVendor.Yab });
            Settle();
            Assert.Equal(BastionKind.Yab.Label, Kind().Text);
            Assert.True(Kind().IsEffectivelyVisible);
            Assert.False(TenantShown());
            Assert.False(h.Model.Bastions.Selected!.NeedsTenant);

            h.Model.Accounts.Upsert(account with { Vendor = Services.Bastion.BastionVendor.Fort, TenantName = "synthetic-tenant" });
            Settle();
            Assert.Equal(BastionKind.Sangfor.Label, Kind().Text);
            Assert.True(TenantShown());
            Assert.True(h.Model.Bastions.Selected!.NeedsTenant);
            window.CaptureRenderedFrame()!.Save(Path.Combine(Paths.Evidence, "bastion-tab-kind.png"));
        }
        finally { window.Close(); }
    }

    /// <summary>Cancelling closes AccountsWindow directly when there are no saved accounts or when opened via StartAdd
    /// (including Bastions.AddCommand), while cancelling Edit or in-window Add in normal management mode returns to details.</summary>
    [AvaloniaFact]
    public async Task CancelClosesWindowWhenEmptyOrStartedFromAddAndReturnsToDetailsOtherwise()
    {
        using var h = new StudioHarness();
        static void Settle(Window w) { for (int i = 0; i < 3; i++) { w.UpdateLayout(); Dispatcher.UIThread.RunJobs(); } }

        // 1. Empty store (Accounts.Count == 0): opening AccountsWindow, clicking "+ 添加" then "取消" closes the window.
        using (var emptyVm = Accounts(h, h.Model.Accounts))
        {
            var w1 = new AccountsWindow { DataContext = emptyVm, Width = 860, Height = 620 };
            bool w1Closed = false;
            w1.Closed += (_, _) => w1Closed = true;
            w1.Show();
            try
            {
                Settle(w1);
                Assert.True(w1.IsVisible);
                Assert.True(emptyVm.IsEmpty);

                emptyVm.AddCommand.Execute(null);
                Settle(w1);
                Assert.True(emptyVm.IsEditing);

                emptyVm.CancelEditCommand.Execute(null);
                Dispatcher.UIThread.RunJobs();
                Assert.True(w1Closed);
                Assert.False(w1.IsVisible);
                Assert.False(emptyVm.IsEditing);
            }
            finally { w1.Close(); }
        }

        // 2. Existing accounts: opening via StartAdd() or MainWindowViewModel.Bastions.AddCommand and clicking "取消" closes the window.
        var acc1 = new BastionAccount { Name = "1-深信服", Vendor = Services.Bastion.BastionVendor.Fort, PortalUrl = "https://bastion1.example", Username = "user1" };
        var acc2 = new BastionAccount { Name = "2-云安宝", Vendor = Services.Bastion.BastionVendor.Yab, PortalUrl = "https://bastion2.example", Username = "user2" };
        h.Model.Accounts.Upsert(acc1);
        h.Model.Accounts.Upsert(acc2);

        using (var startAddVm = Accounts(h, h.Model.Accounts))
        {
            startAddVm.StartAdd();
            Assert.True(startAddVm.IsEditing);
            var w2a = new AccountsWindow { DataContext = startAddVm, Width = 860, Height = 620 };
            bool w2aClosed = false;
            w2a.Closed += (_, _) => w2aClosed = true;
            w2a.Show();
            try
            {
                Settle(w2a);
                Assert.True(w2a.IsVisible);
                Assert.True(startAddVm.IsEditing);

                startAddVm.CancelEditCommand.Execute(null);
                Dispatcher.UIThread.RunJobs();
                Assert.True(w2aClosed);
                Assert.False(w2a.IsVisible);
            }
            finally { w2a.Close(); }
        }

        h.Model.Bastions.AddCommand!.Execute(null);
        using (var hubAddVm = h.Interaction.AccountsShown!)
        {
            Assert.True(hubAddVm.IsEditing);
            var w2b = new AccountsWindow { DataContext = hubAddVm, Width = 860, Height = 620 };
            bool w2bClosed = false;
            w2b.Closed += (_, _) => w2bClosed = true;
            w2b.Show();
            try
            {
                Settle(w2b);
                Assert.True(w2b.IsVisible);

                hubAddVm.CancelEditCommand.Execute(null);
                Dispatcher.UIThread.RunJobs();
                Assert.True(w2bClosed);
                Assert.False(w2b.IsVisible);
            }
            finally { w2b.Close(); }
        }

        // Switching selection in the left list during StartAdd clears closeOnCancel so Cancel returns to the selected account's details.
        using (var switchVm = Accounts(h, h.Model.Accounts))
        {
            switchVm.StartAdd();
            var w2c = new AccountsWindow { DataContext = switchVm, Width = 860, Height = 620 };
            w2c.Show();
            try
            {
                Settle(w2c);
                switchVm.Selected = switchVm.Accounts.Single(a => a.Id == acc2.Id);
                switchVm.CancelEditCommand.Execute(null);
                Settle(w2c);
                Assert.True(w2c.IsVisible);
                Assert.True(switchVm.ShowDetails);
                Assert.Equal(acc2.Id, switchVm.Selected?.Id);
            }
            finally { w2c.Close(); }
        }

        // Saving a new account during StartAdd clears closeOnCancel so subsequent Edit -> Cancel stays in details;
        // changing DataContext detaches CloseRequested from the old ViewModel.
        using (var saveVm = Accounts(h, h.Model.Accounts))
        using (var otherVm = Accounts(h, h.Model.Accounts))
        {
            saveVm.StartAdd();
            var w2d = new AccountsWindow { DataContext = saveVm, Width = 860, Height = 620 };
            w2d.Show();
            try
            {
                Settle(w2d);
                saveVm.EditName = "3-新增后编辑";
                saveVm.EditUrl = "https://bastion3.example";
                saveVm.EditUser = "user3";
                saveVm.EditKind = BastionKind.Sangfor;
                saveVm.SaveCommand.Execute(null);
                await Pump(() => !saveVm.IsEditing);
                Settle(w2d);
                Assert.True(w2d.IsVisible);
                Assert.True(saveVm.ShowDetails);

                saveVm.EditCommand.Execute(null);
                saveVm.CancelEditCommand.Execute(null);
                Settle(w2d);
                Assert.True(w2d.IsVisible);
                Assert.True(saveVm.ShowDetails);

                saveVm.StartAdd();
                w2d.DataContext = otherVm;
                saveVm.CancelEditCommand.Execute(null);
                Dispatcher.UIThread.RunJobs();
                Assert.True(w2d.IsVisible);
            }
            finally { w2d.Close(); }
        }

        // 3. Existing accounts in normal management mode: cancelling "编辑" or in-window "+ 添加" stays open and returns to details.
        h.Model.Home.AccountsCommand!.Execute(null);
        using (var manageVm = h.Interaction.AccountsShown!)
        {
            Assert.False(manageVm.IsEditing);
            Assert.True(manageVm.ShowDetails);
            var w3 = new AccountsWindow { DataContext = manageVm, Width = 860, Height = 620 };
            w3.Show();
            try
            {
                Settle(w3);
                Assert.True(w3.IsVisible);
                Assert.True(manageVm.ShowDetails);

                manageVm.EditCommand.Execute(null);
                Settle(w3);
                Assert.True(manageVm.IsEditing);
                manageVm.EditPassword = "secret";
                manageVm.CancelEditCommand.Execute(null);
                Settle(w3);
                Assert.True(w3.IsVisible);
                Assert.False(manageVm.IsEditing);
                Assert.True(manageVm.ShowDetails);
                Assert.Equal("", manageVm.EditPassword);

                manageVm.AddCommand.Execute(null);
                Settle(w3);
                Assert.True(manageVm.IsEditing);
                manageVm.SaveCommand.Execute(null);
                await Pump(() => manageVm.HasError);
                manageVm.CancelEditCommand.Execute(null);
                Settle(w3);
                Assert.True(w3.IsVisible);
                Assert.False(manageVm.IsEditing);
                Assert.False(manageVm.HasError);
                Assert.True(manageVm.ShowDetails);
            }
            finally { w3.Close(); }
        }
    }

    /// <summary>Portal addresses entered without a scheme (bare host, IPv6 bracketed host, or IP:port/path with query URLs)
    /// are normalized with <c>https://</c>, preserving pins and choices when editing the same portal, while malformed or
    /// non-http(s) addresses (<c>ftp://</c>, <c>file:/</c>, <c>https:/</c>, <c>http:host</c>, <c>javascript:</c>,
    /// <c>//host</c>, <c>user@host</c>, <c>https:///path</c>) are rejected both in UI save and in <see cref="AccountStore.Validate"/>.</summary>
    [AvaloniaFact]
    public async Task BarePortalAddressDefaultsToHttpsWhileInvalidSchemesAreRejected()
    {
        using var h = new StudioHarness();
        var store = new AccountStore(h.Data);
        using var accounts = Accounts(h, store);

        accounts.AddCommand.Execute(null);
        accounts.EditKind = BastionKind.Sangfor;
        accounts.EditName = "裸地址堡垒机";
        accounts.EditUrl = "  192.0.2.10:8443/fort/login  ";
        accounts.EditUser = "synthetic-user";
        accounts.SaveCommand.Execute(null);
        await Pump(() => !accounts.IsEditing);

        var created = Assert.Single(store.Accounts);
        Assert.Equal("https://192.0.2.10:8443/fort/login", created.PortalUrl);

        // Editing to bare host:port/path with a nested https:// query parameter keeps CertificatePin and Choices.
        string pin = new('c', 64);
        store.Upsert(created with
        {
            CertificatePin = pin,
            Choices = new Dictionary<string, string> { ["res-1"] = "account:root" },
        });
        Dispatcher.UIThread.RunJobs();
        accounts.Selected = Assert.Single(accounts.Accounts);
        accounts.EditCommand.Execute(null);
        accounts.EditUrl = "192.0.2.10:8443/fort/login?service=https://sso.example";
        accounts.SaveCommand.Execute(null);
        await Pump(() => !accounts.IsEditing);

        var updated = Assert.Single(store.Accounts);
        Assert.Equal("https://192.0.2.10:8443/fort/login?service=https://sso.example", updated.PortalUrl);
        Assert.Equal(pin, updated.CertificatePin);
        Assert.Equal("account:root", updated.Choices["res-1"]);

        // Bare IPv6 [::1]:8443 normalizes cleanly to https://[::1]:8443.
        accounts.AddCommand.Execute(null);
        accounts.EditKind = BastionKind.Sangfor;
        accounts.EditName = "IPv6堡垒机";
        accounts.EditUrl = "[::1]:8443";
        accounts.EditUser = "synthetic-user";
        accounts.SaveCommand.Execute(null);
        await Pump(() => !accounts.IsEditing);
        Assert.Equal("https://[::1]:8443", store.Accounts.Single(a => a.Name == "IPv6堡垒机").PortalUrl);

        // Malformed schemes, single-slash schemes, protocol-relative URLs, and UserInfo URLs are all rejected, never rewritten into valid https://.
        string[] rejectedUrls =
        [
            "ftp://192.0.2.10:8443/fort/login",
            "file:/etc/passwd",
            "ftp:/192.0.2.10",
            "https:/192.0.2.10",
            "http:bastion.example",
            "https:///fort/login",
            "javascript:1",
            "//bastion.example",
            "user@bastion.example",
            "foo:",
        ];
        accounts.Selected = accounts.Accounts.Single(a => a.Id == created.Id);
        foreach (string bad in rejectedUrls)
        {
            accounts.EditCommand.Execute(null);
            accounts.EditUrl = bad;
            accounts.SaveCommand.Execute(null);
            await Pump(() => accounts.HasError);
            Assert.Contains("http(s)", accounts.Error);
            Assert.True(accounts.IsEditing);
            accounts.CancelEditCommand.Execute(null);
            Assert.Throws<InvalidDataException>(() => AccountStore.Validate(created with { PortalUrl = bad }));
        }
        Assert.Equal("https://192.0.2.10:8443/fort/login?service=https://sso.example", store.Find(created.Id)!.PortalUrl);

        // Empty URL remains empty (allowed for TOTP-only entries).
        accounts.AddCommand.Execute(null);
        accounts.EditKind = BastionKind.Sangfor;
        accounts.EditName = "仅令牌账户";
        accounts.EditUrl = "   ";
        accounts.EditUser = "synthetic-user";
        accounts.SaveCommand.Execute(null);
        await Pump(() => !accounts.IsEditing);
        Assert.Equal("", store.Accounts.Single(a => a.Name == "仅令牌账户").PortalUrl);
    }
}
