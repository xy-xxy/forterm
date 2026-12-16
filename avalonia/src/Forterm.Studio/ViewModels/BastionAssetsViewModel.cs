using System.Collections.ObjectModel;
using System.Security.Cryptography;
using System.Windows.Input;
using Forterm.Core;
using Forterm.Studio.Library;
using Forterm.Studio.Mvvm;
using Forterm.Studio.Services;
using Forterm.Studio.Services.Bastion;

namespace Forterm.Studio.ViewModels;

/// <summary>One entry of a machine's account list: an account of the portal, or its <c>$user</c> account with a target
/// login kept in "目标主机凭据" (<see cref="Login"/>), or with the account and password typed each time.</summary>
public sealed record BastionChoice(string Key, string Label, FortAccount Account, BastionLogin? Login)
{
    public bool IsSaved => Login != null;
}

/// <summary>One machine of the "堡垒机" tab: the account to open it with (remembered per machine), and SSH / SFTP (and VNC
/// on a portal whose graphical sessions are done), or for a Windows machine its remote desktop.</summary>
public sealed class BastionAssetRow : ObservableObject
{
    BastionChoice? choice;

    public BastionAssetRow(FortAsset asset, BastionAssetsViewModel owner)
    {
        Asset = asset;
        Owner = owner;
        Choices = owner.ChoicesFor(asset);
        choice = owner.Preferred(asset, Choices);
        SshCommand = new AsyncCommand(() => owner.OpenAsync(this, false), owner.Fail);
        SftpCommand = new AsyncCommand(() => owner.OpenAsync(this, true), owner.Fail);
        DesktopCommand = new AsyncCommand(() => owner.OpenDesktopAsync(this), owner.Fail);
        VncCommand = new AsyncCommand(() => owner.OpenDesktopAsync(this, vnc: true), owner.Fail);
    }

    public FortAsset Asset { get; }
    /// <summary>The tab's model: its buttons are off while it is busy.</summary>
    public BastionAssetsViewModel Owner { get; }
    public string Name => Asset.Name;
    public string Ip => Asset.Ip;
    public string TypeName => Asset.TypeName;
    public IReadOnlyList<BastionChoice> Choices { get; private set; }
    /// <summary>What the user chose is remembered for this machine (and is the first choice of machines not chosen for
    /// yet). A null from the list (its items changing) is no choice.</summary>
    public BastionChoice? Choice
    {
        get => choice;
        set
        {
            if (value == null || !Choices.Contains(value)) { Raise(); return; }
            if (!Set(ref choice, value)) return;
            RaiseAccess();
            Owner.Remember(Asset, value);
        }
    }
    public FortAccount? Account => choice?.Account;
    public ICommand SshCommand { get; }
    public ICommand SftpCommand { get; }
    /// <summary>What can be opened: the machine's, or on a portal whose accounts are tied to protocols the chosen account's.</summary>
    bool Offers(BastionAccess one, bool machine) => Account is { Access: { } own } ? own.HasFlag(one) : machine;
    public bool CanSsh => Offers(BastionAccess.Ssh, Asset.CanSsh);
    public bool CanSftp => Offers(BastionAccess.Sftp, Asset.CanSftp);
    public bool IsDesktop => Offers(BastionAccess.Desktop, Asset.CanDesktop);
    public bool OffersVnc => Offers(BastionAccess.Vnc, Asset.CanVnc);
    public bool IsTerminal => CanSsh || CanSftp;
    /// <summary>The chosen account is for protocols Studio does not open (a database, Telnet).</summary>
    public bool IsUnsupported => Account?.Access == BastionAccess.None;
    public ICommand DesktopCommand { get; }
    public ICommand VncCommand { get; }
    static readonly ICommand NoneCommand = new RelayCommand(() => { }, () => false);
    /// <summary>An account that opens everything: the terminal goes first, except on Windows.</summary>
    bool TerminalFirst => Account?.Access != null && CanSsh && !TypeName.Contains("windows", StringComparison.OrdinalIgnoreCase);
    /// <summary>What a double click opens: remote desktop, else SSH, else SFTP, else VNC; disabled when the row offers nothing.</summary>
    public ICommand OpenCommand => IsDesktop && !TerminalFirst ? DesktopCommand : CanSsh ? SshCommand : CanSftp ? SftpCommand : OffersVnc ? VncCommand : NoneCommand;

    void RaiseAccess()
    {
        foreach (string name in new[] { nameof(Account), nameof(CanSsh), nameof(CanSftp), nameof(IsDesktop), nameof(OffersVnc), nameof(IsTerminal), nameof(IsUnsupported), nameof(OpenCommand) }) Raise(name);
    }

    /// <summary>The kept logins changed: the list follows, the choice stays where it still exists.</summary>
    internal void Refresh()
    {
        string? key = choice?.Key;
        Choices = Owner.ChoicesFor(Asset);
        choice = Choices.FirstOrDefault(c => c.Key == key) ?? Owner.Preferred(Asset, Choices);
        Raise(nameof(Choices)); Raise(nameof(Choice));
        RaiseAccess();
    }
}

/// <summary>The machines of one bastion account (right side of the "堡垒机" tab): logs into the account's fort portal without a browser (user name, password from the credential
/// store, the code from its authenticator seed), lists the resources, and opens SSH or SFTP sessions in Studio with the
/// one-time sid the portal hands out, as the vendor's own client would start Xshell or Xftp. The portal's certificate is
/// confirmed by the user once and pinned. One thing at a time (the portal's session is one); nothing of the login is kept
/// on disk; <see cref="Dispose"/> (the account removed, the program closing) leaves the portal.</summary>
public sealed class BastionAssetsViewModel : ObservableObject, IDisposable
{
    public const int PageSize = 20;
    const string PasswordKind = "password", SeedKind = "seed";

    BastionAccount account;
    readonly AccountStore store;
    readonly CredentialStore credentials;
    readonly IStudioInteraction ui;
    readonly Func<FortTicket, bool, string, Task<string>> open;
    readonly Func<BastionAccount, Uri, string?, IBastionPortal> connect;
    readonly CancellationTokenSource lifetime = new();
    readonly Avalonia.Threading.DispatcherTimer searchDelay;
    IBastionPortal? portal;
    string status = "", query = "";
    bool busy, loggedIn, disposed;
    int page = 1, pages = 1, total;

    /// <param name="open">Opens a session with a ticket (SFTP when the flag is set; the text is the title) and says what came
    /// of it, once the terminal or the files are there or connecting has ended.</param>
    public BastionAssetsViewModel(BastionAccount account, AccountStore store, CredentialStore credentials, IStudioInteraction ui,
        Func<FortTicket, bool, string, Task<string>> open, Func<BastionAccount, Uri, string?, IBastionPortal>? connect = null)
    {
        this.account = account;
        this.store = store;
        this.credentials = credentials;
        this.ui = ui;
        this.open = open;
        this.connect = connect ?? BastionPortals.Connect;
        LoginCommand = new AsyncCommand(LoginAsync, Fail);
        SearchCommand = new AsyncCommand(() => ShowAsync(1), Fail);
        PreviousCommand = new AsyncCommand(() => ShowAsync(page - 1), Fail);
        NextCommand = new AsyncCommand(() => ShowAsync(page + 1), Fail);
        LogoutCommand = new AsyncCommand(LogoutAsync, Fail);
        RefreshCommand = new AsyncCommand(() => ShowAsync(page), Fail);
        Logins = new BastionLoginsViewModel(() => this.account.Id, store, credentials, ui);
        // Typing searches by itself after a pause (the portal searches, as its page does with "名称或地址").
        searchDelay = new Avalonia.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(450) };
        searchDelay.Tick += (_, _) =>
        {
            if (IsBusy) return;
            searchDelay.Stop();
            if (IsLoggedIn && !disposed) SearchCommand.Execute(null);
        };
    }

    /// <summary>The account as edited meanwhile; what is shown of it follows, a login keeps what it began with.</summary>
    internal void Update(BastionAccount changed)
    {
        bool logins = !changed.Logins.SequenceEqual(account.Logins);
        bool vendor = changed.Vendor != account.Vendor;
        account = changed;
        Raise(nameof(Title)); Raise(nameof(AccountName));
        if (vendor) foreach (string name in new[] { nameof(DesktopTrial), nameof(DesktopTip), nameof(VncTip), nameof(SshTip), nameof(SftpTip), nameof(ActionsWidth) }) Raise(name);
        if (!logins) return;
        Logins.Reload();
        foreach (var row in Assets) row.Refresh();
    }

    // ---------- the account list of a machine ----------

    internal static bool PresetMatches(FortAccount preset, string loginUser)
    {
        string a = preset.Name.Trim(), b = loginUser.Trim();
        return a.Length > 0 && b.Length > 0
            && (string.Equals(a, b, StringComparison.Ordinal)
                || string.Equals(FortPortal.PageFill(a), FortPortal.PageFill(b), StringComparison.Ordinal));
    }

    internal IReadOnlyList<BastionChoice> ChoicesFor(FortAsset asset)
    {
        var list = new List<BastionChoice>();
        foreach (var a in asset.Accounts.Where(a => !a.AsksForCredentials)) list.Add(new("account:" + a.ChoiceKey, a.ChoiceLabel, a, null));
        var user = asset.Accounts.FirstOrDefault(a => a.AsksForCredentials);
        foreach (var login in account.Logins)
        {
            var presets = asset.Accounts.Where(a => !a.AsksForCredentials && a.TakesLogin && PresetMatches(a, login.User)).ToList();
            if ((user ?? presets.FirstOrDefault()) is not { } with) continue;
            string key = "login:" + login.Id;
            list.Add(new(key, login.Label, with, login));
            // Accounts tied to protocols: the same login for an account of its name that opens what this one does not.
            var opens = with.Access;
            foreach (var preset in presets)
                if (opens is { } have && preset.Access is { } own && (own & ~have) != 0)
                {
                    list.Add(new(key + ":" + preset.ChoiceKey, $"{login.Label} → {preset.ChoiceLabel}", preset, login));
                    opens = have | own;
                }
        }
        if (user != null) list.Add(new("ask", user.ChoiceLabel + "（每次输入）", user, null));
        return list;
    }

    /// <summary>What was chosen for this machine; else what was chosen last anywhere (never a kept login), where this machine
    /// offers it; else the portal's own first account.</summary>
    internal BastionChoice? Preferred(FortAsset asset, IReadOnlyList<BastionChoice> choices)
    {
        var kept = account.Choices;
        return (kept.TryGetValue(asset.Id, out var mine) ? choices.FirstOrDefault(c => c.Key == mine) : null)
            ?? (kept.TryGetValue("*", out var last) ? choices.FirstOrDefault(c => c.Key == last && c.Login == null) : null)
            ?? choices.FirstOrDefault(c => !c.Account.AsksForCredentials) ?? choices.FirstOrDefault();
    }

    internal void Remember(FortAsset asset, BastionChoice choice)
    {
        if (disposed || asset.Id.Length is 0 or > 64 || asset.Id.Any(char.IsControl) || store.Find(account.Id) is not { } latest) return;
        // A kept login is remembered for this machine only: its password goes to no machine it was not chosen for.
        var next = new Dictionary<string, string>(latest.Choices) { [asset.Id] = choice.Key };
        if (choice.Login == null) next["*"] = choice.Key;
        // Bounded: the oldest of what is no longer listed goes first only by chance; a few thousand machines is plenty.
        foreach (var extra in next.Keys.Where(k => k != "*" && k != asset.Id).Take(Math.Max(0, next.Count - 4000)).ToList()) next.Remove(extra);
        try
        {
            var saved = latest with { Choices = next };
            store.Upsert(saved);
            account = account with { Choices = next };
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException) { Status = "没有记住这个选择：" + WorkspaceViewModel.Short(e.Message); }
    }

    /// <summary>Done once the portal was left after <see cref="Dispose"/>.</summary>
    internal Task Closed { get; private set; } = Task.CompletedTask;

    public string Title => "堡垒机资产 · " + account.Name;
    public string AccountName => account.Name;
    public string Status { get => status; private set => Set(ref status, value); }
    public bool IsBusy
    {
        get => busy;
        private set { if (Set(ref busy, value)) { Raise(nameof(IsIdle)); Raise(nameof(CanGoBack)); Raise(nameof(CanGoOn)); Raise(nameof(CanSearch)); Raise(nameof(ShowNoAssets)); } }
    }
    public bool IsIdle => !busy;
    public bool IsLoggedIn { get => loggedIn; private set { if (Set(ref loggedIn, value)) { Raise(nameof(IsLoggedOut)); Raise(nameof(CanSearch)); Raise(nameof(ShowNoAssets)); } } }
    public bool IsLoggedOut => !loggedIn;
    public bool CanSearch => loggedIn && !busy;
    public string Query
    {
        get => query;
        set { if (Set(ref query, value ?? "") && IsLoggedIn) { searchDelay.Stop(); searchDelay.Start(); } }
    }
    public ObservableCollection<BastionAssetRow> Assets { get; } = new();
    /// <summary>On macOS remote desktops of the fort portal go to Windows App, a trial (alpha.29): said on the row, and
    /// explained once before the first one (<see cref="trialAgreed"/>, while the program runs).</summary>
    public bool DesktopTrial => account.Vendor == BastionVendor.Fort && ui.DesktopByWindowsApp;
    /// <summary>SSH and SFTP go to the vendor's local client as well (<see cref="OpenInClientAsync"/>).</summary>
    bool SessionsByClient => BastionVendor.SessionsByClient(account.Vendor);
    string ClientLabel => BastionVendor.ClientName(account.Vendor) is { Length: > 0 } name ? $"堡垒机的客户端（{name}）" : "堡垒机的客户端";
    public string DesktopTip => DesktopTrial
        ? "试验：让 Windows App 直接连接堡垒机的远程桌面，用一次性会话号当用户名（双击这一行也可以）"
        : $"交给{ClientLabel}打开远程桌面{(SessionsByClient ? "" : "（双击这一行也可以）")}";
    public string VncTip => $"交给{ClientLabel}打开这台机器的 VNC";
    public string SshTip => SessionsByClient ? $"交给{ClientLabel}打开 SSH；它启动的 Xshell 由 Forterm 接管时，会话在这里打开" : "在 Forterm 里打开终端（双击这一行也可以）";
    public string SftpTip => SessionsByClient ? $"交给{ClientLabel}打开 SFTP；它启动的 Xftp 由 Forterm 接管时，会话在这里打开" : "在 Forterm 里打开文件会话";
    /// <summary>The width of the buttons of a row: an account of such a portal can have all four.</summary>
    public double ActionsWidth => SessionsByClient ? 268 : 200;
    bool trialAgreed;
    internal const string TrialTitle = "Mac 上的远程桌面（试验）";
    internal const string TrialText = "堡垒机没有 Mac 版的远程桌面客户端。这是一个试验：Studio 照常向堡垒机要一个一次性会话号，然后让 Windows App 直接连接堡垒机的远程桌面端口，用会话号当用户名。这是照堡垒机 SSH 的做法猜的，不一定连得上。\n\n"
        + "Windows App 提示证书无法验证时，看清是堡垒机的地址再继续。要你输入账号时，用户名一栏应该已经填好一长串会话号（如果是空的，请记下）；密码先留空，不行再试两个英文单引号 ''。连不上时，请记下 Windows App 显示的提示。\n\n"
        + "每打开一次都会向堡垒机要一个新的会话号；会话号用过就作废。";
    /// <summary>Logged in, nothing running, and the page (or the search) has no machine.</summary>
    public bool ShowNoAssets => loggedIn && !busy && Assets.Count == 0;
    public string NoAssetsText => Query.Trim().Length > 0 ? "没有找到符合的资产" : "这个账户在堡垒机上没有可访问的资产";
    public string PageText => total == 0 ? "没有资产" : $"第 {page} / {pages} 页，共 {total} 台";
    public bool CanGoBack => page > 1 && !busy;
    public bool CanGoOn => page < pages && !busy;
    public ICommand LoginCommand { get; }
    public ICommand SearchCommand { get; }
    public ICommand PreviousCommand { get; }
    public ICommand NextCommand { get; }
    public ICommand LogoutCommand { get; }
    public ICommand RefreshCommand { get; }
    /// <summary>"目标主机凭据" of this account.</summary>
    public BastionLoginsViewModel Logins { get; }

    internal void Fail(Exception e)
    {
        IsBusy = false;
        if (disposed) return;
        if (e is FortPortalException { SignedOut: true }) LoggedOut();
        Status = e is OperationCanceledException ? "已取消" : WorkspaceViewModel.Short(e.Message);
    }

    /// <summary>The window may have closed while a question or a call was waiting: then nothing more is done.</summary>
    void StillOpen() { if (disposed) throw new OperationCanceledException(lifetime.Token); }

    async Task LoginAsync()
    {
        if (IsBusy || IsLoggedIn) return;
        // The account as it is now: a certificate trusted at an earlier login of this window, or an edit in between.
        account = store.Find(account.Id) ?? account;
        string portalUrl = account.PortalUrl;
        if (!Uri.TryCreate(account.PortalUrl, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps) { Status = "账户里的门户地址必须是 https:// 开头"; return; }
        if (account.Username.Length == 0) { Status = "请先在账户里填写用户名"; return; }
        // A tenant chooses the portal whose login page asks for "租户名称"; without one, the portal whose page has none.
        IsBusy = true;
        Status = "正在登录…";
        byte[]? seed = null;
        try
        {
            string? password = account.HasPassword ? await credentials.AccountSecretAsync(account.Id, PasswordKind, lifetime.Token) : null;
            if (password == null)
            {
                var asked = await ui.AskCredentialsAsync(new CredentialChallenge(1, false, false, $"登录堡垒机 {account.Name}（{account.Username}）", [new CredentialQuestion("堡垒机密码", false)]), lifetime.Token);
                StillOpen();
                if (asked is not [{ Length: > 0 } typed]) { Status = "没有登录"; return; }
                password = typed;
                Array.Clear(asked);
            }
            seed = account.HasSeed && await credentials.AccountSecretAsync(account.Id, SeedKind, lifetime.Token) is { } s ? Totp.DecodeBase32(s) : null;
            var parameters = account.Parameters;
            // The code is asked when the portal has been told to expect it: after the certificate, never before. Left empty,
            // the login goes on with the password alone where the tenant offers that; cancelled (null), it stops.
            async Task<string?> Code(CancellationToken ct)
            {
                if (seed != null) return Totp.Generate(seed, parameters, DateTimeOffset.UtcNow).Code;
                var asked = await ui.AskCredentialsAsync(new CredentialChallenge(1, true, false, "手机 APP 上的 6 位动态口令（不用动态口令时留空，只用用户名和密码登录）", [new CredentialQuestion("动态口令", true)]), ct);
                StillOpen();
                return asked is [var typed] ? typed : null;
            }
            string? pin = account.CertificatePin.Length > 0 ? account.CertificatePin : null;
            for (int attempt = 0; ; attempt++)
            {
                StillOpen();
                portal?.Dispose();
                portal = connect(account, uri, pin);
                portal.Questions = new PortalQuestions(this);
                try { await portal.LoginAsync(BastionKind.EffectiveTenant(account), account.Username, password, Code, lifetime.Token); break; }
                catch (FortCertificateException e) when (attempt == 0)
                {
                    bool trusted = await TrustAsync(e, portalUrl);
                    StillOpen();
                    if (!trusted) { Status = "没有信任堡垒机网页的证书，没有登录"; portal.Dispose(); portal = null; return; }
                    pin = e.Fingerprint;
                }
            }
            StillOpen();
            IsLoggedIn = true;
            Status = "已登录";
            await LoadAsync(1);
        }
        finally
        {
            if (seed != null) CryptographicOperations.ZeroMemory(seed);
            IsBusy = false;
        }
    }

    /// <summary>The portal's certificate, shown before anything is sent: the user compares the fingerprint with the one the
    /// administrator gives, and Studio keeps it with the account. A changed one is said plainly.</summary>
    async Task<bool> TrustAsync(FortCertificateException e, string portalUrl)
    {
        string fingerprint = string.Join(":", Enumerable.Range(0, e.Fingerprint.Length / 2).Select(i => e.Fingerprint.Substring(i * 2, 2).ToUpperInvariant()));
        string message = (e.Changed
                ? "堡垒机网页的证书和上次确认的不同。如果不是管理员更换了证书，可能有人在冒充堡垒机，请不要继续。\n\n"
                : "第一次连接这个堡垒机网页。请和管理员给的证书指纹核对，一致再信任；之后证书变了会拒绝连接。\n\n")
            + $"SHA-256 指纹：\n{fingerprint}\n\n签发给：{WorkspaceViewModel.Short(e.Subject)}\n有效期至：{e.NotAfter:yyyy-MM-dd}"
            + (e.Errors != System.Net.Security.SslPolicyErrors.None ? "\n（系统不认识签发它的机构，自签证书常见这样）" : "");
        if (!await ui.ConfirmAsync(e.Changed ? "证书变了" : "确认堡垒机网页的证书", message, e.Changed ? "信任新证书" : "信任这个证书", danger: e.Changed)) return false;
        if (disposed) return false;
        // Kept only for the portal it was shown for: an account edited meanwhile to another address does not get it.
        if (store.Find(account.Id) is { } saved && saved.PortalUrl == portalUrl)
        {
            store.Upsert(saved with { CertificatePin = e.Fingerprint });
            account = saved with { CertificatePin = e.Fingerprint };
        }
        return true;
    }

    /// <summary>What a portal asks while it is used. A picture captcha is always shown to the user, who reads it.</summary>
    sealed class PortalQuestions(BastionAssetsViewModel owner) : IBastionQuestions
    {
        public async Task<string?> CaptchaAsync(byte[] picture, string? notice, Func<CancellationToken, Task<byte[]>> another, CancellationToken ct)
        {
            string? typed = await owner.ui.AskCaptchaAsync(new CaptchaQuestion($"登录堡垒机 {owner.account.Name}（{owner.account.Username}）", picture, notice, another), ct);
            owner.StillOpen();
            return typed;
        }

        public async Task<string?> TextAsync(string instruction, string label, CancellationToken ct)
        {
            var asked = await owner.ui.AskCredentialsAsync(new CredentialChallenge(1, false, false, instruction, [new CredentialQuestion(label, true)]), ct);
            owner.StillOpen();
            return asked is [var typed] ? typed : null;
        }
    }

    async Task ShowAsync(int which)
    {
        if (IsBusy) return;
        searchDelay.Stop();
        if (portal == null || !IsLoggedIn) { Status = "请先登录"; return; }
        IsBusy = true;
        try { await LoadAsync(which); }
        finally { IsBusy = false; }
    }

    async Task LoadAsync(int which)
    {
        var result = await portal!.ListAsync(Query, Math.Max(1, which), PageSize, lifetime.Token);
        page = Math.Clamp(which, 1, result.Pages);
        pages = result.Pages;
        total = result.Total;
        Assets.Clear();
        foreach (var asset in result.Assets) Assets.Add(new BastionAssetRow(asset, this));
        Raise(nameof(PageText)); Raise(nameof(CanGoBack)); Raise(nameof(CanGoOn)); Raise(nameof(ShowNoAssets)); Raise(nameof(NoAssetsText));
        Status = "";
    }

    /// <summary>Asks the portal for a one-time sid and opens the session in Studio. The target's own account and password,
    /// where the portal wants them, are asked here and not kept. One at a time: a second click while one opens is ignored.</summary>
    internal async Task OpenAsync(BastionAssetRow row, bool files)
    {
        if (SessionsByClient) { await OpenInClientAsync(row, files ? BastionAccess.Sftp : BastionAccess.Ssh); return; }
        if (IsBusy) return;
        if (portal == null || !IsLoggedIn) { Status = "请先登录"; return; }
        var asset = row.Asset;
        var choice = row.Choice;
        if (choice == null) { Status = $"{asset.Name} 没有可用的账号"; return; }
        var chosen = choice.Account;
        IsBusy = true;
        Status = $"正在打开 {asset.Name}…";
        try
        {
            var ticket = await portal.OpenAsync(asset, chosen, files, (a, f, ct) => AskTargetAsync(asset, choice, a, f, ct), lifetime.Token);
            StillOpen();
            Status = $"正在连接 {asset.Name}（{(files ? "SFTP" : "SSH")}）…";
            string outcome = await open(ticket, files, asset.Name);
            if (!disposed) Status = outcome;
        }
        finally { IsBusy = false; }
    }

    /// <summary>Asks the portal for a one-time sid of a Windows machine's remote desktop, or of a machine's VNC
    /// (<paramref name="vnc"/>), and hands it to the bastion vendor's own client, as the portal's page does (an isomp://
    /// address; the client starts its remote desktop program, for VNC too). Studio shows no desktop itself. Whether that
    /// client is on this computer is asked first, before anything is sent. On macOS (<see cref="DesktopTrial"/>, alpha.29)
    /// a remote desktop goes to Windows App instead, as a trial explained once before anything is sent; VNC does not.</summary>
    internal Task OpenDesktopAsync(BastionAssetRow row, bool vnc = false) => OpenInClientAsync(row, vnc ? BastionAccess.Vnc : BastionAccess.Desktop);

    /// <summary>The same for SSH and SFTP of a vendor whose page hands them to its client too
    /// (<see cref="BastionVendor.SessionsByClient"/>): that client starts Xshell or Xftp, which can be Forterm's own.</summary>
    async Task OpenInClientAsync(BastionAssetRow row, BastionAccess access)
    {
        bool vnc = access == BastionAccess.Vnc, session = access is BastionAccess.Ssh or BastionAccess.Sftp;
        if (IsBusy) return;
        if (portal == null || !IsLoggedIn) { Status = "请先登录"; return; }
        var asset = row.Asset;
        var choice = row.Choice;
        if (choice == null) { Status = $"{asset.Name} 没有可用的账号"; return; }
        if ((session ? ui.SessionClientMissing(access == BastionAccess.Sftp, account.Vendor) : ui.DesktopClientMissing(vnc, account.Vendor)) is { } missing) { Status = missing; return; }
        bool trial = access == BastionAccess.Desktop && DesktopTrial;
        IsBusy = true;
        // Spaced as a Latin word is.
        string what = access switch { BastionAccess.Ssh => " SSH ", BastionAccess.Sftp => " SFTP ", BastionAccess.Vnc => " VNC ", _ => "远程桌面" };
        try
        {
            // Explained before the first one, and nothing is asked of the portal unless the user goes on.
            if (trial && !trialAgreed)
            {
                bool agreed = await ui.ConfirmAsync(TrialTitle, TrialText, "打开", danger: false);
                StillOpen();
                if (!agreed) { Status = $"没有打开 {asset.Name} 的远程桌面"; return; }
                trialAgreed = true;
                if (portal == null || !IsLoggedIn) { Status = "请先登录"; return; }
            }
            Status = $"正在打开 {asset.Name} 的{what.TrimEnd()}…";
            int locks = AppLock.Locks;
            Func<FortAccount, bool, CancellationToken, Task<FortCredentials?>> ask = (a, f, ct) => AskTargetAsync(asset, choice, a, f, ct, vnc);
            var desktop = session ? await portal.OpenByClientAsync(asset, choice.Account, access == BastionAccess.Sftp, ask, lifetime.Token)
                : vnc ? await portal.OpenVncAsync(asset, choice.Account, ui.ScreenSize(), ask, lifetime.Token)
                : await portal.OpenDesktopAsync(asset, choice.Account, ui.ScreenSize(), ask, lifetime.Token);
            StillOpen();
            // Locked meanwhile: nothing is started behind the lock screen (the sid is used once; open it again).
            if (AppLock.IsLocked || AppLock.Locks != locks) { Status = $"锁屏了，{asset.Name} 的{what}没有打开（请重新打开）"; return; }
            if (trial)
            {
                string? failedApp = desktop.WindowsAppAddress is { } address ? await ui.StartWindowsAppAsync(address) : "堡垒机给的地址（IPv6 或带特殊字符）在试验版里不交给 Windows App";
                if (!disposed) Status = failedApp == null ? $"已让 Windows App 打开 {asset.Name} 的远程桌面（试验）：用户名是会话号；要密码时先留空，不行再试两个英文单引号 ''" : "没能交给 Windows App：" + failedApp;
                return;
            }
            string? failed = await ui.StartDesktopClientAsync(desktop.ClientAddress, account.Vendor);
            if (!disposed) Status = failed != null ? "没能启动堡垒机客户端：" + failed
                : $"已交给堡垒机客户端打开 {asset.Name} 的{what.TrimEnd()}" + (session ? $"（它启动的 {(access == BastionAccess.Sftp ? "Xftp" : "Xshell")} 由 Forterm 接管时，会话在这里打开）" : "");
        }
        finally { IsBusy = false; }
    }

    /// <summary>The target's own account and password, where the portal wants them: a kept login of "目标主机凭据" for the
    /// <c>$user</c> account or a matching preset account without a kept portal password, otherwise asked; never kept. For VNC
    /// (<paramref name="vnc"/>) the account may be left empty, as the page's question allows (it wants the password only).</summary>
    async Task<FortCredentials?> AskTargetAsync(FortAsset asset, BastionChoice choice, FortAccount account, bool fixedName, CancellationToken ct, bool vnc = false)
    {
        string target = $"{asset.Name}（{asset.Ip}）";
        // A kept login: its password from the credential store, nothing asked.
        if (choice.Login is { } chosenLogin)
        {
            var currentLogins = (store.Find(this.account.Id) ?? this.account).Logins;
            // As it is now: edited meanwhile, its new user goes with its password (or must still match a preset account); removed, nothing kept is sent.
            if (currentLogins.FirstOrDefault(l => l.Id == chosenLogin.Id) is { } login)
            {
                if (fixedName && !PresetMatches(account, login.User))
                {
                    target += $"（凭据“{login.Label}”的用户名与账号 {account.Name} 不一致）";
                }
                else
                {
                    string? kept = await credentials.AccountSecretAsync(login.Id, BastionLogin.SecretKind, ct);
                    StillOpen();
                    if (kept is { Length: > 0 }) return new FortCredentials(fixedName ? account.Name : login.User, kept);
                    target += $"（凭据“{login.Label}”的密码不在系统凭据中）";
                }
            }
            else target += $"（凭据“{chosenLogin.Label}”已删除）";
        }
        var asked = fixedName
            ? await ui.AskCredentialsAsync(new CredentialChallenge(1, false, false, $"{target}的账号 {account.Name} 需要填写密码", [new CredentialQuestion("密码", false)]), ct)
            : await ui.AskCredentialsAsync(new CredentialChallenge(1, false, false, vnc ? $"{target}的 VNC 账号和密码（账号可以不填）" : $"{target}的账号和密码", [new CredentialQuestion("账号", true), new CredentialQuestion("密码", false)]), ct);
        StillOpen();
        try
        {
            return (fixedName, asked) switch
            {
                (true, [{ Length: > 0 } p]) => new FortCredentials(account.Name, p),
                (false, [{ Length: > 0 } u, { Length: > 0 } p]) when !vnc => new FortCredentials(u.Trim(), p),
                (false, [{ } u, { Length: > 0 } p]) when vnc => new FortCredentials(u.Trim(), p),
                (_, null) => null,
                _ => throw new FortPortalException(fixedName || vnc ? "密码不能为空" : "账号和密码都不能为空"),
            };
        }
        finally { if (asked != null) Array.Clear(asked); }
    }

    async Task LogoutAsync()
    {
        if (IsBusy) return;
        IsBusy = true;
        try
        {
            if (portal is { } p) await p.LogoutAsync(lifetime.Token);
            portal?.Dispose();
            portal = null;
            LoggedOut();
            Status = "已退出登录";
        }
        finally { IsBusy = false; }
    }

    void LoggedOut()
    {
        IsLoggedIn = false;
        Assets.Clear();
        total = 0; page = pages = 1;
        Raise(nameof(PageText)); Raise(nameof(CanGoBack)); Raise(nameof(CanGoOn)); Raise(nameof(ShowNoAssets));
    }

    /// <summary>The window closed: what is running stops, and a login that exists (or comes about while it stops) is left.</summary>
    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        searchDelay.Stop();
        lifetime.Cancel();
        LoggedOut();
        if (portal is { } p)
        {
            portal = null;
            Closed = Task.Run(async () =>
            {
                try
                {
                    using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(15));
                    await p.LogoutAsync(limit.Token);
                }
                catch (Exception) { }
                finally { p.Dispose(); }
            });
        }
    }
}
