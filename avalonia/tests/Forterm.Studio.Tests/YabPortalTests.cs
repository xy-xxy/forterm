#pragma warning disable xUnit1051
using System.Net;
using System.Net.Security;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Forterm.Studio.Library;
using Forterm.Studio.Services;
using Forterm.Studio.Services.Bastion;
using Forterm.Studio.ViewModels;
using Forterm.Studio.Views;
using Xunit;

namespace Forterm.Studio.Tests;

/// <summary>Tests for the Yab (<c>/3.0/</c>) cloud bastion portal (<see cref="YabCrypto"/>, <see cref="YabPortal"/>,
/// <see cref="BastionKind.Yab"/>, and <c>ssodb://</c> desktop hand-off). All network calls bind 127.0.0.1 only.</summary>
public sealed class YabPortalTests
{
    const string User = "synthetic-user", Password = "synthetic-password", TargetPassword = "synthetic-target";
    const string Alphabet = "ABCDEFGHJKMNPQRSTWXYZabcdefhijkmnprstwxyz2345678";

    static async Task Pump(Func<bool> until, int seconds = 15)
    {
        var end = DateTime.UtcNow + TimeSpan.FromSeconds(seconds);
        while (DateTime.UtcNow < end && !until()) { Dispatcher.UIThread.RunJobs(); await Task.Delay(20); }
        Dispatcher.UIThread.RunJobs();
    }

    static Task<string?> NoCode(CancellationToken _) => Task.FromResult<string?>(null);
    static Task<FortCredentials?> NoQuestion(FortAccount a, bool _, CancellationToken __) =>
        throw new Xunit.Sdk.XunitException("不应弹出凭据询问：" + a.Name);

    static void AssertCleanStats(JsonElement stats)
    {
        Assert.Empty(stats.GetProperty("badHeaders").EnumerateArray());
        Assert.Empty(stats.GetProperty("badEncryption").EnumerateArray());
    }

    static (string RawJson, JsonElement Payload, string DecryptedRdp) DecryptSsodb(string address)
    {
        Assert.StartsWith("ssodb://", address, StringComparison.Ordinal);
        Assert.Null(BastionVendor.ValidateDesktopAddress(BastionVendor.Yab, address));
        string rawJson = YabCrypto.Decrypt(address["ssodb://".Length..], YabCrypto.DefaultKey);
        Assert.DoesNotContain("\\u002", rawJson, StringComparison.OrdinalIgnoreCase);
        using var doc = JsonDocument.Parse(rawJson);
        var payload = doc.RootElement.Clone();
        string? rdp = payload.GetProperty("rdp").GetString();
        Assert.False(string.IsNullOrEmpty(rdp));
        string decryptedRdp = YabCrypto.Decrypt(rdp!);
        Assert.False(string.IsNullOrEmpty(decryptedRdp));
        return (rawJson, payload, decryptedRdp);
    }

    [Fact]
    public void CryptoDeterministicVectorsRoundTripAndTamperRejection()
    {
        Assert.Equal("EkLWDIjRJlC1lB9s", YabCrypto.DefaultKey);
        Assert.Equal(16, Encoding.UTF8.GetByteCount(YabCrypto.DefaultKey));

        Assert.Equal("", YabCrypto.RandomString(0));
        string rand = YabCrypto.RandomString();
        Assert.Equal(16, rand.Length);
        Assert.All(YabCrypto.RandomString(128), c => Assert.Contains(c, Alphabet));

        const string Iv = "AbCdEfGh2345678m";
        // Short password (< 16 bytes -> 1 AES block -> 24 Base64 chars + 16 IV chars = 40 chars).
        string encShort = YabCrypto.Encrypt("abc", YabCrypto.DefaultKey, Iv);
        Assert.Equal(40, encShort.Length);
        Assert.Equal("AbCdEfGh", encShort[..8]);
        Assert.Equal("2345678m", encShort[16..24]);
        using (var aes = Aes.Create())
        {
            aes.Key = Encoding.UTF8.GetBytes(YabCrypto.DefaultKey);
            string expectedB64 = Convert.ToBase64String(aes.EncryptCbc("abc"u8, Encoding.ASCII.GetBytes(Iv), PaddingMode.PKCS7));
            Assert.Equal(string.Concat(Iv.AsSpan(0, 8), expectedB64.AsSpan(0, 8), Iv.AsSpan(8, 8), expectedB64.AsSpan(8)), encShort);
        }
        Assert.Equal("abc", YabCrypto.Decrypt(encShort, YabCrypto.DefaultKey));

        // {"c":{},"b":{}} is 15 bytes -> PKCS7 pads to 16 bytes -> exact 40 chars.
        const string EmptyEnvelope = "{\"c\":{},\"b\":{}}";
        string encEnvelope = YabCrypto.Encrypt(EmptyEnvelope, YabCrypto.DefaultKey, Iv);
        Assert.Equal(40, encEnvelope.Length);
        Assert.Equal(EmptyEnvelope, YabCrypto.Decrypt(encEnvelope, YabCrypto.DefaultKey));

        // UTF-8 Chinese round-trip with DefaultKey and a session key.
        const string SessionKey = "S3ss10nK3y_16Byt";
        foreach (string sample in new[] { "", "synthetic-password", "  leading-and-trailing-spaces  ", "云堡垒机·中文资产名称与特殊字符!@#$%^&*()_+-=[]{}|;':\",./<>?" })
        {
            string c1 = YabCrypto.Encrypt(sample);
            Assert.Equal(sample, YabCrypto.Decrypt(c1));
            string c2 = YabCrypto.Encrypt(sample, SessionKey);
            Assert.Equal(sample, YabCrypto.Decrypt(c2, SessionKey));
        }

        // Tampered, malformed, control/space-IV, or too-short ciphertexts always throw CryptographicException or FormatException.
        char flipped = encShort[^2] == 'A' ? 'B' : 'A';
        string tampered = encShort[..^2] + flipped + encShort[^1];
        string spaceIvCipher = "AbCd fGh" + encShort[8..16] + "2345678m" + encShort[24..];
        string ctrlIvCipher = "AbCd\nfGh" + encShort[8..16] + "2345678m" + encShort[24..];
        string[] badCiphers =
        [
            null!,
            "",
            "too-short",
            new string('A', 23),
            new string('A', 24),
            "AbCdEfGh!@#$%^&*2345678mAAAAAAAAAAAAAAAA",
            "中文初始向量AbAAAAAAAA2345678mAAAAAAAAAAAAAAAA",
            "AbCdEfGh        2345678m                ",
            spaceIvCipher,
            ctrlIvCipher,
            tampered,
        ];
        foreach (string bad in badCiphers)
        {
            var ex = Record.Exception(() => YabCrypto.Decrypt(bad, YabCrypto.DefaultKey));
            Assert.NotNull(ex);
            Assert.True(ex is CryptographicException or FormatException, $"Unexpected {ex.GetType().Name} for cipher.");
        }
        // Decrypting with wrong 16-byte key also fails cleanly.
        var wrongKeyEx = Record.Exception(() => YabCrypto.Decrypt(encShort, SessionKey));
        Assert.NotNull(wrongKeyEx);
        Assert.True(wrongKeyEx is CryptographicException or FormatException);

        Assert.Throws<ArgumentException>(() => YabCrypto.Encrypt("abc", "short-key"));
        Assert.Throws<ArgumentException>(() => YabCrypto.Encrypt("abc", YabCrypto.DefaultKey, "short-iv"));
        Assert.Throws<ArgumentException>(() => YabCrypto.Encrypt("abc", YabCrypto.DefaultKey, "中文初始向量1234567890"));
        Assert.Throws<ArgumentException>(() => YabCrypto.Encrypt("abc", YabCrypto.DefaultKey, "AbCd fGh2345678m"));
        Assert.Throws<ArgumentException>(() => YabCrypto.Encrypt("abc", YabCrypto.DefaultKey, "AbCd\nfGh2345678m"));

        // Nonce: 64-char lower-case SHA-256 hex of random16 + timestampMs.
        const long Ts = 1733390000123L;
        string nonce = YabCrypto.Nonce(Iv, Ts);
        string expectedNonce = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes("AbCdEfGh2345678m1733390000123")));
        Assert.Equal(64, nonce.Length);
        Assert.Equal(expectedNonce, nonce);
        Assert.All(nonce, c => Assert.True(c is (>= '0' and <= '9') or (>= 'a' and <= 'f')));
    }

    [AvaloniaFact]
    public async Task VendorAllowListAndAccountFormSupportYabKind()
    {
        Assert.True(BastionVendor.IsKnown(BastionVendor.Yab));
        Assert.Equal("ssotool", BastionVendor.ClientName(BastionVendor.Yab));
        var spec = BastionVendor.DesktopClient(BastionVendor.Yab)!;
        Assert.Equal(("ssotool", "ssodb", 8192, @"ssodb\shell\open\command"),
            (spec.ClientName, spec.Scheme, spec.MaxAddressLength, spec.WindowsRegistrySubKey));

        string validAddr = "ssodb://" + YabCrypto.Encrypt("{\"yxzIp\":\"127.0.0.1\",\"webPort\":\"443\",\"action\":\"rdp\",\"rdp\":\"tok\"}");
        Assert.Null(BastionVendor.ValidateDesktopAddress(BastionVendor.Yab, validAddr));

        const string Secret = "SECRET_SSODB_PAYLOAD_TOKEN_123456";
        string[] invalidAddrs =
        [
            "",
            "ssodb://short",
            $"isomp://{Secret}",
            $"rdp://{Secret}",
            $"ssodb://{Secret}\n",
            $"ssodb://{Secret}\0",
            $"ssodb://{Secret} spaces",
            "ssodb://" + new string('A', 8192),
        ];
        var ui = new DialogInteraction(() => null);
        foreach (string bad in invalidAddrs)
        {
            string? reason = BastionVendor.ValidateDesktopAddress(BastionVendor.Yab, bad);
            Assert.Equal("地址不是 ssodb://", reason);
            Assert.DoesNotContain(Secret, reason!);
            string? startReason = await ui.StartDesktopClientAsync(bad, BastionVendor.Yab);
            Assert.Equal("地址不是 ssodb://", startReason);
            Assert.DoesNotContain(Secret, startReason!);
        }
        if (OperatingSystem.IsMacOS())
            Assert.Equal("Mac 上还不能打开远程桌面：远程桌面要交给堡垒机的客户端（ssotool）打开，只能在 Windows 上用",
                ui.DesktopClientMissing(vnc: false, BastionVendor.Yab));

        using var h = new StudioHarness();
        var store = new AccountStore(h.Data);
        using var accounts = new AccountsViewModel(store, h.Credentials, h.Interaction, startTimer: false);
        accounts.AddCommand.Execute(null);
        accounts.EditName = "合成云堡垒机";
        accounts.EditUrl = "https://127.0.0.1:18443/";
        accounts.EditUser = User;
        accounts.EditKind = BastionKind.Sangfor;
        accounts.EditUseTenant = true;
        accounts.EditTenant = "ignored-tenant";
        accounts.EditKind = BastionKind.Yab;
        Assert.False(accounts.EditSupportsTenant);
        Assert.False(accounts.EditUseTenant);
        Assert.False(accounts.EditNeedsTenant);
        Assert.Equal("支持列出和搜索资产，远程桌面（RDP）交给单点登录工具（ssotool，Windows；请先在网页「Web运维配置」将 RDP 设为 MSTSC）。", BastionKind.Yab.Hint);
        Assert.Equal(BastionKind.Yab.Hint, accounts.EditKindHint);
        Assert.Equal("云安宝（云匣子）", BastionKind.Yab.Label);
        accounts.SaveCommand.Execute(null);
        await Pump(() => !accounts.IsEditing);

        var saved = Assert.Single(store.Accounts);
        Assert.Equal(BastionVendor.Yab, saved.Vendor);
        Assert.Equal("", saved.TenantName);
        Assert.Same(BastionKind.Yab, BastionKind.Of(saved));
        Assert.Equal(BastionKind.Yab.Label, accounts.SelectedKind);

        var reloaded = new AccountStore(h.Data);
        Assert.Same(BastionKind.Yab, BastionKind.Of(Assert.Single(reloaded.Accounts)));
    }

    [AvaloniaFact]
    public async Task EndToEndLoginPinningPagingSearchThreeAccountModesAndLogout()
    {
        using var yab = LoopbackFixture.Yab();
        using var h = new StudioHarness(new ScriptedInteraction(
            [TargetPassword],
            ["manual-admin", TargetPassword]));
        // Even with DesktopByWindowsApp true on Mac, Yab must use ssotool (not the Fort-only Windows App trial).
        h.Interaction.DesktopByWindowsApp = true;

        var account = new BastionAccount
        {
            Vendor = BastionVendor.Yab,
            Name = "云堡垒机回环",
            PortalUrl = $"https://127.0.0.1:{yab.Port}/",
            Username = User,
            HasPassword = true,
        };
        await h.Credentials.SaveAccountSecretAsync(account.Id, "password", Password, CancellationToken.None);
        h.Model.Accounts.Upsert(account);

        var window = new MainWindow { Width = 1280, Height = 760, DataContext = h.Model };
        window.Show();
        void Settle() { for (int i = 0; i < 3; i++) { window.UpdateLayout(); Dispatcher.UIThread.RunJobs(); } }
        try
        {
            h.Model.Home.ShowBastions();
            Settle();
            var hub = h.Model.Bastions;
            var item = Assert.Single(hub.Items);
            Assert.Equal(BastionKind.Yab.Label, item.Kind);
            Assert.False(item.NeedsTenant);
            Assert.Equal("无", item.Tenant);

            var assets = hub.Current!;
            Assert.False(assets.DesktopTrial);
            Assert.Equal("交给堡垒机的客户端（ssotool）打开远程桌面（双击这一行也可以）", assets.DesktopTip);

            // Login + first-use certificate confirmation and pinning.
            assets.LoginCommand.Execute(null);
            await Pump(() => (assets.IsLoggedIn && assets.Assets.Count > 0 || !assets.IsLoggedIn && assets.Status.Length > 0 && assets.Status != "正在登录…") && !assets.IsBusy);
            Assert.True(assets.IsLoggedIn, assets.Status);
            Assert.Single(h.Interaction.Confirms, c => c.StartsWith("确认堡垒机网页的证书：", StringComparison.Ordinal));
            Assert.Equal(yab.Fingerprint, h.Model.Accounts.Find(account.Id)!.CertificatePin);

            // Page 1 (20 RDP rows): verify rendered button ToolTip names ssotool and no Mac "试验" badge appears.
            Assert.Equal(20, assets.Assets.Count);
            Assert.Equal("第 1 / 2 页，共 23 台", assets.PageText);
            Settle();
            var visibleButtons = window.GetVisualDescendants().OfType<Button>()
                .Where(b => b.IsEffectivelyVisible && b.DataContext is BastionAssetRow).ToList();
            Assert.NotEmpty(visibleButtons);
            Assert.All(visibleButtons, b => Assert.Equal("远程桌面", b.Content as string));
            Assert.Equal("交给堡垒机的客户端（ssotool）打开远程桌面（双击这一行也可以）", ToolTip.GetTip(visibleButtons[0]));
            Assert.DoesNotContain(window.GetVisualDescendants().OfType<Border>(),
                b => AutomationProperties.GetName(b) == "试验" && b.IsEffectivelyVisible);

            // Page 2 (3 rows: synthetic-rdp-21 + synthetic-ssh-22..23).
            assets.NextCommand.Execute(null);
            await Pump(() => assets.PageText == "第 2 / 2 页，共 23 台" && !assets.IsBusy);
            Assert.Equal(3, assets.Assets.Count);
            var rdp21 = assets.Assets.Single(r => r.Name == "synthetic-rdp-21");
            Assert.True(rdp21.IsDesktop);
            Assert.False(rdp21.IsTerminal);
            var ssh22 = assets.Assets.Single(r => r.Name == "synthetic-ssh-22");
            Assert.Equal("SSH", ssh22.TypeName);
            Assert.Equal((false, false, false, false), (ssh22.CanSsh, ssh22.CanSftp, ssh22.IsDesktop, ssh22.OffersVnc));
            Assert.False(ssh22.OpenCommand.CanExecute(null));

            // Search for synthetic-rdp-05.
            assets.Query = "synthetic-rdp-05";
            assets.SearchCommand.Execute(null);
            await Pump(() => assets.Assets.Count == 1 && !assets.IsBusy);
            var row = Assert.Single(assets.Assets);
            Assert.Equal("synthetic-rdp-05", row.Name);

            // Add a kept target login ("目标主机凭据") for [Empty].
            assets.Logins.AddCommand.Execute(null);
            assets.Logins.EditName = "运维预设";
            assets.Logins.EditUser = "kept-admin";
            assets.Logins.EditPassword = TargetPassword;
            assets.Logins.SaveCommand.Execute(null);
            await Pump(() => !assets.Logins.IsEditing);
            Dispatcher.UIThread.RunJobs();
            assets.Update(h.Model.Accounts.Find(account.Id)!);
            var kept = Assert.Single(h.Model.Accounts.Find(account.Id)!.Logins);
            Assert.Equal(["account:OpsPreset", "account:AutoAdmin", "login:" + kept.Id, "ask"], row.Choices.Select(c => c.Key));

            // 1. AutoAdmin: direct open without prompting.
            row.Choice = row.Choices.Single(c => c.Key == "account:AutoAdmin");
            row.DesktopCommand.Execute(null);
            await Pump(() => h.Interaction.VendorDesktopsStarted.Count == 1 && !assets.IsBusy);
            Assert.Empty(h.Interaction.Challenges);
            Assert.Equal("已交给堡垒机客户端打开 synthetic-rdp-05 的远程桌面", assets.Status);

            // 2. OpsPreset: 912 asks only for the password (account name fixed).
            row.Choice = row.Choices.Single(c => c.Key == "account:OpsPreset");
            row.DesktopCommand.Execute(null);
            await Pump(() => h.Interaction.VendorDesktopsStarted.Count == 2 && !assets.IsBusy);
            var presetChallenge = Assert.Single(h.Interaction.Challenges);
            Assert.Equal(["密码"], presetChallenge.Questions.Select(q => q.Text));
            Assert.Contains("OpsPreset", presetChallenge.Instruction, StringComparison.Ordinal);

            // 3. [Empty] with kept target login: uses stored user + password without prompting.
            row.Choice = row.Choices.Single(c => c.Key == "login:" + kept.Id);
            row.DesktopCommand.Execute(null);
            await Pump(() => h.Interaction.VendorDesktopsStarted.Count == 3 && !assets.IsBusy);
            Assert.Single(h.Interaction.Challenges);

            // 4. [Empty] ("ask"): asks both target account and password.
            row.Choice = row.Choices.Single(c => c.Key == "ask");
            row.DesktopCommand.Execute(null);
            await Pump(() => h.Interaction.VendorDesktopsStarted.Count == 4 && !assets.IsBusy);
            Assert.Equal(2, h.Interaction.Challenges.Count);
            Assert.Equal(["账号", "密码"], h.Interaction.Challenges[1].Questions.Select(q => q.Text));

            Assert.Empty(h.Interaction.WindowsAppStarted);
            foreach (var (vendor, address) in h.Interaction.VendorDesktopsStarted)
            {
                Assert.Equal(BastionVendor.Yab, vendor);
                var (_, payload, _) = DecryptSsodb(address);
                Assert.Equal("127.0.0.1", payload.GetProperty("yxzIp").GetString());
                Assert.Equal(yab.Port.ToString(System.Globalization.CultureInfo.InvariantCulture), payload.GetProperty("webPort").GetString());
                Assert.Equal("rdp", payload.GetProperty("action").GetString());
            }

            // Logout and verify fixture stats.
            assets.LogoutCommand.Execute(null);
            await Pump(() => !assets.IsLoggedIn && !assets.IsBusy);
            Assert.Equal("已退出登录", assets.Status);

            var stats = yab.Stats();
            AssertCleanStats(stats);
            Assert.Equal(1, stats.GetProperty("logins").GetInt32());
            Assert.Equal(1, stats.GetProperty("logouts").GetInt32());
            Assert.Contains("synthetic-rdp-05", stats.GetProperty("searches").EnumerateArray().Select(s => s.GetString()));
            Assert.Equal(4, stats.GetProperty("opened").GetArrayLength());
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public async Task RefusedUnpinnedOrChangedCertificatesNeverSendLoginCredentials()
    {
        using var yab = LoopbackFixture.Yab();
        using var h = new StudioHarness();
        h.Interaction.ConfirmAnswer = false;

        // 1. First-use unpinned certificate refused.
        var unpinned = new BastionAccount
        {
            Vendor = BastionVendor.Yab,
            Name = "首次证书拒绝",
            PortalUrl = $"https://127.0.0.1:{yab.Port}/",
            Username = User,
            HasPassword = true,
        };
        await h.Credentials.SaveAccountSecretAsync(unpinned.Id, "password", Password, CancellationToken.None);
        h.Model.Accounts.Upsert(unpinned);

        using (var assets1 = new BastionAssetsViewModel(unpinned, h.Model.Accounts, h.Credentials, h.Interaction,
                   (_, _, title) => Task.FromResult("已打开 " + title)))
        {
            assets1.LoginCommand.Execute(null);
            await Pump(() => !assets1.IsBusy && assets1.Status.Contains("没有信任", StringComparison.Ordinal));
            Assert.False(assets1.IsLoggedIn);
            Assert.Contains(h.Interaction.Confirms, c => c.StartsWith("确认堡垒机网页的证书：", StringComparison.Ordinal));
            Assert.Equal("", h.Model.Accounts.Find(unpinned.Id)!.CertificatePin);
        }

        // 2. Changed certificate fingerprint refused.
        string oldPin = new('a', 64);
        var changed = new BastionAccount
        {
            Vendor = BastionVendor.Yab,
            Name = "证书变更拒绝",
            PortalUrl = $"https://127.0.0.1:{yab.Port}/",
            Username = User,
            HasPassword = true,
            CertificatePin = oldPin,
        };
        await h.Credentials.SaveAccountSecretAsync(changed.Id, "password", Password, CancellationToken.None);
        h.Model.Accounts.Upsert(changed);

        using (var assets2 = new BastionAssetsViewModel(changed, h.Model.Accounts, h.Credentials, h.Interaction,
                   (_, _, title) => Task.FromResult("已打开 " + title)))
        {
            assets2.LoginCommand.Execute(null);
            await Pump(() => !assets2.IsBusy && assets2.Status.Contains("没有信任", StringComparison.Ordinal));
            Assert.False(assets2.IsLoggedIn);
            Assert.Contains(h.Interaction.Confirms, c => c.StartsWith("证书变了：", StringComparison.Ordinal) && c.Contains("可能有人在冒充堡垒机", StringComparison.Ordinal));
            Assert.Equal(oldPin, h.Model.Accounts.Find(changed.Id)!.CertificatePin);
        }

        var stats = yab.Stats();
        AssertCleanStats(stats);
        Assert.Equal(0, stats.GetProperty("logins").GetInt32());
        Assert.DoesNotContain(stats.GetProperty("calls").EnumerateArray().Select(c => c.GetString()!),
            c => c.Contains("/3.0/authService/login", StringComparison.Ordinal));
    }

    [Fact]
    public async Task WebOpsNotSetToMstscStopsBeforeAskingPasswordOrOpeningResource()
    {
        using var yab = LoopbackFixture.Yab(new Dictionary<string, string> { ["YAB_RDP_METHOD"] = "1" });
        using var portal = new YabPortal(new Uri($"https://127.0.0.1:{yab.Port}/"), yab.Fingerprint);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await portal.LoginAsync("", User, Password, NoCode, cts.Token);
        var asset = (await portal.ListAsync("synthetic-rdp-01", 1, 10, cts.Token)).Assets.Single();

        foreach (var acc in asset.Accounts)
        {
            var ex = await Assert.ThrowsAsync<FortPortalException>(() =>
                portal.OpenDesktopAsync(asset, acc, "1600*900", NoQuestion, cts.Token));
            Assert.Equal("请先在堡垒机网页「主机运维 → Web运维配置」中将 RDP 运维方式改为 MSTSC", ex.Message);
        }

        var stats = yab.Stats();
        AssertCleanStats(stats);
        var calls = stats.GetProperty("calls").EnumerateArray().Select(c => c.GetString()!).ToList();
        Assert.DoesNotContain(calls, c => c.Contains("loginResource", StringComparison.Ordinal));
        Assert.Empty(stats.GetProperty("opened").EnumerateArray());
    }

    [Fact]
    public async Task PlaintextPortalModeAndTargetUserValidationWorkCorrectly()
    {
        using var yab = LoopbackFixture.Yab(new Dictionary<string, string> { ["YAB_ENCRYPT"] = "0" });
        using var portal = new YabPortal(new Uri($"https://127.0.0.1:{yab.Port}/"), yab.Fingerprint);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));

        await portal.LoginAsync("", User, Password, NoCode, cts.Token);
        var page = await portal.ListAsync("synthetic-rdp-02", 1, 20, cts.Token);
        var asset = Assert.Single(page.Assets);
        var emptyAcc = asset.Accounts.Single(a => a.Name == "[Empty]");

        // Overlong or control-character target accounts are rejected locally before submitting credentials.
        foreach (string badUser in new[] { "admin\nroot", "admin\0", new string('u', 129) })
        {
            var badEx = await Assert.ThrowsAsync<FortPortalException>(() =>
                portal.OpenDesktopAsync(asset, emptyAcc, "1920*1080",
                    (_, _, _) => Task.FromResult<FortCredentials?>(new(badUser, TargetPassword)), cts.Token));
            Assert.Equal("目标主机的账号过长或包含无效字符", badEx.Message);
        }
        // Whitespace-only password is NOT trimmed to empty; it is sent verbatim (and rejected by fixture as wrong password, not "密码不能为空").
        var spacePwdEx = await Assert.ThrowsAsync<FortPortalException>(() =>
            portal.OpenDesktopAsync(asset, emptyAcc, "1920*1080",
                (_, _, _) => Task.FromResult<FortCredentials?>(new("ops", "   ")), cts.Token));
        Assert.NotEqual("密码不能为空", spacePwdEx.Message);

        var autoDesk = await portal.OpenDesktopAsync(asset, asset.Accounts.Single(a => a.Name == "AutoAdmin"), "1920*1080", NoQuestion, cts.Token);
        var presetDesk = await portal.OpenDesktopAsync(asset, asset.Accounts.Single(a => a.Name == "OpsPreset"), "1920*1080",
            (_, fixedName, _) => { Assert.True(fixedName); return Task.FromResult<FortCredentials?>(new("OpsPreset", TargetPassword)); }, cts.Token);

        foreach (var d in new[] { autoDesk, presetDesk })
        {
            var (_, payload, _) = DecryptSsodb(d.ClientAddress);
            Assert.Equal("127.0.0.1", payload.GetProperty("yxzIp").GetString());
            Assert.Equal("rdp", payload.GetProperty("action").GetString());
        }

        await portal.LogoutAsync(cts.Token);
        var stats = yab.Stats();
        AssertCleanStats(stats);
        Assert.Equal(1, stats.GetProperty("logins").GetInt32());
        Assert.Equal(1, stats.GetProperty("logouts").GetInt32());
        Assert.Equal(2, stats.GetProperty("opened").GetArrayLength());
    }

    [Theory]
    [InlineData("vcode", "图形验证码", false, false)]
    [InlineData("need-verify", "图形验证码", false, false)]
    [InlineData("edit-pwd", "先修改密码", true, false)]
    [InlineData("cookie-only-edit-pwd", "先修改密码", true, false)]
    [InlineData("bind-token", "绑定动态口令", true, false)]
    [InlineData("post-login-config", "HTTP 500", true, false)]
    [InlineData("advise-token", null, false, true)]
    public async Task LoginRefusalsAdviseTokenAndHalfLoginLogoutCleanup(string failMode, string? expectedError, bool mustLogoutHalfSession, bool succeeds)
    {
        using var yab = LoopbackFixture.Yab(new Dictionary<string, string> { ["YAB_FAIL"] = failMode });
        using var portal = new YabPortal(new Uri($"https://127.0.0.1:{yab.Port}/"), yab.Fingerprint);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));

        if (succeeds)
        {
            await portal.LoginAsync("", User, Password, NoCode, cts.Token);
            Assert.True(portal.IsSignedIn);
            var page = await portal.ListAsync("", 1, 20, cts.Token);
            Assert.Equal(23, page.Total);
            await portal.LogoutAsync(cts.Token);
            var okStats = yab.Stats();
            AssertCleanStats(okStats);
            Assert.Equal(1, okStats.GetProperty("logouts").GetInt32());
            return;
        }

        var ex = await Assert.ThrowsAsync<FortPortalException>(() => portal.LoginAsync("", User, Password, NoCode, cts.Token));
        Assert.Contains(expectedError!, ex.Message, StringComparison.Ordinal);
        Assert.False(portal.IsSignedIn);

        var stats = yab.Stats();
        AssertCleanStats(stats);
        Assert.Equal(mustLogoutHalfSession ? 1 : 0, stats.GetProperty("logouts").GetInt32());
    }

    [Theory]
    [InlineData("double-auth", "双人授权审批")]
    [InlineData("no-rdp-client", "没有返回远程桌面客户端参数")]
    public async Task DesktopRefusalsReportClearChineseMessages(string failMode, string expectedError)
    {
        using var yab = LoopbackFixture.Yab(new Dictionary<string, string> { ["YAB_FAIL"] = failMode });
        using var portal = new YabPortal(new Uri($"https://127.0.0.1:{yab.Port}/"), yab.Fingerprint);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));

        await portal.LoginAsync("", User, Password, NoCode, cts.Token);
        var asset = (await portal.ListAsync("synthetic-rdp-01", 1, 10, cts.Token)).Assets.Single();
        var ex = await Assert.ThrowsAsync<FortPortalException>(() =>
            portal.OpenDesktopAsync(asset, asset.Accounts.Single(a => a.Name == "AutoAdmin"), "1600*900", NoQuestion, cts.Token));
        Assert.Contains(expectedError, ex.Message, StringComparison.Ordinal);
        AssertCleanStats(yab.Stats());
    }

    [AvaloniaFact]
    public async Task SessionExpirationHttp401AndCode1000AutomaticallySignOutViewModel()
    {
        foreach (string expireCommand in new[] { "expire-http", "expire-code" })
        {
            using var yab = LoopbackFixture.Yab();
            using var h = new StudioHarness();
            var account = new BastionAccount
            {
                Vendor = BastionVendor.Yab,
                Name = "过期测试",
                PortalUrl = $"https://127.0.0.1:{yab.Port}/",
                Username = User,
                HasPassword = true,
                CertificatePin = yab.Fingerprint,
            };
            await h.Credentials.SaveAccountSecretAsync(account.Id, "password", Password, CancellationToken.None);
            h.Model.Accounts.Upsert(account);

            using var assets = new BastionAssetsViewModel(account, h.Model.Accounts, h.Credentials, h.Interaction,
                (_, _, title) => Task.FromResult("已打开 " + title));
            assets.LoginCommand.Execute(null);
            await Pump(() => assets.IsLoggedIn && assets.Assets.Count > 0 && !assets.IsBusy);
            Assert.True(assets.IsLoggedIn, assets.Status);
            Assert.Equal(20, assets.Assets.Count);

            yab.Command(expireCommand);
            assets.RefreshCommand.Execute(null);
            await Pump(() => !assets.IsBusy && !assets.IsLoggedIn);

            Assert.False(assets.IsLoggedIn);
            Assert.Empty(assets.Assets);
            Assert.Equal("堡垒机登录已过期，请重新登录", assets.Status);
            AssertCleanStats(yab.Stats());
        }
    }

    [AvaloniaFact]
    public async Task LockScreenBlocksSsodbLaunchAndNonHttpsOrUnsupportedProtocolsAreRefused()
    {
        var nonHttps = Assert.Throws<FortPortalException>(() => new YabPortal(new Uri("http://127.0.0.1:8443/"), null));
        Assert.Equal("堡垒机网页地址必须是 https://", nonHttps.Message);

        AppLock.ForgetForTest();
        using var h = new StudioHarness(new ScriptedInteraction([TargetPassword]));
        try
        {
            using (var yabDirect = LoopbackFixture.Yab())
            using (var direct = new YabPortal(new Uri($"https://127.0.0.1:{yabDirect.Port}/"), yabDirect.Fingerprint))
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
                await direct.LoginAsync("", User, Password, NoCode, cts.Token);
                var sshAsset = (await direct.ListAsync("synthetic-ssh-22", 1, 10, cts.Token)).Assets.Single();
                var sshEx = await Assert.ThrowsAsync<FortPortalException>(() =>
                    direct.OpenAsync(sshAsset, sshAsset.Accounts[0], files: false, NoQuestion, cts.Token));
                Assert.Equal("这家堡垒机目前只录制并适配了远程桌面（RDP）", sshEx.Message);
                var vncEx = await Assert.ThrowsAsync<FortPortalException>(() =>
                    direct.OpenVncAsync(sshAsset, sshAsset.Accounts[0], "1600*900", NoQuestion, cts.Token));
                Assert.Equal("这家堡垒机目前只录制并适配了远程桌面（RDP）", vncEx.Message);
                var rdpOnSshEx = await Assert.ThrowsAsync<FortPortalException>(() =>
                    direct.OpenDesktopAsync(sshAsset, sshAsset.Accounts[0], "1600*900", NoQuestion, cts.Token));
                Assert.Equal("这台资产没有开放远程桌面（RDP）", rdpOnSshEx.Message);
                await direct.LogoutAsync(cts.Token);
                AssertCleanStats(yabDirect.Stats());
            }

            using var yab = LoopbackFixture.Yab();
            var account = new BastionAccount
            {
                Vendor = BastionVendor.Yab,
                Name = "锁屏测试",
                PortalUrl = $"https://127.0.0.1:{yab.Port}/",
                Username = User,
                HasPassword = true,
                CertificatePin = yab.Fingerprint,
            };
            await h.Credentials.SaveAccountSecretAsync(account.Id, "password", Password, CancellationToken.None);
            h.Model.Accounts.Upsert(account);

            using var assets = new BastionAssetsViewModel(account, h.Model.Accounts, h.Credentials, h.Interaction,
                (_, _, title) => Task.FromResult("已打开 " + title));
            assets.LoginCommand.Execute(null);
            await Pump(() => (assets.IsLoggedIn && assets.Assets.Count > 0 || !assets.IsLoggedIn && assets.Status.Length > 0 && assets.Status != "正在登录…") && !assets.IsBusy);
            Assert.True(assets.IsLoggedIn, assets.Status);

            var row = assets.Assets.First(r => r.Name == "synthetic-rdp-01");
            row.Choice = row.Choices.Single(c => c.Key == "account:OpsPreset");
            Assert.Null(await AppLock.SetPasswordAsync("", "abcd"));
            h.Interaction.OnAsk = async () => Assert.Null(await AppLock.LockAsync());

            row.DesktopCommand.Execute(null);
            await Pump(() => !assets.IsBusy);

            Assert.True(AppLock.IsLocked);
            Assert.Empty(h.Interaction.DesktopsStarted);
            Assert.Empty(h.Interaction.VendorDesktopsStarted);
            Assert.Equal("锁屏了，synthetic-rdp-01 的远程桌面没有打开（请重新打开）", assets.Status);
            AssertCleanStats(yab.Stats());
        }
        finally { AppLock.ForgetForTest(); }
    }

    sealed class SkewedTimeProvider(TimeSpan offset) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => DateTimeOffset.UtcNow + offset;
    }

    [Fact]
    public async Task ConfigHttp400NonceFallbackUsesServerDateAndIgnoresClientLanguageCookieOnRefusal()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        // Local clock skewed by -30 minutes (far outside the fixture's 120s replay window), proving LoginAsync
        // seeds timestamp from the HTTP 400 Date response header and later updates from heartCount.timestamp.
        var skewedClock = new SkewedTimeProvider(TimeSpan.FromMinutes(-30));

        // 1. Strict gateway requiring timestamp + nonce on initial authService/config: 400 -> retry with Date + nonce -> 3-step login -> list -> logout.
        using (var yab = LoopbackFixture.Yab(new Dictionary<string, string> { ["YAB_REQUIRE_CONFIG_NONCE"] = "1" }))
        using (var portal = new YabPortal(new Uri($"https://127.0.0.1:{yab.Port}/"), yab.Fingerprint, skewedClock))
        {
            await portal.LoginAsync("", User, Password, NoCode, cts.Token);
            Assert.True(portal.IsSignedIn);
            var page = await portal.ListAsync("synthetic-rdp-03", 1, 10, cts.Token);
            var asset = Assert.Single(page.Assets);
            var desk = await portal.OpenDesktopAsync(asset, asset.Accounts.Single(a => a.Name == "AutoAdmin"), "1600*900", NoQuestion, cts.Token);
            DecryptSsodb(desk.ClientAddress);
            await portal.LogoutAsync(cts.Token);

            var stats = yab.Stats();
            AssertCleanStats(stats);
            Assert.Equal(1, stats.GetProperty("configNonceRejects").GetInt32());
            Assert.Equal(1, stats.GetProperty("logins").GetInt32());
            Assert.Equal(1, stats.GetProperty("logouts").GetInt32());
            var calls = stats.GetProperty("calls").EnumerateArray().Select(c => c.GetString()!).ToArray();
            Assert.Equal(
                [
                    "POST /3.0/authService/config",
                    "POST /3.0/authService/config",
                    "POST /3.0/authService/login",
                    "POST /3.0/authService/config",
                    "POST /3.0/hostOpsService/hostOpsList",
                    "POST /3.0/hostOpsService/hostWebOpsConfigLoadDetail",
                    "POST /3.0/hostOpsService/loginResource",
                    "POST /3.0/profileService/logout",
                ],
                calls);
        }

        // 2. Login rejected without server session cookie (only client YAB_LANGUAGE=1 exists): must NOT send logout.
        using (var yab = LoopbackFixture.Yab(new Dictionary<string, string>
               {
                   ["YAB_REQUIRE_CONFIG_NONCE"] = "1",
                   ["YAB_FAIL"] = "need-verify",
               }))
        using (var portal = new YabPortal(new Uri($"https://127.0.0.1:{yab.Port}/"), yab.Fingerprint, skewedClock))
        {
            var ex = await Assert.ThrowsAsync<FortPortalException>(() => portal.LoginAsync("", User, Password, NoCode, cts.Token));
            Assert.Contains("图形验证码", ex.Message, StringComparison.Ordinal);
            Assert.False(portal.IsSignedIn);
            await portal.LogoutAsync(cts.Token);

            var stats = yab.Stats();
            AssertCleanStats(stats);
            Assert.Equal(1, stats.GetProperty("configNonceRejects").GetInt32());
            Assert.Equal(0, stats.GetProperty("logouts").GetInt32());
            Assert.DoesNotContain(stats.GetProperty("calls").EnumerateArray().Select(c => c.GetString()!),
                c => c.Contains("logout", StringComparison.Ordinal));
        }

        // 3. Login rejected AFTER server sets YAB_AUTH_TOKEN cookie (with '; ;' empty segment): must capture cookie and send logout.
        using (var yab = LoopbackFixture.Yab(new Dictionary<string, string>
               {
                   ["YAB_REQUIRE_CONFIG_NONCE"] = "1",
                   ["YAB_FAIL"] = "cookie-only-edit-pwd",
               }))
        using (var portal = new YabPortal(new Uri($"https://127.0.0.1:{yab.Port}/"), yab.Fingerprint, skewedClock))
        {
            var ex = await Assert.ThrowsAsync<FortPortalException>(() => portal.LoginAsync("", User, Password, NoCode, cts.Token));
            Assert.Contains("先修改密码", ex.Message, StringComparison.Ordinal);
            Assert.False(portal.IsSignedIn);

            var stats = yab.Stats();
            AssertCleanStats(stats);
            Assert.Equal(1, stats.GetProperty("configNonceRejects").GetInt32());
            Assert.Equal(1, stats.GetProperty("logouts").GetInt32());
        }

        // 4. First config returns 400 + Date, retry returns 200 WITHOUT heartCount.timestamp: must throw missing-timestamp and NOT leave dirty hasTimestamp.
        using (var yab = LoopbackFixture.Yab(new Dictionary<string, string>
               {
                   ["YAB_REQUIRE_CONFIG_NONCE"] = "1",
                   ["YAB_FAIL"] = "config-no-timestamp",
               }))
        using (var portal = new YabPortal(new Uri($"https://127.0.0.1:{yab.Port}/"), yab.Fingerprint, skewedClock))
        {
            var ex = await Assert.ThrowsAsync<FortPortalException>(() => portal.LoginAsync("", User, Password, NoCode, cts.Token));
            Assert.Equal("堡垒机没有返回服务器时间戳", ex.Message);
            Assert.False(portal.HasServerTimestamp);
            Assert.False(portal.IsSignedIn);

            var stats = yab.Stats();
            AssertCleanStats(stats);
            Assert.Equal(1, stats.GetProperty("configNonceRejects").GetInt32());
            Assert.Equal(0, stats.GetProperty("logouts").GetInt32());
            var calls = stats.GetProperty("calls").EnumerateArray().Select(c => c.GetString()!).ToArray();
            Assert.Equal(["POST /3.0/authService/config", "POST /3.0/authService/config"], calls);
        }
    }

    [Fact]
    public async Task OriginRefererHeadersAndCookieDeletionOrRotationHandleEdgeCasesCleanly()
    {
        // 1. Verify Origin and Referer across default :443, custom :8443, IPv6, and IDN Punycode hosts (no network traffic).
        using (var p443 = new YabPortal(new Uri("https://198.51.100.10:443/login/index.html"), null))
        {
            Assert.Equal("https://198.51.100.10", p443.OriginHeader);
            Assert.Equal("https://198.51.100.10/", p443.RefererHeader);
        }
        using (var p8443 = new YabPortal(new Uri("https://198.51.100.10:8443/portal"), null))
        {
            Assert.Equal("https://198.51.100.10:8443", p8443.OriginHeader);
            Assert.Equal("https://198.51.100.10:8443/", p8443.RefererHeader);
        }
        using (var ipv6Default = new YabPortal(new Uri("https://[2001:db8::1]/"), null))
        {
            Assert.Equal("https://[2001:db8::1]", ipv6Default.OriginHeader);
            Assert.Equal("https://[2001:db8::1]/", ipv6Default.RefererHeader);
        }
        using (var ipv6Custom = new YabPortal(new Uri("https://[2001:db8::1]:8443/sub"), null))
        {
            Assert.Equal("https://[2001:db8::1]:8443", ipv6Custom.OriginHeader);
            Assert.Equal("https://[2001:db8::1]:8443/", ipv6Custom.RefererHeader);
        }
        using (var idn = new YabPortal(new Uri("https://堡垒机.example:8443/sub"), null))
        {
            string punycodeHost = new System.Globalization.IdnMapping().GetAscii("堡垒机.example");
            Assert.All(idn.OriginHeader, c => Assert.True(char.IsAscii(c)));
            Assert.All(idn.RefererHeader, c => Assert.True(char.IsAscii(c)));
            Assert.Equal($"https://{punycodeHost}:8443", idn.OriginHeader);
            Assert.Equal($"https://{punycodeHost}:8443/", idn.RefererHeader);
        }

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));

        // 2. Deletion Set-Cookie headers (Expires=1970 or Max-Age=0; ; Secure) must NEVER resurrect YAB_AUTH_TOKEN or trigger logout.
        foreach (string deleteMode in new[] { "login-delete-cookie-expires", "login-delete-cookie-maxage" })
        {
            using var yab = LoopbackFixture.Yab(new Dictionary<string, string> { ["YAB_FAIL"] = deleteMode });
            using var portal = new YabPortal(new Uri($"https://127.0.0.1:{yab.Port}/"), yab.Fingerprint);
            var ex = await Assert.ThrowsAsync<FortPortalException>(() => portal.LoginAsync("", User, Password, NoCode, cts.Token));
            Assert.Contains("图形验证码", ex.Message, StringComparison.Ordinal);
            Assert.False(portal.IsSignedIn);

            var stats = yab.Stats();
            AssertCleanStats(stats);
            Assert.Equal(0, stats.GetProperty("logouts").GetInt32());
        }

        // 3. Set-Cookie with '; ;' BEFORE Path=/ and repeated Login -> List -> Logout cycles on one instance must never send duplicate cookies.
        using (var yab = LoopbackFixture.Yab(new Dictionary<string, string> { ["YAB_FAIL"] = "login-semi-before-path" }))
        using (var portal = new YabPortal(new Uri($"https://127.0.0.1:{yab.Port}/"), yab.Fingerprint))
        {
            for (int round = 0; round < 2; round++)
            {
                await portal.LoginAsync("", User, Password, NoCode, cts.Token);
                Assert.True(portal.IsSignedIn);
                var page = await portal.ListAsync("", 1, 20, cts.Token);
                Assert.Equal(23, page.Total);
                await portal.LogoutAsync(cts.Token);
                Assert.False(portal.IsSignedIn);
                Assert.False(portal.HasServerTimestamp);
            }

            var stats = yab.Stats();
            AssertCleanStats(stats);
            Assert.Equal(2, stats.GetProperty("logins").GetInt32());
            Assert.Equal(2, stats.GetProperty("logouts").GetInt32());
        }
    }

    [Fact]
    public async Task PersistentHttp400ReportsStepAndRedactedReasonWithoutLeakingSecrets()
    {
        // 1. Direct sanitization unit checks on CleanHttpHint: URLs, non-http URIs, IPv4/IPv6, short kv secrets, HTML-encoded tags, non-backtracking '<', surrogates, and 80-char cap.
        string sanitized = YabPortal.CleanHttpHint(
            "  Missing\r\nheader\0 at https://198.51.100.42:8443/3.0/authService/login?k=Secret123 from 节点198.51.100.99:443 tok: AbCdEfGh_1234-5678+/=XYZ  ");
        Assert.Equal("Missing header at … from 节点… tok: …", sanitized);
        Assert.DoesNotContain("198.51.100", sanitized, StringComparison.Ordinal);
        Assert.DoesNotContain("https://", sanitized, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("AbCdEfGh", sanitized, StringComparison.Ordinal);
        Assert.DoesNotContain("Secret", sanitized, StringComparison.Ordinal);

        string ipv6AndSchemes = YabPortal.CleanHttpHint(
            "12:34:56 gateway [2001:db8::1]:8443 upstream 2001:0db8:85a3:0000:0000:8a2e:0370:7334 link fe80::1%eth0 lo ::1 v4map ::ffff:198.51.100.7 uri ssodb://SecTok wss://198.51.100.9/ws");
        Assert.StartsWith("12:34:56 gateway … upstream … link … lo … v4map … uri … …", ipv6AndSchemes, StringComparison.Ordinal);
        Assert.DoesNotContain("2001", ipv6AndSchemes, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("fe80", ipv6AndSchemes, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("::1", ipv6AndSchemes, StringComparison.Ordinal);
        Assert.DoesNotContain("198.51.100", ipv6AndSchemes, StringComparison.Ordinal);
        Assert.DoesNotContain("ssodb://", ipv6AndSchemes, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("wss://", ipv6AndSchemes, StringComparison.OrdinalIgnoreCase);

        string kvAndHtml = YabPortal.CleanHttpHint(
            "&lt;script&gt;bad&lt;/script&gt;&lt;b&gt;校验失败&lt;/b&gt; monkey=1 pwd=Secret12 Authorization: Bearer Short9 参数code=654321");
        Assert.Equal("bad 校验失败 monkey=1 … … 参数…", kvAndHtml);
        Assert.DoesNotContain("<", kvAndHtml, StringComparison.Ordinal);
        Assert.DoesNotContain(">", kvAndHtml, StringComparison.Ordinal);
        Assert.DoesNotContain("Secret12", kvAndHtml, StringComparison.Ordinal);
        Assert.DoesNotContain("Short9", kvAndHtml, StringComparison.Ordinal);
        Assert.DoesNotContain("654321", kvAndHtml, StringComparison.Ordinal);

        var sw = System.Diagnostics.Stopwatch.StartNew();
        string manyAngles = YabPortal.CleanHttpHint(new string('<', 4096) + "Bad Request");
        sw.Stop();
        Assert.True(sw.Elapsed < TimeSpan.FromMilliseconds(200), $"Expected linear-time scan, took {sw.Elapsed.TotalMilliseconds:F1} ms.");
        Assert.Equal(80, manyAngles.Length);
        Assert.EndsWith("…", manyAngles, StringComparison.Ordinal);

        for (int prefixLen = 76; prefixLen <= 80; prefixLen++)
        {
            string emojiBoundary = YabPortal.CleanHttpHint(new string('中', prefixLen) + "🔒🔒🔒");
            Assert.True(emojiBoundary.Length <= 80, $"Expected <= 80 chars, got {emojiBoundary.Length}.");
            Assert.EndsWith("…", emojiBoundary, StringComparison.Ordinal);
            for (int i = 0; i < emojiBoundary.Length; i++)
            {
                if (char.IsHighSurrogate(emojiBoundary[i]))
                {
                    Assert.True(i + 1 < emojiBoundary.Length && char.IsLowSurrogate(emojiBoundary[i + 1]), "Found lone high surrogate.");
                    i++;
                }
                else
                {
                    Assert.False(char.IsLowSurrogate(emojiBoundary[i]), "Found lone low surrogate.");
                }
            }
        }

        string longHint = YabPortal.CleanHttpHint(string.Join(' ', Enumerable.Repeat("参数校验未通过", 20)));
        Assert.True(longHint.Length <= 80, $"Expected <= 80 chars, got {longHint.Length}.");
        Assert.EndsWith("…", longHint, StringComparison.Ordinal);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));

        // 2. Persistent HTTP 400 BOM-prefixed JSON on authService/login with sensitive URL, IPv4, short pwd, and long token.
        using (var yab = LoopbackFixture.Yab(new Dictionary<string, string> { ["YAB_FAIL"] = "login-http-400" }))
        using (var portal = new YabPortal(new Uri($"https://127.0.0.1:{yab.Port}/"), yab.Fingerprint))
        {
            var ex = await Assert.ThrowsAsync<FortPortalException>(() => portal.LoginAsync("", User, Password, NoCode, cts.Token));
            Assert.Equal(400, ex.Status);
            Assert.StartsWith("堡垒机网页返回 HTTP 400（提交登录：Missing header", ex.Message, StringComparison.Ordinal);
            Assert.DoesNotContain("198.51.100", ex.Message, StringComparison.Ordinal);
            Assert.DoesNotContain("https://", ex.Message, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("authService", ex.Message, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("Secret12", ex.Message, StringComparison.Ordinal);
            Assert.DoesNotContain("AbCdEfGh", ex.Message, StringComparison.Ordinal);
            Assert.DoesNotContain("SecretToken", ex.Message, StringComparison.Ordinal);

            var stats = yab.Stats();
            AssertCleanStats(stats);
            Assert.Equal(0, stats.GetProperty("logouts").GetInt32());
        }

        // 3. Persistent HTTP 400 HTML (<title>) on authService/config: retries exactly once, leaves HasServerTimestamp false, and surfaces redacted title + step.
        using (var yab = LoopbackFixture.Yab(new Dictionary<string, string> { ["YAB_FAIL"] = "config-http-400-html" }))
        using (var portal = new YabPortal(new Uri($"https://127.0.0.1:{yab.Port}/"), yab.Fingerprint))
        {
            var ex = await Assert.ThrowsAsync<FortPortalException>(() => portal.LoginAsync("", User, Password, NoCode, cts.Token));
            Assert.Equal(400, ex.Status);
            Assert.False(portal.HasServerTimestamp);
            Assert.StartsWith("堡垒机网页返回 HTTP 400（读取登录配置：400 Bad Request - Gateway", ex.Message, StringComparison.Ordinal);
            Assert.DoesNotContain("198.51.100", ex.Message, StringComparison.Ordinal);
            Assert.DoesNotContain("https://", ex.Message, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("sec_tok_", ex.Message, StringComparison.Ordinal);

            var stats = yab.Stats();
            AssertCleanStats(stats);
            var calls = stats.GetProperty("calls").EnumerateArray().Select(c => c.GetString()!).ToArray();
            Assert.Equal(["POST /3.0/authService/config", "POST /3.0/authService/config"], calls);
            Assert.Equal(0, stats.GetProperty("logouts").GetInt32());
        }

        // 4. Verify the fixture itself strictly enforces every browser header, YAB_LANGUAGE=1 cookie, and no duplicate cookies with HTTP 400.
        using (var yab = LoopbackFixture.Yab())
        {
            string origin = $"https://127.0.0.1:{yab.Port}";
            string referer = $"https://127.0.0.1:{yab.Port}/";
            string[] omittedItems = ["Origin", "Referer", "Accept", "Accept-Language", "Content-Type", "Cookie", "DuplicateCookie", "User-Agent"];
            foreach (string omit in omittedItems)
            {
                using var handler = new SocketsHttpHandler
                {
                    UseCookies = false,
                    SslOptions = new SslClientAuthenticationOptions { RemoteCertificateValidationCallback = (_, _, _, _) => true },
                };
                using var rawHttp = new HttpClient(handler);
                using var req = new HttpRequestMessage(HttpMethod.Post, new Uri($"https://127.0.0.1:{yab.Port}/3.0/authService/config"));
                if (omit != "Origin") req.Headers.TryAddWithoutValidation("Origin", origin);
                if (omit != "Referer") req.Headers.TryAddWithoutValidation("Referer", referer);
                if (omit != "Accept") req.Headers.TryAddWithoutValidation("Accept", "application/json, text/plain, */*");
                if (omit != "Accept-Language") req.Headers.TryAddWithoutValidation("Accept-Language", "zh-CN,zh;q=0.9");
                if (omit == "DuplicateCookie")
                    req.Headers.TryAddWithoutValidation("Cookie", "YAB_LANGUAGE=1; YAB_AUTH_TOKEN=first; YAB_AUTH_TOKEN=second");
                else if (omit != "Cookie")
                    req.Headers.TryAddWithoutValidation("Cookie", "YAB_LANGUAGE=1");
                if (omit != "User-Agent") req.Headers.TryAddWithoutValidation("User-Agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64)");
                var body = new ByteArrayContent("{\"c\":{},\"b\":{}}"u8.ToArray());
                body.Headers.TryAddWithoutValidation("Content-Type",
                    omit == "Content-Type" ? "application/json; charset=utf-8" : "application/json;charset=UTF-8");
                req.Content = body;

                using var resp = await rawHttp.SendAsync(req, cts.Token);
                Assert.Equal(HttpStatusCode.BadRequest, resp.StatusCode);
            }
            Assert.Equal(omittedItems.Length, yab.Stats().GetProperty("badHeaders").GetArrayLength());
        }
    }
}
