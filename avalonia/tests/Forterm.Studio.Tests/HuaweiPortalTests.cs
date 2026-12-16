#pragma warning disable xUnit1051
using System.Text;
using System.Text.Json;
using Forterm.Studio.Services.Bastion;
using Xunit;

namespace Forterm.Studio.Tests;

/// <summary>The Huawei portal's client (<see cref="HuaweiPortal"/>) against <c>tooling/huawei_portal_fixture.py</c>, which
/// checks every field, header and encoding. The window and the dialogs are in HuaweiUiTests. Everything runs
/// on 127.0.0.1; what a picture says is asked of the fixture, as only a person could read it.</summary>
public sealed class HuaweiPortalTests
{
    internal const string User = "synthetic-user", Password = "synthetic+P/ss=50% &1", TargetPassword = "syn+th&tic=50% 目标";

    internal static LoopbackFixture Fixture(string fail = "", string domain = "") =>
        LoopbackFixture.Huawei(new Dictionary<string, string> { ["HW_FAIL"] = fail, ["HW_DOMAIN"] = domain });
    internal static Uri Address(LoopbackFixture portal) => new($"https://127.0.0.1:{portal.Port}/");
    /// <summary>What the person at the screen reads on the latest picture.</summary>
    internal static string Read(LoopbackFixture portal) => portal.Command("captcha").GetProperty("text").GetString()!;
    internal static int Count(LoopbackFixture portal, string name) => portal.Stats().GetProperty(name) is { ValueKind: JsonValueKind.Number } n ? n.GetInt32() : portal.Stats().GetProperty(name).GetArrayLength();
    /// <summary>The fixture found nothing that the portal's own pages would not have sent.</summary>
    internal static void AssertClean(LoopbackFixture portal) =>
        Assert.Equal("", string.Join("\n", portal.Stats().GetProperty("bad").EnumerateArray().Select(b => b.GetString())));

    sealed class Person : IBastionQuestions
    {
        public List<(byte[] Picture, string? Notice)> Pictures { get; } = [];
        public List<(string Instruction, string Label)> Asked { get; } = [];
        public Func<byte[], Func<CancellationToken, Task<byte[]>>, Task<string?>> Captcha { get; set; } = (_, _) => throw new Xunit.Sdk.XunitException("不应询问验证码");
        public Func<string, string?> Text { get; set; } = _ => throw new Xunit.Sdk.XunitException("不应询问文字");
        public Task<string?> CaptchaAsync(byte[] picture, string? notice, Func<CancellationToken, Task<byte[]>> another, CancellationToken ct) { Pictures.Add((picture, notice)); return Captcha(picture, another); }
        public Task<string?> TextAsync(string instruction, string label, CancellationToken ct) { Asked.Add((instruction, label)); return Task.FromResult(Text(label)); }
    }

    static Task<string?> NoCode(CancellationToken _) => throw new Xunit.Sdk.XunitException("不应询问动态口令");
    static Task<FortCredentials?> NoQuestion(FortAccount a, bool _, CancellationToken __) => throw new Xunit.Sdk.XunitException("不应询问目标主机的账号：" + a.Name);

    static (HuaweiPortal Portal, Person Person) Client(LoopbackFixture fixture, string? pin = null)
    {
        var person = new Person();
        person.Captcha = (_, _) => Task.FromResult<string?>(Read(fixture));
        return (new HuaweiPortal(Address(fixture), pin ?? fixture.Fingerprint) { Questions = person }, person);
    }

    static Task LogIn(HuaweiPortal portal, CancellationToken ct = default) => portal.LoginAsync("", User, Password, NoCode, ct);

    static async Task<FortAsset> Machine(HuaweiPortal portal, string name) => Assert.Single((await portal.ListAsync(name, 1, 20, CancellationToken.None)).Assets);
    static HuaweiAccount Account(FortAsset machine, string key) => Assert.IsType<HuaweiAccount>(machine.Accounts.Single(a => a.ChoiceKey == key));

    /// <summary>The address may go to the client, and holds what was asked for (the fixture's own, synthetic ticket).</summary>
    internal static (string Protocol, string Machine, string User) Ticket(string address)
    {
        Assert.Null(BastionVendor.ValidateDesktopAddress(BastionVendor.Huawei, address));
        string text = address["sso://".Length..];
        using var ticket = JsonDocument.Parse(Convert.FromBase64String(text.PadRight((text.Length + 3) / 4 * 4, '=')));
        var common = ticket.RootElement.GetProperty("NODE_COMMON");
        return (common.GetProperty("protocol").GetString()!, common.GetProperty("dip").GetString()!, common.GetProperty("user").GetString()!);
    }

    // ---------- login ----------

    [Fact]
    public async Task TheCertificateIsCheckedBeforeAnythingIsAsked()
    {
        using var fixture = Fixture();
        foreach (string? pin in new[] { null, new string('a', 64) })
        {
            var person = new Person();
            using var portal = new HuaweiPortal(Address(fixture), pin) { Questions = person };
            var e = await Assert.ThrowsAsync<FortCertificateException>(() => LogIn(portal));
            Assert.Equal(fixture.Fingerprint, e.Fingerprint);
            Assert.Equal(pin != null, e.Changed);
            Assert.Empty(person.Pictures);
            Assert.False(portal.IsSignedIn);
        }
        Assert.Empty(fixture.Stats().GetProperty("calls").EnumerateArray());
        Assert.Equal("堡垒机网页地址必须是 https://", Assert.Throws<FortPortalException>(() => new HuaweiPortal(new Uri("http://127.0.0.1/"), null)).Message);
    }

    [Fact]
    public async Task APortalThatIsNotThereIsSaidWithoutItsAddress()
    {
        int port;
        using (var fixture = Fixture()) port = fixture.Port;
        using var portal = new HuaweiPortal(new Uri($"https://127.0.0.1:{port}/"), new string('a', 64)) { Questions = new Person() };
        string message = (await Assert.ThrowsAsync<FortPortalException>(() => LogIn(portal))).Message;
        Assert.StartsWith("连不上堡垒机网页", message, StringComparison.Ordinal);
        Assert.DoesNotContain("127.0.0.1", message, StringComparison.Ordinal);
        Assert.DoesNotContain("://", message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AWrongCaptchaIsAskedAgainWithANewPictureAndSaysWhy()
    {
        using var fixture = Fixture();
        var (portal, person) = Client(fixture);
        using var _ = portal;
        byte[]? changed = null;
        person.Captcha = async (_, another) =>
        {
            switch (person.Pictures.Count)
            {
                case 1: return "wrong";
                // "换一张" twice: the last picture is the one that counts.
                case 2: await another(CancellationToken.None); changed = await another(CancellationToken.None); return " " + Read(fixture) + " ";
                default: throw new Xunit.Sdk.XunitException("问了太多次");
            }
        };
        await LogIn(portal);
        Assert.True(portal.IsSignedIn);
        Assert.Equal([null, "验证码错误"], person.Pictures.Select(p => p.Notice));
        Assert.All(person.Pictures, p => Assert.Equal(0x89, p.Picture[0]));
        Assert.False(person.Pictures[0].Picture.SequenceEqual(person.Pictures[1].Picture));
        Assert.False(person.Pictures[1].Picture.SequenceEqual(changed!));
        var stats = fixture.Stats();
        Assert.Equal((1, 1, 3, 4), (stats.GetProperty("logins").GetInt32(), stats.GetProperty("wrongCaptchas").GetInt32(), stats.GetProperty("refreshes").GetInt32(), stats.GetProperty("pictures").GetInt32()));
        Assert.Equal(["GET /index.php/login", "GET /index.php/login/cas_conf"], stats.GetProperty("calls").EnumerateArray().Take(2).Select(c => c.GetString()));
        Assert.Equal(["GET /index.php/login/login_redirect", "GET /index.php/dashboard", "GET /index.php/om"], stats.GetProperty("calls").EnumerateArray().TakeLast(3).Select(c => c.GetString()));
        await portal.LogoutAsync(CancellationToken.None);
        Assert.False(portal.IsSignedIn);
        Assert.Equal(1, Count(fixture, "logouts"));
        // The same client can log in again: with a new page, a new token and a new captcha.
        person.Captcha = (_, _) => Task.FromResult<string?>(Read(fixture));
        await LogIn(portal);
        Assert.True(portal.IsSignedIn);
        AssertClean(fixture);
    }

    [Fact]
    public async Task ThreeWrongCaptchasEndTheLogin()
    {
        using var fixture = Fixture();
        var (portal, person) = Client(fixture);
        using var _ = portal;
        person.Captcha = (_, _) => Task.FromResult<string?>("wrong");
        Assert.Equal("图形验证码连续 3 次不正确，没有登录", (await Assert.ThrowsAsync<FortPortalException>(() => LogIn(portal))).Message);
        Assert.Equal(3, person.Pictures.Count);
        Assert.Equal((0, 3), (Count(fixture, "logins"), Count(fixture, "wrongCaptchas")));
        Assert.False(portal.IsSignedIn);
        AssertClean(fixture);
    }

    [Fact]
    public async Task AWrongPasswordIsNotTriedAgainAndACancelSendsNothing()
    {
        using var fixture = Fixture();
        var (portal, person) = Client(fixture);
        using var _ = portal;
        Assert.Equal("登录失败：用户名或密码错误", (await Assert.ThrowsAsync<FortPortalException>(() => portal.LoginAsync("", User, "wrong", NoCode, CancellationToken.None))).Message);
        Assert.Single(person.Pictures);
        Assert.Equal(1, Count(fixture, "refused"));

        foreach (string? nothing in new[] { null, "", "  " })
        {
            person.Captcha = (_, _) => Task.FromResult(nothing);
            Assert.Equal("没有登录（没有输入图形验证码）", (await Assert.ThrowsAsync<FortPortalException>(() => LogIn(portal))).Message);
        }
        person.Captcha = (_, _) => Task.FromResult<string?>("a\nb");
        Assert.Contains("无效字符", (await Assert.ThrowsAsync<FortPortalException>(() => LogIn(portal))).Message, StringComparison.Ordinal);
        Assert.Contains("无法发送的字符", (await Assert.ThrowsAsync<FortPortalException>(() => portal.LoginAsync("", User, "密码", NoCode, CancellationToken.None))).Message, StringComparison.Ordinal);
        Assert.Contains("不能为空", (await Assert.ThrowsAsync<FortPortalException>(() => portal.LoginAsync("", "  ", Password, NoCode, CancellationToken.None))).Message, StringComparison.Ordinal);
        Assert.Single(fixture.Stats().GetProperty("calls").EnumerateArray(), c => c.GetString()!.EndsWith("/auth3", StringComparison.Ordinal));
        Assert.Equal(0, Count(fixture, "logins"));
        AssertClean(fixture);
    }

    [Theory]
    [InlineData("cas", "统一身份认证（CAS）", 0, 0)]
    [InlineData("ga", "绑定手机令牌", 1, 0)]
    [InlineData("back-to-login", "登录没有成功", 1, 1)]
    [InlineData("elsewhere", "转到了别的地址", 1, 1)]
    [InlineData("bad-location", "转到了别的地址", 1, 1)]
    [InlineData("no-machines", "没能打开“主机运维”页", 1, 1)]
    [InlineData("lost-answer", "", 1, 1)]
    [InlineData("picture-elsewhere", "不在堡垒机网页上", 0, 0)]
    [InlineData("picture-html", "不是能识别的图片", 0, 0)]
    [InlineData("picture-large", "图片太大", 0, 0)]
    [InlineData("no-picture", "没有给出图形验证码的图片", 0, 0)]
    public async Task WhateverStopsALoginIsSaidAndALoginThatCameAboutIsLeft(string fail, string says, int asked, int logouts)
    {
        using var fixture = Fixture(fail);
        var (portal, person) = Client(fixture);
        using var _ = portal;
        var e = await Assert.ThrowsAsync<FortPortalException>(() => LogIn(portal));
        Assert.Contains(says, e.Message, StringComparison.Ordinal);
        foreach (string hidden in new[] { "://", "203.0.113.9", "SYNTHETICSECRET", Password }) Assert.DoesNotContain(hidden, e.Message, StringComparison.Ordinal);
        Assert.False(portal.IsSignedIn);
        Assert.Equal(asked, person.Pictures.Count);
        Assert.Equal(logouts, Count(fixture, "logouts"));
        Assert.Equal(logouts, Count(fixture, "logins"));
        AssertClean(fixture);
    }

    [Fact]
    public async Task ACancelAfterThePortalLetItInLeavesThePortalAgain()
    {
        using var fixture = Fixture("slow-redirect");
        var (portal, _) = Client(fixture);
        using var __ = portal;
        using var cancel = new CancellationTokenSource();
        var login = LogIn(portal, cancel.Token);
        while (Count(fixture, "logins") == 0) { Assert.False(login.IsCompleted); await Task.Delay(20); }
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => login);
        Assert.False(portal.IsSignedIn);
        Assert.Equal(1, Count(fixture, "logouts"));
    }

    // ---------- machines ----------

    [Fact]
    public async Task MachinesComeInPagesAndCanBeSearched()
    {
        using var fixture = Fixture();
        var (portal, _) = Client(fixture);
        using var __ = portal;
        Assert.Equal("还没有登录堡垒机", (await Assert.ThrowsAsync<FortPortalException>(() => portal.ListAsync("", 1, 20, CancellationToken.None))).Message);
        await LogIn(portal);
        var first = await portal.ListAsync("", 1, 20, CancellationToken.None);
        Assert.Equal((20, 23, 2), (first.Assets.Count, first.Total, first.Pages));
        var second = await portal.ListAsync("", 2, 20, CancellationToken.None);
        Assert.Equal(["synthetic-linux-21", "synthetic-linux-22", "synthetic-linux-23"], second.Assets.Select(a => a.Name));
        Assert.Equal((23, 2), (second.Total, second.Pages));
        var found = await portal.ListAsync(" 198.51.100.21 ", 1, 20, CancellationToken.None);
        Assert.Equal("synthetic-linux-21", Assert.Single(found.Assets).Name);
        Assert.Equal((0, 0, 1), ((await portal.ListAsync("没有 a+b&c", 1, 20, CancellationToken.None)) is var none ? (none.Assets.Count, none.Total, none.Pages) : default));
        Assert.Contains("最长 50", (await Assert.ThrowsAsync<FortPortalException>(() => portal.ListAsync(new string('x', 51), 1, 20, CancellationToken.None))).Message, StringComparison.Ordinal);
        Assert.Equal(["198.51.100.21", "没有 a+b&c"], fixture.Stats().GetProperty("searches").EnumerateArray().Select(s => s.GetString()));
        AssertClean(fixture);
    }

    [Fact]
    public async Task TheEntriesOfOneNameAreOneAccountWithItsProtocols()
    {
        using var fixture = Fixture();
        var (portal, _) = Client(fixture);
        using var __ = portal;
        await LogIn(portal);
        var machines = (await portal.ListAsync("", 1, 20, CancellationToken.None)).Assets.ToDictionary(a => a.Name);
        string[] Shown(string name) => machines[name].Accounts.Select(a => $"{a.ChoiceLabel} = {a.Access}{(a.AsksForCredentials ? " ?" : "")}{(a.TakesLogin ? " +" : "")}").ToArray();

        Assert.Equal(["ops [SSH] = Ssh", "root [SSH/SFTP] = Ssh, Sftp"], Shown("synthetic-linux-01"));
        Assert.Equal(["root [SSH/SFTP] = Ssh, Sftp +", "自填账号 = Ssh, Sftp, Desktop, Vnc ? +"], Shown("synthetic-linux-02"));
        Assert.Equal(["administrator [RDP] = Desktop", "自填账号 = Desktop ? +"], Shown("synthetic-win-03").Order(StringComparer.Ordinal));
        // Databases and Telnet are listed, and open nothing.
        Assert.Equal(["legacy [TELNET] = None", "sys [Oracle] = None"], Shown("synthetic-db-05"));
        Assert.Equal((false, false, false, false), machines["synthetic-db-05"] is var db ? (db.CanSsh, db.CanSftp, db.CanDesktop, db.CanVnc) : default);
        // A machine without accounts asks for everything, as the page does.
        Assert.Equal(["自填账号 = Ssh, Sftp, Desktop, Vnc ? +"], Shown("synthetic-none-06"));
        Assert.Equal(["本人账号 [SSH] = Ssh +"], Shown("synthetic-self-07"));
        Assert.Equal(["自填账号 = Vnc ? +"], Shown("synthetic-vnc-08"));
        // The same name and protocol again: apart, with its port; a shared account of the name too.
        Assert.Equal(["root [SSH] = Ssh", "root（共享） [SSH] = Ssh", "root（端口 2222） [SSH] = Ssh"], Shown("synthetic-shared-09").Order(StringComparer.Ordinal));
        Assert.Equal(3, machines["synthetic-shared-09"].Accounts.Select(a => a.ChoiceKey).Distinct().Count());
        Assert.Equal(["svc [任意协议] = Ssh, Sftp, Desktop, Vnc", "自填账号 = Ssh, Sftp, Desktop, Vnc ? +"], Shown("synthetic-any-10").Order(StringComparer.Ordinal));
        Assert.Equal("Windows 2019", machines["synthetic-win-03"].TypeName);
        Assert.True(machines["synthetic-win-03"] is { CanDesktop: true, CanSsh: false });
    }

    [Fact]
    public async Task MultiPortProtocolsMergeAndDuplicateRulesKeepDistinctChoiceKeys()
    {
        using var fixture = Fixture();
        var (portal, _) = Client(fixture);
        using var __ = portal;
        await LogIn(portal);

        // 1. SSH:22 + SFTP:22 + SSH:2222 + SFTP:2222 -> two merged accounts ("root" and "root（端口 2222）"), both SSH/SFTP.
        var multiPort = await Machine(portal, "synthetic-multiport-13");
        Assert.Equal(["root [SSH/SFTP]", "root（端口 2222） [SSH/SFTP]"], multiPort.Accounts.Select(a => a.ChoiceLabel));
        Assert.Equal(["root", "root（端口 2222）"], multiPort.Accounts.Select(a => a.ChoiceKey));
        var altPortAcc = Account(multiPort, "root（端口 2222）");
        Assert.Equal(BastionAccess.Ssh | BastionAccess.Sftp, altPortAcc.Access);
        Ticket((await portal.OpenByClientAsync(multiPort, altPortAcc, files: true, NoQuestion, CancellationToken.None)).ClientAddress);
        Assert.Equal(altPortAcc.Entries[BastionAccess.Sftp].AccountId,
            fixture.Stats().GetProperty("opened")[0].GetProperty("accountId").GetString());

        // 2. Duplicate same-port same-protocol rules (two SSH:22 + two SSH:2222) -> four strictly unique ChoiceKeys.
        var dupId = await Machine(portal, "synthetic-dupid-14");
        Assert.Equal(4, dupId.Accounts.Count);
        Assert.Equal(4, dupId.Accounts.Select(a => a.ChoiceKey).Distinct(StringComparer.Ordinal).Count());
        var second22 = Assert.IsType<HuaweiAccount>(dupId.Accounts[1]);
        var second2222 = Assert.IsType<HuaweiAccount>(dupId.Accounts[3]);
        Assert.Equal($"root（#{second22.Id}）", second22.ChoiceKey);
        Assert.Equal($"root（端口 2222，#{second2222.Id}）", second2222.ChoiceKey);
        Ticket((await portal.OpenByClientAsync(dupId, second22, files: false, NoQuestion, CancellationToken.None)).ClientAddress);
        Ticket((await portal.OpenByClientAsync(dupId, second2222, files: false, NoQuestion, CancellationToken.None)).ClientAddress);
        var openedIds = fixture.Stats().GetProperty("opened").EnumerateArray().Skip(1).Select(o => o.GetProperty("accountId").GetString()).ToArray();
        Assert.Equal([second22.Id, second2222.Id], openedIds);
        AssertClean(fixture);

        // 3. Direct JSON edge cases: reverse port order, SFTP only on secondary port, shared multi-port, and duplicate identical IDs.
        static List<HuaweiAccount> Parse(object accounts)
        {
            using var doc = JsonDocument.Parse(JsonSerializer.Serialize(new { accounts }));
            return HuaweiPortal.AccountsOf(doc.RootElement);
        }

        var reversed = Parse(new[]
        {
            new { id = "904", acctname = "root", account_type = "private", prot = "SFTP", protid = "4", portno = "2222", authmode = "10" },
            new { id = "902", acctname = "root", account_type = "private", prot = "SSH", protid = "2", portno = "2222", authmode = "10" },
            new { id = "903", acctname = "root", account_type = "private", prot = "SFTP", protid = "4", portno = "22", authmode = "10" },
            new { id = "901", acctname = "root", account_type = "private", prot = "SSH", protid = "2", portno = "22", authmode = "10" },
            new { id = "906", acctname = "root", account_type = "shared", prot = "SFTP", protid = "4", portno = "2222", authmode = "10" },
            new { id = "905", acctname = "root", account_type = "shared", prot = "SSH", protid = "2", portno = "2222", authmode = "10" },
        });
        Assert.Equal(["root [SSH/SFTP]", "root（端口 2222） [SSH/SFTP]", "root（共享） [SSH/SFTP]"], reversed.Select(a => a.ChoiceLabel));
        Assert.Equal(3, reversed.Select(a => a.ChoiceKey).Distinct(StringComparer.Ordinal).Count());

        var sftpOnlyOnAltPort = Parse(new[]
        {
            new { id = "801", acctname = "root", account_type = "private", prot = "SSH", protid = "2", portno = "22", authmode = "10" },
            new { id = "802", acctname = "root", account_type = "private", prot = "SSH", protid = "2", portno = "2222", authmode = "10" },
            new { id = "803", acctname = "root", account_type = "private", prot = "SFTP", protid = "4", portno = "2222", authmode = "10" },
        });
        Assert.Equal(["root [SSH]", "root（端口 2222） [SSH/SFTP]"], sftpOnlyOnAltPort.Select(a => a.ChoiceLabel));

        var duplicateRawIds = Parse(new[]
        {
            new { id = "777", acctname = "root", account_type = "private", prot = "SSH", protid = "2", portno = "22", authmode = "10" },
            new { id = "777", acctname = "root", account_type = "private", prot = "SSH", protid = "2", portno = "22", authmode = "10" },
            new { id = "777", acctname = "root", account_type = "private", prot = "SSH", protid = "2", portno = "22", authmode = "10" },
        });
        Assert.Equal(["root", "root（#777）", "root（#777-2）"], duplicateRawIds.Select(a => a.ChoiceKey));
    }

    // ---------- opening ----------

    [Fact]
    public async Task EveryWayOfOpeningSendsWhatThePageSends()
    {
        using var fixture = Fixture(domain: "SYNTH");
        var (portal, person) = Client(fixture);
        using var __ = portal;
        await LogIn(portal);
        var asked = new List<(string Account, bool Fixed)>();
        Func<FortAccount, bool, CancellationToken, Task<FortCredentials?>> Type(string user) => (a, f, _) => { asked.Add((a.ChoiceKey, f)); return Task.FromResult<FortCredentials?>(new(user, TargetPassword)); };

        // The bastion logs in by itself: nothing is asked.
        var linux = await Machine(portal, "synthetic-linux-01");
        var ssh = await portal.OpenByClientAsync(linux, Account(linux, "root"), files: false, NoQuestion, CancellationToken.None);
        Assert.Equal(("ssh", "198.51.100.1", ""), (ssh.Protocol, ssh.Target, ssh.Sid));
        Assert.Equal(("SSH", "198.51.100.1", "root"), Ticket(ssh.ClientAddress));
        Ticket((await portal.OpenByClientAsync(linux, Account(linux, "root"), files: true, NoQuestion, CancellationToken.None)).ClientAddress);
        Assert.Equal("这个账号没有开放 SFTP", (await Assert.ThrowsAsync<FortPortalException>(() => portal.OpenByClientAsync(linux, Account(linux, "ops"), files: true, NoQuestion, CancellationToken.None))).Message);
        await Assert.ThrowsAsync<FortPortalException>(() => portal.OpenAsync(linux, Account(linux, "root"), false, NoQuestion, CancellationToken.None));

        // A fixed name whose password is typed, and an account typed as a whole, for each protocol.
        var typed = await Machine(portal, "synthetic-linux-02");
        Ticket((await portal.OpenByClientAsync(typed, Account(typed, "root"), files: true, Type("ignored"), CancellationToken.None)).ClientAddress);
        Ticket((await portal.OpenDesktopAsync(typed, Account(typed, "[EMPTY]"), "", Type(" typed-user "), CancellationToken.None)).ClientAddress);
        var vnc = await Machine(portal, "synthetic-vnc-08");
        Ticket((await portal.OpenVncAsync(vnc, Account(vnc, "[EMPTY]"), "", Type(""), CancellationToken.None)).ClientAddress);
        var none = await Machine(portal, "synthetic-none-06");
        Ticket((await portal.OpenByClientAsync(none, Account(none, "[EMPTY]"), files: false, Type("someone"), CancellationToken.None)).ClientAddress);
        Assert.Equal([("root", true), ("[EMPTY]", false), ("[EMPTY]", false), ("[EMPTY]", false)], asked);

        // The portal user's own account, with the domain the portal gives; the bastion knows its password.
        var self = await Machine(portal, "synthetic-self-07");
        Ticket((await portal.OpenByClientAsync(self, Account(self, "[SELF]"), files: false, NoQuestion, CancellationToken.None)).ClientAddress);
        // Automatic, but for any protocol: only a missing name is asked.
        var any = await Machine(portal, "synthetic-any-10");
        Ticket((await portal.OpenDesktopAsync(any, Account(any, "svc"), "", NoQuestion, CancellationToken.None)).ClientAddress);
        person.Text = _ => "named";
        Ticket((await portal.OpenByClientAsync(any, Account(any, "[EMPTY]"), files: false, NoQuestion, CancellationToken.None)).ClientAddress);
        Assert.Equal("登录名", Assert.Single(person.Asked).Label);

        var opened = fixture.Stats().GetProperty("opened").EnumerateArray().Select(o => (o.GetProperty("automatic").GetBoolean(), o.GetProperty("protocol").GetString(), o.GetProperty("account").GetString())).ToArray();
        Assert.Equal([(true, "SSH", "root"), (true, "SFTP", "root"), (false, "SFTP", "root"), (false, "RDP", "typed-user"), (false, "VNC", ""), (false, "SSH", "someone"),
            (false, "SSH", "SYNTH\\synthetic-user"), (false, "RDP", "svc"), (false, "SSH", "named")], opened);
        AssertClean(fixture);
    }

    [Fact]
    public async Task AMachineThatWantsANoteIsOpenedOnlyWithOne()
    {
        using var fixture = Fixture();
        var (portal, person) = Client(fixture);
        using var __ = portal;
        await LogIn(portal);
        var machine = await Machine(portal, "synthetic-note-04");
        var root = Account(machine, "root");
        foreach (string? nothing in new[] { null, " " })
        {
            person.Text = _ => nothing;
            Assert.Equal("没有打开（没有填写运维备注）", (await Assert.ThrowsAsync<FortPortalException>(() => portal.OpenByClientAsync(machine, root, false, NoQuestion, CancellationToken.None))).Message);
        }
        person.Text = _ => new string('长', 257);
        Assert.Equal("运维备注最长 256 个字符", (await Assert.ThrowsAsync<FortPortalException>(() => portal.OpenByClientAsync(machine, root, false, NoQuestion, CancellationToken.None))).Message);
        Assert.Equal(0, Count(fixture, "opened"));

        person.Text = _ => " 例行巡检 a+b&c=100% ";
        Ticket((await portal.OpenByClientAsync(machine, root, false, NoQuestion, CancellationToken.None)).ClientAddress);
        Ticket((await portal.OpenByClientAsync(machine, root, true, (_, _, _) => Task.FromResult<FortCredentials?>(new("root", TargetPassword)), CancellationToken.None)).ClientAddress);
        // The portal user's own account gets its name in the page's dialog, and no password.
        var own = await Machine(portal, "synthetic-self-note-12");
        Assert.Equal("synthetic-user", Ticket((await portal.OpenByClientAsync(own, Account(own, "[SELF]"), false, NoQuestion, CancellationToken.None)).ClientAddress).User);
        Assert.All(person.Asked, a => Assert.Equal("运维备注", a.Label));
        Assert.All(fixture.Stats().GetProperty("opened").EnumerateArray(), o => Assert.Equal((false, "例行巡检 a+b&c=100%"), (o.GetProperty("automatic").GetBoolean(), o.GetProperty("note").GetString())));
        Assert.Equal(3, Count(fixture, "opened"));
        AssertClean(fixture);
    }

    [Fact]
    public async Task AQuestionLeftUnansweredOrAWrongPasswordOpensNothing()
    {
        using var fixture = Fixture();
        var (portal, _) = Client(fixture);
        using var __ = portal;
        await LogIn(portal);
        var machine = await Machine(portal, "synthetic-linux-02");
        var root = Account(machine, "root");
        Task<string> Failing(FortCredentials? answer) => Assert.ThrowsAsync<FortPortalException>(() => portal.OpenByClientAsync(machine, root, false, (_, _, _) => Task.FromResult(answer), CancellationToken.None)).ContinueWith(t => t.Result.Message, TaskScheduler.Default);
        Assert.Equal("没有打开（没有填写目标主机的账号和密码）", await Failing(null));
        Assert.Equal("目标主机的密码最长 256 个字符", await Failing(new("root", new string('x', 257))));
        Assert.Equal("堡垒机没有给出会话：目标主机密码不正确", await Failing(new("root", "wrong")));
        Assert.True(portal.IsSignedIn);
        Assert.Equal(0, Count(fixture, "opened"));
        AssertClean(fixture);
    }

    [Theory]
    [InlineData("SSO_TIME_DENIED", "当前时间不允许运维")]
    [InlineData("SSO_REQUEST_CREATED", "运维申请已创建")]
    [InlineData("SSO_CONNECTIONS_DENIED", "运维连接数已达到许可限制")]
    [InlineData("SSO_UNKNOWN", "堡垒机没有说明原因")]
    [InlineData("refusal", "请联系管理员")]
    [InlineData("bad-ticket", "不是能交给客户端的 sso:// 地址")]
    public async Task ARefusalIsSaidWithoutAddressesOrTickets(string fail, string says)
    {
        using var fixture = Fixture(fail);
        var (portal, _) = Client(fixture);
        using var __ = portal;
        await LogIn(portal);
        var machine = await Machine(portal, "synthetic-linux-01");
        string message = (await Assert.ThrowsAsync<FortPortalException>(() => portal.OpenByClientAsync(machine, Account(machine, "root"), false, NoQuestion, CancellationToken.None))).Message;
        Assert.Contains(says, message, StringComparison.Ordinal);
        foreach (string hidden in new[] { "203.0.113.7", "U1lOVEhFVElD", "calc.exe" }) Assert.DoesNotContain(hidden, message, StringComparison.Ordinal);
        AssertClean(fixture);
    }

    [Fact]
    public async Task AnEndedLoginIsToldAndCanBeginAgain()
    {
        using var fixture = Fixture();
        var (portal, _) = Client(fixture);
        using var __ = portal;
        await LogIn(portal);
        var machine = await Machine(portal, "synthetic-linux-01");
        fixture.Command("expire");
        var e = await Assert.ThrowsAsync<FortPortalException>(() => portal.OpenByClientAsync(machine, Account(machine, "root"), false, NoQuestion, CancellationToken.None));
        Assert.True(e.SignedOut);
        Assert.Equal("堡垒机登录已过期，请重新登录", e.Message);
        Assert.False(portal.IsSignedIn);
        await LogIn(portal);
        Assert.Equal(23, (await portal.ListAsync("", 1, 20, CancellationToken.None)).Total);
        AssertClean(fixture);
    }

    [Fact]
    public void PagesAreReadWithinLimits()
    {
        const string Token = "0123456789abcdef0123456789abcdef01234567";
        Assert.Equal(Token, HuaweiPortal.TokenOf($"<input id='other' value='x'><INPUT type=\"hidden\" value='{Token}' id='ctoken'/>"));
        Assert.Null(HuaweiPortal.TokenOf("<input id=\"ctoken\" value=\"\">"));
        Assert.Null(HuaweiPortal.TokenOf("<input id=\"ctoken\" value=\"not a token\">"));
        Assert.Null(HuaweiPortal.TokenOf(""));
        Assert.Equal("/captcha/a&b.jpg", HuaweiPortal.PictureOf("<img src=\"/logo.png\"><div class=\"x capimg\"><span></span><img alt='' src='/captcha/a&amp;b.jpg'></div>"));
        Assert.Equal("/captcha/c.jpg", HuaweiPortal.PictureOf("<img src=\"/captcha/c.jpg\" width=\"100\">", piece: true));
        Assert.Null(HuaweiPortal.PictureOf("<img src=\"/logo.png\">"));
        Assert.Null(HuaweiPortal.PictureOf("<div class=\"capimg\"></div>"));
        // A page made to be slow to read is only a page without what is looked for.
        string hostile = string.Concat(Enumerable.Repeat("<input <img <div capimg ", 200_000));
        var watch = System.Diagnostics.Stopwatch.StartNew();
        Assert.Null(HuaweiPortal.TokenOf(hostile));
        Assert.Null(HuaweiPortal.PictureOf(hostile));
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(5), watch.Elapsed.ToString());
    }

    [Fact]
    public void OnlyAnSsoAddressGoesToTheClient()
    {
        string ticket = Convert.ToBase64String(Encoding.ASCII.GetBytes("{\"NODE_COMMON\":{\"synthetic\":true}}"));
        Assert.Null(BastionVendor.ValidateDesktopAddress(BastionVendor.Huawei, "sso://" + ticket));
        foreach (string bad in new[] { "", "sso://", "sso://short", "SSO://" + ticket, "ssodb://" + ticket, "isomp://" + ticket, "http://" + ticket, "sso://" + ticket + "\n", "sso://" + ticket + " x",
            "sso://" + ticket + "\"", "sso://" + ticket + "'", "sso://" + ticket + "\0", "sso://" + ticket + "%20", "sso://" + ticket + "&calc", " sso://" + ticket, "sso://" + new string('A', 8193) })
            Assert.Equal("地址不是 sso://", BastionVendor.ValidateDesktopAddress(BastionVendor.Huawei, bad));
        Assert.True(BastionVendor.SessionsByClient(BastionVendor.Huawei));
        Assert.False(BastionVendor.SessionsByClient(BastionVendor.Fort));
        Assert.False(BastionVendor.SessionsByClient(BastionVendor.Yab));
        Assert.Equal(@"sso\shell\open\command", BastionVendor.DesktopClient(BastionVendor.Huawei)!.WindowsRegistrySubKey);
    }
}
