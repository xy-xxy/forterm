#pragma warning disable xUnit1051
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Forterm.Studio.Library;
using Forterm.Studio.Services;
using Forterm.Studio.Services.Bastion;
using Forterm.Studio.ViewModels;
using Forterm.Studio.Views;
using Forterm.Studio.Views.Dialogs;
using SkiaSharp;
using Xunit;
using static Forterm.Studio.Tests.HuaweiPortalTests;

namespace Forterm.Studio.Tests;

/// <summary>The Huawei bastion in Studio's windows: the captcha's dialog, the machines with accounts tied to protocols, and
/// handing <c>sso://</c> addresses to the local client (never started here: <see cref="ScriptedInteraction"/>).</summary>
public sealed class HuaweiUiTests
{
    static async Task Pump(Func<bool> until, int seconds = 15)
    {
        var end = DateTime.UtcNow + TimeSpan.FromSeconds(seconds);
        while (DateTime.UtcNow < end && !until()) { Dispatcher.UIThread.RunJobs(); await Task.Delay(20); }
        Dispatcher.UIThread.RunJobs();
    }

    static byte[] Picture(int width = 100, int height = 30, SKColor? colour = null)
    {
        using var bitmap = new SKBitmap(width, height);
        bitmap.Erase(colour ?? SKColors.SteelBlue);
        using var image = SKImage.FromBitmap(bitmap);
        using var data = image.Encode(SKEncodedImageFormat.Png, 100);
        return data.ToArray();
    }

    static async Task<BastionAccount> AccountAsync(StudioHarness h, LoopbackFixture fixture, bool pinned = true, params BastionLogin[] logins)
    {
        var account = new BastionAccount
        {
            Vendor = BastionVendor.Huawei, Name = "华为回环", PortalUrl = Address(fixture).AbsoluteUri, Username = User, HasPassword = true,
            CertificatePin = pinned ? fixture.Fingerprint : "", Logins = logins,
        };
        await h.Credentials.SaveAccountSecretAsync(account.Id, "password", Password, CancellationToken.None);
        foreach (var login in logins) await h.Credentials.SaveAccountSecretAsync(login.Id, BastionLogin.SecretKind, TargetPassword, CancellationToken.None);
        h.Model.Accounts.Upsert(account);
        return account;
    }

    static BastionAssetsViewModel Assets(StudioHarness h, BastionAccount account) =>
        new(account, h.Model.Accounts, h.Credentials, h.Interaction, (_, _, _) => throw new Xunit.Sdk.XunitException("华为的会话不经过 Studio 自己打开"));

    static async Task LogInAsync(BastionAssetsViewModel assets)
    {
        assets.LoginCommand.Execute(null);
        await Pump(() => !assets.IsBusy);
        Assert.True(assets.IsLoggedIn, assets.Status);
    }

    static async Task<BastionAssetRow> FindAsync(BastionAssetsViewModel assets, string name)
    {
        assets.Query = name;
        assets.SearchCommand.Execute(null);
        await Pump(() => !assets.IsBusy && assets.Assets.Count == 1);
        return Assert.Single(assets.Assets);
    }

    static void Choose(BastionAssetRow row, string key) => row.Choice = row.Choices.Single(c => c.Key == key);

    // ---------- the dialog ----------

    [AvaloniaFact]
    public async Task TheCaptchaDialogShowsThePictureAndReturnsWhatTheUserTypes()
    {
        var owner = new Window { Width = 600, Height = 400 };
        owner.Show();
        try
        {
            var next = new TaskCompletionSource<byte[]>();
            int asked = 0;
            var question = new CaptchaQuestion("登录堡垒机 合成（synthetic-user）", Picture(), "验证码错误", _ => { asked++; return next.Task; });
            var answer = new DialogInteraction(() => owner).AskCaptchaAsync(question, CancellationToken.None);
            await Pump(() => owner.OwnedWindows.Count == 1);
            var dialog = Assert.IsType<CaptchaDialog>(Assert.Single(owner.OwnedWindows));
            // Counted, so that a lock screen says that something waits.
            Assert.Equal(1, AppLock.Questions);
            void Settle() { for (int i = 0; i < 3; i++) { dialog.UpdateLayout(); Dispatcher.UIThread.RunJobs(); } }
            Settle();
            var image = dialog.FindControl<Image>("Picture")!;
            var field = dialog.FindControl<TextBox>("Typed")!;
            var ok = dialog.FindControl<Button>("OkButton")!;
            var another = dialog.FindControl<Button>("AnotherButton")!;
            var notice = dialog.FindControl<TextBlock>("Notice")!;
            Assert.Equal(100, image.Source!.Size.Width);
            Assert.True(image.Bounds is { Width: > 100, Height: > 30 and <= 52 }, image.Bounds.ToString());
            Assert.Contains(dialog.GetVisualDescendants().OfType<TextBlock>(), t => t.Text == question.Context && t.IsEffectivelyVisible);
            Assert.Equal((true, "验证码错误"), (notice.IsVisible, notice.Text));
            Assert.True(field.IsFocused);
            Assert.False(ok.IsEffectivelyEnabled);
            dialog.KeyTextInput("old1");
            Settle();
            Assert.True(ok.IsEffectivelyEnabled);
            dialog.CaptureRenderedFrame()?.Save(Path.Combine(Paths.Evidence, "huawei-captcha.png"));

            // "换一张": while the portal makes a new one, the old picture and what was typed for it are gone.
            another.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            another.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Settle();
            Assert.Equal(1, asked);
            Assert.Null(image.Source);
            Assert.Equal("", field.Text);
            Assert.False(another.IsEffectivelyEnabled);
            Assert.False(notice.IsVisible);
            dialog.KeyTextInput("early");
            dialog.KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, null);
            Settle();
            Assert.False(ok.IsEffectivelyEnabled);
            Assert.False(answer.IsCompleted);
            field.Text = "";
            next.SetResult(Picture(140));
            await Pump(() => image.Source != null);
            Assert.Equal(140, image.Source!.Size.Width);

            // One that does not come is said, and can be asked for again.
            next = new TaskCompletionSource<byte[]>();
            next.SetException(new FortPortalException("没有读到图形验证码的图片（HTTP 500）"));
            another.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await Pump(() => notice.IsVisible);
            Assert.Equal("没有换成：没有读到图形验证码的图片（HTTP 500）", notice.Text);
            dialog.KeyTextInput("ab");
            Settle();
            Assert.False(ok.IsEffectivelyEnabled);
            next = new TaskCompletionSource<byte[]>();
            next.SetResult(Picture(130));
            another.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await Pump(() => image.Source != null);
            Assert.True(field.IsFocused);
            dialog.KeyTextInput(" x7Yz ");
            Settle();
            dialog.KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, null);
            await Pump(() => answer.IsCompleted);
            Assert.Equal("x7Yz", await answer);
            Assert.Equal("", field.Text);
            Assert.Equal(0, AppLock.Questions);
            Assert.Empty(owner.OwnedWindows);
        }
        finally { owner.Close(); }
    }

    [AvaloniaFact]
    public async Task ClosingTheCaptchaDialogGivesUpAPictureStillBeingFetched()
    {
        var owner = new Window { Width = 600, Height = 400 };
        owner.Show();
        try
        {
            foreach (string way in new[] { "escape", "button", "token" })
            {
                using var cancel = new CancellationTokenSource();
                bool ended = false;
                var question = new CaptchaQuestion("合成", Picture(), null, async ct =>
                {
                    try { await Task.Delay(Timeout.Infinite, ct); return []; }
                    finally { await Task.Delay(100, CancellationToken.None); ended = true; }
                });
                var answer = CaptchaDialog.AskAsync(owner, question, cancel.Token);
                await Pump(() => owner.OwnedWindows.Count == 1);
                var dialog = Assert.IsType<CaptchaDialog>(Assert.Single(owner.OwnedWindows));
                dialog.KeyTextInput("typed");
                dialog.FindControl<Button>("AnotherButton")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Dispatcher.UIThread.RunJobs();
                if (way == "escape") dialog.KeyPress(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, null);
                else if (way == "button") dialog.FindControl<Button>("CancelButton")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                else cancel.Cancel();
                await Pump(() => answer.IsCompleted);
                Assert.Null(await answer);
                // The login goes on only after the call for the picture has ended.
                Assert.True(ended, way);
                Assert.Empty(owner.OwnedWindows);
            }
        }
        finally { owner.Close(); }
    }

    [AvaloniaFact]
    public void APictureThatIsNoneOrTooLargeIsNotShown()
    {
        using (var fine = CaptchaPicture.Decode(Picture(120, 40))) Assert.Equal(120, fine!.PixelSize.Width);
        Assert.Null(CaptchaPicture.Decode([]));
        Assert.Null(CaptchaPicture.Decode("<html>"u8.ToArray()));
        Assert.Null(CaptchaPicture.Decode([0xFF, 0xD8, 0xFF, 0x00, 0x01]));
        Assert.Null(CaptchaPicture.Decode(Picture(2001, 10)));
        Assert.Null(CaptchaPicture.Decode(Picture(1500, 1500)));
        Assert.Null(CaptchaPicture.Decode(Picture(120, 40)[..40]));

        using var model = new CaptchaDialogModel(new CaptchaQuestion("合成", Picture(2001, 10), "验证码错误", _ => Task.FromResult(Picture())));
        Assert.Null(model.Picture);
        Assert.Equal("这张图片显示不出来，请换一张", model.Notice);
        model.Typed = "abcd";
        Assert.False(model.CanConfirm);
        Assert.True(model.CanRefresh);
        model.Close();
        Assert.False(model.CanRefresh);
        Assert.Equal("", model.Typed);
        model.Dispose();
    }

    // ---------- logging in ----------

    [AvaloniaFact]
    public async Task TheCertificateComesFirstThenTheCaptchaAndLeavingTheTabLeavesThePortal()
    {
        using var fixture = Fixture();
        using var h = new StudioHarness();
        var account = await AccountAsync(h, fixture, pinned: false);
        h.Interaction.OnCaptcha = (_, _) => Task.FromResult<string?>(h.Interaction.Captchas.Count == 1 ? "wrong" : Read(fixture));

        // Not trusted: no captcha, nothing sent.
        h.Interaction.ConfirmAnswer = false;
        using (var refused = Assets(h, account))
        {
            refused.LoginCommand.Execute(null);
            await Pump(() => !refused.IsBusy);
            Assert.Equal("没有信任堡垒机网页的证书，没有登录", refused.Status);
            Assert.Empty(h.Interaction.Captchas);
            Assert.Empty(fixture.Stats().GetProperty("calls").EnumerateArray());
        }

        h.Interaction.ConfirmAnswer = true;
        h.Interaction.OnConfirm = _ => Assert.Empty(h.Interaction.Captchas);
        var assets = Assets(h, account);
        await LogInAsync(assets);
        Assert.Equal(fixture.Fingerprint, h.Model.Accounts.Find(account.Id)!.CertificatePin);
        Assert.Equal([null, "验证码错误"], h.Interaction.Captchas.Select(c => c.Notice));
        Assert.All(h.Interaction.Captchas, c => Assert.Equal("登录堡垒机 华为回环（synthetic-user）", c.Context));
        Assert.Empty(h.Interaction.Challenges);
        Assert.Equal("第 1 / 2 页，共 23 台", assets.PageText);
        assets.Dispose();
        await assets.Closed;
        Assert.Equal(1, Count(fixture, "logouts"));

        // Cancelled: said, and nothing is logged in.
        h.Interaction.OnCaptcha = (_, _) => Task.FromResult<string?>(null);
        using var cancelled = Assets(h, h.Model.Accounts.Find(account.Id)!);
        cancelled.LoginCommand.Execute(null);
        await Pump(() => !cancelled.IsBusy);
        Assert.Equal((false, "没有登录（没有输入图形验证码）"), (cancelled.IsLoggedIn, cancelled.Status));
        Assert.Equal(1, Count(fixture, "logins"));
        AssertClean(fixture);
    }

    [AvaloniaFact]
    public async Task ClosingWhileALoginRunsLeavesWhatCameAboutMeanwhile()
    {
        using var fixture = Fixture("slow-redirect");
        using var h = new StudioHarness();
        var account = await AccountAsync(h, fixture);
        h.Interaction.OnCaptcha = (_, _) => Task.FromResult<string?>(Read(fixture));
        var assets = Assets(h, account);
        assets.LoginCommand.Execute(null);
        await Pump(() => Count(fixture, "logins") == 1);
        assets.Dispose();
        await assets.Closed;
        Assert.Equal((1, 1), (Count(fixture, "logins"), Count(fixture, "logouts")));
        Assert.False(assets.IsLoggedIn);
        Assert.Empty(assets.Assets);
    }

    [AvaloniaFact]
    public async Task AnAccountOfThisKindIsSavedWithoutATenant()
    {
        using var h = new StudioHarness();
        var store = new AccountStore(h.Data);
        using var accounts = new AccountsViewModel(store, h.Credentials, h.Interaction, startTimer: false);
        accounts.AddCommand.Execute(null);
        accounts.EditName = "合成华为";
        accounts.EditUrl = "https://127.0.0.1:18443/";
        accounts.EditUser = User;
        accounts.EditKind = BastionKind.Huawei;
        Assert.False(accounts.EditSupportsTenant);
        Assert.Contains("图形验证码", accounts.EditKindHint, StringComparison.Ordinal);
        accounts.SaveCommand.Execute(null);
        await Pump(() => !accounts.IsEditing);
        var saved = Assert.Single(new AccountStore(h.Data).Accounts);
        Assert.Equal(("huawei", ""), (saved.Vendor, saved.TenantName));
        Assert.Same(BastionKind.Huawei, BastionKind.Of(saved));
        using var portal = BastionPortals.Connect(saved, new Uri(saved.PortalUrl), null);
        Assert.IsType<HuaweiPortal>(portal);
    }

    // ---------- machines and opening ----------

    [AvaloniaFact]
    public async Task TheChosenAccountDecidesWhichButtonsThereAre()
    {
        using var fixture = Fixture();
        using var h = new StudioHarness();
        var account = await AccountAsync(h, fixture);
        h.Interaction.OnCaptcha = (_, _) => Task.FromResult<string?>(Read(fixture));
        var window = new MainWindow { Width = 1280, Height = 760, DataContext = h.Model };
        window.Show();
        void Settle() { for (int i = 0; i < 3; i++) { window.UpdateLayout(); Dispatcher.UIThread.RunJobs(); } }
        try
        {
            h.Model.Home.ShowBastions();
            Settle();
            Assert.Equal("华为堡垒机", Assert.Single(h.Model.Bastions.Items).Kind);
            var assets = h.Model.Bastions.Current!;
            await LogInAsync(assets);
            Settle();
            window.CaptureRenderedFrame()?.Save(Path.Combine(Paths.Evidence, "huawei-machines.png"));

            Button[] Buttons(BastionAssetRow row) => window.GetVisualDescendants().OfType<Button>().Where(b => b.DataContext == row && b.IsEffectivelyVisible && b.Classes.Any(c => c is "connect" or "tool")).ToArray();
            string[] Names(BastionAssetRow row) => Buttons(row).Select(b => AutomationProperties.GetName(b)!).ToArray();
            BastionAssetRow Row(string name) => assets.Assets.Single(r => r.Name == name);

            var linux = Row("synthetic-linux-01");
            Choose(linux, "account:root");
            Settle();
            Assert.Equal(["SSH", "SFTP"], Names(linux));
            Assert.Same(linux.SshCommand, linux.OpenCommand);
            Assert.Equal("交给堡垒机的客户端（华为单点登录客户端）打开 SSH；它启动的 Xshell 由 Forterm 接管时，会话在这里打开", ToolTip.GetTip(Buttons(linux)[0]));
            Assert.Equal("交给堡垒机的客户端（华为单点登录客户端）打开 SFTP；它启动的 Xftp 由 Forterm 接管时，会话在这里打开", ToolTip.GetTip(Buttons(linux)[1]));
            Choose(linux, "account:ops");
            Settle();
            Assert.Equal(["SSH"], Names(linux));

            // All four fit into their column, also in front of each other's text.
            var any = Row("synthetic-none-06");
            Assert.Equal(["SSH", "SFTP", "VNC", "远程桌面"], Names(any));
            Assert.Same(any.SshCommand, any.OpenCommand);
            var last = Buttons(any)[^1];
            var item = last.FindAncestorOfType<ListBoxItem>()!;
            double right = last.TranslatePoint(new Point(last.Bounds.Width, 0), window)!.Value.X, end = item.TranslatePoint(new Point(item.Bounds.Width, 0), window)!.Value.X;
            Assert.True(right <= end, $"{right} > {end}");
            Assert.True(last.Bounds.Width >= last.DesiredSize.Width - 0.5);
            // On Windows a double click opens the remote desktop.
            var windows = Row("synthetic-any-10");
            Assert.Same(windows.DesktopCommand, windows.OpenCommand);
            Assert.Equal(["远程桌面"], Names(Row("synthetic-win-03")));
            Assert.DoesNotContain("双击", (string)ToolTip.GetTip(Buttons(Row("synthetic-win-03"))[0])!, StringComparison.Ordinal);
            // A database: nothing to open, and said so.
            var database = Row("synthetic-db-05");
            Assert.Empty(Names(database));
            Assert.True(database.IsUnsupported);
            Assert.False(database.OpenCommand.CanExecute(null));
            Assert.Contains(window.GetVisualDescendants().OfType<TextBlock>(), t => t.DataContext == database && t.Text == "暂不支持这种协议" && t.IsEffectivelyVisible);
            Assert.DoesNotContain(window.GetVisualDescendants().OfType<TextBlock>(), t => t.DataContext == linux && t.Text == "暂不支持这种协议" && t.IsEffectivelyVisible);

            // The choice is remembered by the account's name and kind.
            Assert.Equal("account:ops", h.Model.Accounts.Find(account.Id)!.Choices[linux.Asset.Id]);

            // Opened by the button itself.
            Buttons(linux)[0].Command!.Execute(null);
            await Pump(() => !assets.IsBusy && h.Interaction.VendorDesktopsStarted.Count == 1);
            Assert.Equal("已交给堡垒机客户端打开 synthetic-linux-01 的 SSH（它启动的 Xshell 由 Forterm 接管时，会话在这里打开）", assets.Status);
            var (vendor, address) = Assert.Single(h.Interaction.VendorDesktopsStarted);
            Assert.Equal(BastionVendor.Huawei, vendor);
            Assert.Equal(("SSH", "198.51.100.1", "ops"), Ticket(address));
            Assert.Empty(h.Interaction.Challenges);

            assets.LogoutCommand.Execute(null);
            await Pump(() => !assets.IsLoggedIn && !assets.IsBusy);
            Assert.Equal("已退出登录", assets.Status);
            Assert.Equal(1, Count(fixture, "logouts"));
            AssertClean(fixture);
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public async Task KeptLoginsAreFilledInAndOtherwiseTheUserIsAsked()
    {
        using var fixture = Fixture();
        using var h = new StudioHarness(new ScriptedInteraction([TargetPassword], ["typed-user", TargetPassword], ["例行巡检"], ["named"], ["", TargetPassword]));
        var kept = new BastionLogin { Name = "合成运维", User = "root" };
        var account = await AccountAsync(h, fixture, logins: kept);
        h.Interaction.OnCaptcha = (_, _) => Task.FromResult<string?>(Read(fixture));
        using var assets = Assets(h, account);
        await LogInAsync(assets);
        async Task<(string, string, string)> Open(System.Windows.Input.ICommand command)
        {
            int before = h.Interaction.DesktopsStarted.Count;
            command.Execute(null);
            await Pump(() => !assets.IsBusy);
            Assert.True(h.Interaction.DesktopsStarted.Count == before + 1, assets.Status);
            return Ticket(h.Interaction.DesktopsStarted[^1]);
        }

        // The portal wants a password for root: kept, then typed; and an account of one's own, kept and typed.
        var linux = await FindAsync(assets, "synthetic-linux-02");
        Assert.Equal(["account:root", "login:" + kept.Id, "ask"], linux.Choices.Select(c => c.Key));
        Assert.Equal(["root [SSH/SFTP]", kept.Label, "自填账号（每次输入）"], linux.Choices.Select(c => c.Label));
        Choose(linux, "login:" + kept.Id);
        Assert.Equal(("SFTP", "198.51.100.2", "root"), await Open(linux.SftpCommand));
        Assert.Equal(("RDP", "198.51.100.2", "root"), await Open(linux.DesktopCommand));
        Assert.Empty(h.Interaction.Challenges);
        Choose(linux, "account:root");
        Assert.False(linux.IsDesktop);
        Assert.Equal(("SSH", "198.51.100.2", "root"), await Open(linux.SshCommand));
        Assert.Equal(["密码"], h.Interaction.Challenges[^1].Questions.Select(q => q.Text));
        Choose(linux, "ask");
        Assert.Equal(("VNC", "198.51.100.2", "typed-user"), await Open(linux.VncCommand));
        Assert.Equal(["账号", "密码"], h.Interaction.Challenges[^1].Questions.Select(q => q.Text));

        // An own account for one protocol and root for another: the kept login works with both.
        var mixed = await FindAsync(assets, "synthetic-mixed-11");
        Assert.Equal(["account:root", "login:" + kept.Id, $"login:{kept.Id}:root", "ask"], mixed.Choices.Select(c => c.Key));
        Choose(mixed, "login:" + kept.Id);
        Assert.Equal((false, true), (mixed.CanSsh, mixed.IsDesktop));
        Choose(mixed, $"login:{kept.Id}:root");
        Assert.Equal((true, false), (mixed.CanSsh, mixed.IsDesktop));
        Assert.Equal(("SSH", "198.51.100.11", "root"), await Open(mixed.SshCommand));
        Assert.Equal(2, h.Interaction.Challenges.Count);

        // Where the bastion logs in by itself a kept login is of no use and is not offered.
        Assert.Equal(["account:ops", "account:root"], (await FindAsync(assets, "synthetic-linux-01")).Choices.Select(c => c.Key));

        // A note is asked as a line of text that can be read.
        var note = await FindAsync(assets, "synthetic-note-04");
        Assert.Equal(("SSH", "198.51.100.4", "root"), await Open(note.SshCommand));
        Assert.Equal(("运维备注", true), h.Interaction.Challenges[^1].Questions.Select(q => (q.Text, q.Echo)).Single());
        var any = await FindAsync(assets, "synthetic-any-10");
        Choose(any, "ask");
        Assert.Equal(("RDP", "198.51.100.10", "named"), await Open(any.DesktopCommand));
        // VNC needs no account.
        Assert.Equal(("VNC", "198.51.100.8", ""), await Open((await FindAsync(assets, "synthetic-vnc-08")).VncCommand));

        // Removed, its choices go with it.
        h.Interaction.ConfirmAnswer = true;
        Assert.Contains(h.Model.Accounts.Find(account.Id)!.Choices.Values, v => v.StartsWith("login:", StringComparison.Ordinal));
        assets.Logins.DeleteCommand.Execute(h.Model.Accounts.Find(account.Id)!.Logins[0]);
        await Pump(() => h.Model.Accounts.Find(account.Id)!.Logins.Count == 0);
        Assert.DoesNotContain(h.Model.Accounts.Find(account.Id)!.Choices.Values, v => v.StartsWith("login:", StringComparison.Ordinal));
        AssertClean(fixture);
    }

    [AvaloniaFact]
    public async Task WithoutTheClientNothingIsAskedOfThePortal()
    {
        using var fixture = Fixture();
        using var h = new StudioHarness();
        var account = await AccountAsync(h, fixture);
        h.Interaction.OnCaptcha = (_, _) => Task.FromResult<string?>(Read(fixture));
        h.Interaction.SessionMissing = "没有客户端：会话";
        h.Interaction.DesktopMissing = "没有客户端：桌面";
        // Even where remote desktops of the other bastion go to Windows App.
        h.Interaction.DesktopByWindowsApp = true;
        using var assets = Assets(h, account);
        await LogInAsync(assets);
        Assert.False(assets.DesktopTrial);
        var row = assets.Assets.Single(r => r.Name == "synthetic-none-06");
        foreach (var (command, says) in new[] { (row.SshCommand, "会话"), (row.SftpCommand, "会话"), (row.DesktopCommand, "桌面"), (row.VncCommand, "桌面") })
        {
            command.Execute(null);
            await Pump(() => !assets.IsBusy);
            Assert.Equal("没有客户端：" + says, assets.Status);
        }
        Assert.Equal([(BastionVendor.Huawei, false), (BastionVendor.Huawei, true)], h.Interaction.SessionAsks);
        Assert.Equal([(BastionVendor.Huawei, false), (BastionVendor.Huawei, true)], h.Interaction.VendorDesktopAsks);
        Assert.Equal(0, Count(fixture, "notes"));
        Assert.Equal(0, Count(fixture, "opened"));
        Assert.Empty(h.Interaction.Challenges);
        Assert.Empty(h.Interaction.DesktopsStarted);

        // What the real one says here names just what was clicked.
        var ui = new DialogInteraction(() => null);
        var said = new[] { ("SSH", ui.SessionClientMissing(false, BastionVendor.Huawei)), ("SFTP", ui.SessionClientMissing(true, BastionVendor.Huawei)), ("远程桌面", ui.DesktopClientMissing(false, BastionVendor.Huawei)), ("VNC", ui.DesktopClientMissing(true, BastionVendor.Huawei)) };
        foreach (var (what, text) in said)
        {
            Assert.Contains("华为单点登录客户端", text, StringComparison.Ordinal);
            Assert.Contains(what, text, StringComparison.Ordinal);
            foreach (var (other, _) in said.Where(s => s.Item1 != what)) Assert.DoesNotContain(other, text, StringComparison.Ordinal);
        }
        if (OperatingSystem.IsMacOS()) Assert.Equal("Mac 上还不能从这里打开 SSH：SSH 要交给堡垒机的客户端（华为单点登录客户端）打开，只能在 Windows 上用", said[0].Item2);
        Assert.NotNull(ui.SessionClientMissing(false, BastionVendor.Fort));
        // Never handed to the system when it is not such an address (and never repeated).
        string? refused = await ui.StartDesktopClientAsync("sso://c2VjcmV0c2VjcmV0c2VjcmV0 & calc", BastionVendor.Huawei);
        Assert.Equal("地址不是 sso://", refused);
    }

    [AvaloniaFact]
    public async Task NothingIsStartedBehindTheLockScreen()
    {
        using var fixture = Fixture();
        using var h = new StudioHarness(new ScriptedInteraction([TargetPassword]));
        AppLock.ForgetForTest();
        try
        {
            AppLock.Use(h.Credentials);
            var account = await AccountAsync(h, fixture);
            h.Interaction.OnCaptcha = (_, _) => Task.FromResult<string?>(Read(fixture));
            using var assets = Assets(h, account);
            await LogInAsync(assets);
            var row = assets.Assets.Single(r => r.Name == "synthetic-linux-02");
            Choose(row, "account:root");
            Assert.Null(await AppLock.SetPasswordAsync("", "abcd"));
            h.Interaction.OnAsk = async () => Assert.Null(await AppLock.LockAsync());
            row.SshCommand.Execute(null);
            await Pump(() => !assets.IsBusy);
            Assert.True(AppLock.IsLocked);
            Assert.Equal("锁屏了，synthetic-linux-02 的 SSH 没有打开（请重新打开）", assets.Status);
            Assert.Empty(h.Interaction.DesktopsStarted);
        }
        finally { AppLock.ForgetForTest(); }
    }

    [AvaloniaFact]
    public async Task AnEndedLoginEmptiesTheListAndAFailedStartIsSaid()
    {
        using var fixture = Fixture();
        using var h = new StudioHarness();
        var account = await AccountAsync(h, fixture);
        h.Interaction.OnCaptcha = (_, _) => Task.FromResult<string?>(Read(fixture));
        using var assets = Assets(h, account);
        await LogInAsync(assets);
        h.Interaction.DesktopStartFails = "系统没有打开它";
        var row = assets.Assets.Single(r => r.Name == "synthetic-win-03");
        row.DesktopCommand.Execute(null);
        await Pump(() => !assets.IsBusy);
        Assert.Equal("没能启动堡垒机客户端：系统没有打开它", assets.Status);
        fixture.Command("expire");
        row.DesktopCommand.Execute(null);
        await Pump(() => !assets.IsBusy);
        Assert.Equal((false, 0, "堡垒机登录已过期，请重新登录"), (assets.IsLoggedIn, assets.Assets.Count, assets.Status));
        AssertClean(fixture);
    }

    [AvaloniaFact]
    public async Task MultiPortAndDuplicateRuleAccountsAreRememberedAccuratelyAcrossRefresh()
    {
        using var fixture = Fixture();
        using var h = new StudioHarness();
        var account = await AccountAsync(h, fixture);
        h.Interaction.OnCaptcha = (_, _) => Task.FromResult<string?>(Read(fixture));
        using var assets = Assets(h, account);
        await LogInAsync(assets);

        // 1. Multi-port SSH+SFTP merges into one "account:root（端口 2222）" choice exposing both SSH and SFTP.
        var multiPort = await FindAsync(assets, "synthetic-multiport-13");
        Assert.Equal(["account:root", "account:root（端口 2222）"], multiPort.Choices.Select(c => c.Key));
        Choose(multiPort, "account:root（端口 2222）");
        Assert.True(multiPort.CanSsh && multiPort.CanSftp);
        string expectedAltSftpId = Assert.IsType<HuaweiAccount>(multiPort.Account).Entries[BastionAccess.Sftp].AccountId;
        multiPort.SftpCommand.Execute(null);
        await Pump(() => !assets.IsBusy && h.Interaction.DesktopsStarted.Count == 1);

        // 2. Duplicate same-port rules have distinct ChoiceKeys; choosing the 2nd rule survives row.Refresh() and page reload.
        var dupId = await FindAsync(assets, "synthetic-dupid-14");
        Assert.Equal(4, dupId.Choices.Count);
        Assert.Equal(4, dupId.Choices.Select(c => c.Key).Distinct(StringComparer.Ordinal).Count());
        var secondChoice = dupId.Choices[1];
        string secondAccountId = secondChoice.Account.Id;
        Assert.Equal($"account:root（#{secondAccountId}）", secondChoice.Key);
        dupId.Choice = secondChoice;
        Assert.Equal(secondChoice.Key, h.Model.Accounts.Find(account.Id)!.Choices[dupId.Asset.Id]);

        dupId.Refresh();
        Assert.Equal(secondChoice.Key, dupId.Choice?.Key);
        Assert.Equal(secondAccountId, dupId.Account?.Id);

        assets.RefreshCommand.Execute(null);
        await Pump(() => !assets.IsBusy);
        var reloadedDup = Assert.Single(assets.Assets);
        Assert.Equal(secondChoice.Key, reloadedDup.Choice?.Key);
        Assert.Equal(secondAccountId, reloadedDup.Account?.Id);

        reloadedDup.SshCommand.Execute(null);
        await Pump(() => !assets.IsBusy && h.Interaction.DesktopsStarted.Count == 2);
        var openedIds = fixture.Stats().GetProperty("opened").EnumerateArray().Select(o => o.GetProperty("accountId").GetString()).ToArray();
        Assert.Equal([expectedAltSftpId, secondAccountId], openedIds);
        AssertClean(fixture);
    }
}
