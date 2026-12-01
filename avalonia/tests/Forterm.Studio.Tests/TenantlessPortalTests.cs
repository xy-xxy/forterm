using System.Text.Json;
using Forterm.Studio.Services.Bastion;
using Xunit;

namespace Forterm.Studio.Tests;

/// <summary>The fort portal whose login page has no tenant (recorded 2026-11-30), against the stand-in portal in that mode
/// (tooling/fort_portal_fixture.py with FORT_TENANTLESS=1, 127.0.0.1 only): signatures in the headers, the user's way of
/// logging in asked first, the login's exact fields, the page's password checks, the vip and the encoded target account.
/// An account with a tenant still speaks the portal of 2026-11-27 (<see cref="FortPortalTests"/>).</summary>
public sealed class TenantlessPortalTests
{
    const string User = "synthetic-user", Password = "synthetic-password";
    /// <summary>A policy the synthetic password meets (it has no digit and one special character).</summary>
    const string Lenient = """{"fortPasswordLengthMin": 8, "fortPasswordLengthMax": 32, "fortDigitalLength": "0", "fortLowercaseLetterLength": "1", "fortCapitalLetterLength": "0", "fortSpecialCharactersLength": "1", "fortConsecutiveNum": "3"}""";

    static Task<string?> NoCode(CancellationToken _) => throw new Xunit.Sdk.XunitException("this portal asks for no code");
    static Task<FortCredentials?> NoQuestion(FortAccount a, bool fixedName, CancellationToken _) => throw new Xunit.Sdk.XunitException("nothing should be asked for " + a.Name);
    static Func<FortAccount, bool, CancellationToken, Task<FortCredentials?>> Answer(string user, string password) => (_, _, _) => Task.FromResult<FortCredentials?>(new FortCredentials(user, password));

    static LoopbackFixture Fort(params (string Name, string Value)[] settings)
    {
        var environment = new Dictionary<string, string> { ["FORT_TENANTLESS"] = "1" };
        foreach (var (name, value) in settings) environment[name] = value;
        return LoopbackFixture.Fort(environment);
    }

    static FortPortal Portal(LoopbackFixture fort) => new(new Uri($"https://127.0.0.1:{fort.Port}/fort/login"), fort.Fingerprint);

    static List<string> Strings(LoopbackFixture fort, string name) => fort.Stats().GetProperty(name).EnumerateArray().Select(c => c.GetString()!).ToList();

    static void Clean(LoopbackFixture fort)
    {
        var stats = fort.Stats();
        Assert.Empty(stats.GetProperty("badSignature").EnumerateArray());
        Assert.Empty(stats.GetProperty("badToken").EnumerateArray());
        Assert.Empty(stats.GetProperty("unsigned").EnumerateArray());
    }

    [Fact]
    public async Task LogsInListsAndOpensWithoutATenant()
    {
        using var fort = Fort(("FORT_SSH_PORT", "2222"));
        using var portal = Portal(fort);
        using var ct = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await portal.LoginAsync("", User, Password, NoCode, ct.Token);
        Assert.True(portal.IsSignedIn);
        Assert.Equal(2222, portal.SshPort);
        // In the order of the recorded login page: the cluster, setsctime(), the user's way of logging in, setsctime() again
        // right before the login, then what the page does with a login that went through.
        string[] order = ["GET /fort/login", "POST login/equipment/cluster_start_and_mode", "POST login/abc", "POST login/getUserCode", "POST login/abc", "POST login/do_login",
            "POST login/isWarn", "isWarn:form", "POST login/setReload2", "GET /fort/", "GET /fort/operation/sso/sso", "POST sso/get_sshd_port"];
        Assert.Equal(order, Strings(fort, "calls").Take(order.Length));
        Assert.Equal([User], Strings(fort, "userCodes"));
        Assert.DoesNotContain("POST login/setSeesionPwd", Strings(fort, "calls"));

        var first = await portal.ListAsync("", 1, 10, ct.Token);
        Assert.Equal((23, 3, 10), (first.Total, first.Pages, first.Assets.Count));
        // This version sends "id|:|name|;|id|:|name" (read the old way, every account had an empty id: 2026-12-01).
        Assert.Equal(["root", "$user", "corp/admin"], first.Assets[0].Accounts.Select(a => a.Name));
        Assert.Equal(["acc000000000000000000001", "usr000000000000000000001", "dom000000000000000000001"], first.Assets[0].Accounts.Select(a => a.Id));
        var asset = Assert.Single((await portal.ListAsync("synthetic-05", 1, 10, ct.Token)).Assets);

        // A preset account the portal keeps a password for: nothing asked, "undefined" sent, as the page does.
        var ssh = await portal.OpenAsync(asset, asset.Accounts[0], files: false, NoQuestion, ct.Token);
        Assert.Equal(("0f8fad5b-d9cb-469f-a165-70867728950e", "127.0.0.1", 2222, "192.0.2.5"), (ssh.Sid, ssh.Host, ssh.Port, ssh.Target));
        Assert.Equal([asset.Accounts[0].Id], Strings(fort, "noPass"));
        // $user: the target's account goes through encode64 like its password.
        bool? fixedName = null;
        var files = await portal.OpenAsync(asset, asset.Accounts[1], files: true, (_, f, _) => { fixedName = f; return Task.FromResult<FortCredentials?>(new("root", "synthetic-target")); }, ct.Token);
        Assert.False(fixedName);
        Assert.Equal(ssh.Sid, files.Sid);
        Assert.Equal(["root"], Strings(fort, "credentials"));
        var wrong = await Assert.ThrowsAsync<FortPortalException>(() => portal.OpenAsync(asset, asset.Accounts[1], files: false, Answer("root", "nope"), ct.Token));
        Assert.Contains("目标账号或密码错误", wrong.Message);
        // Characters the tenant portal's page would send unencoded are encoded here, as this page does.
        var odd = await Assert.ThrowsAsync<FortPortalException>(() => portal.OpenAsync(asset, asset.Accounts[1], files: false, Answer("root&ssoPwd=x", "synthetic-target"), ct.Token));
        Assert.Contains("目标账号或密码错误", odd.Message);

        var calls = Strings(fort, "calls");
        // The vip is asked right before every session (the fixture also checks that get_super_ip came just before).
        Assert.Equal(calls.Count(c => c is "POST sso/get_sso_cmd" or "POST sso/get_sso_ftp"), calls.Count(c => c == "POST equipment/get_super_ip"));
        Assert.Equal(2, fort.Stats().GetProperty("registered").GetArrayLength());
        Assert.Empty(Strings(fort, "strangers"));
        // An account without an id is not sent at all.
        int before = Strings(fort, "calls").Count;
        var nameless = await Assert.ThrowsAsync<FortPortalException>(() => portal.OpenAsync(asset, new FortAccount("", "root"), files: false, NoQuestion, ct.Token));
        Assert.Contains("没有给出这个账号的编号", nameless.Message);
        Assert.Equal(before, Strings(fort, "calls").Count);
        Clean(fort);
        await portal.LogoutAsync(ct.Token);
        Assert.False(portal.IsSignedIn);
        Assert.Equal(1, fort.Stats().GetProperty("logouts").GetInt32());
        Clean(fort);
    }

    /// <summary>Each version's page splits <c>fortAccounts</c> its own way: "|" and ":" with a tenant, "|;|" and "|:|"
    /// without (where a name may hold ":" and "|"); an entry without an id opens nothing and is left out.</summary>
    [Theory]
    [InlineData(true, "a1|:|root|;|a2|:|$user", "a1=root,a2=$user")]
    [InlineData(true, "a1|:|x:y|z|;|a2|:|corp/admin", "a1=x:y|z,a2=corp/admin")]
    [InlineData(true, "a1|:|root|:|more", "a1=root")]
    [InlineData(true, "a1:root|a2:$user", "")]
    [InlineData(true, "|:|root|;|a2|:|", "a2=")]
    [InlineData(true, "a1", "")]
    [InlineData(true, "", "")]
    [InlineData(false, "a1:root|a2:$user", "a1=root,a2=$user")]
    [InlineData(false, "a1:root||a2:corp/admin", "a1=root,a2=corp/admin")]
    [InlineData(false, "", "")]
    public void TheAccountsAreReadAsEachPageReadsThem(bool tenantless, string text, string expected) =>
        Assert.Equal(expected, string.Join(",", FortPortal.Accounts(text, tenantless).Select(a => a.Id + "=" + a.Name)));

    /// <summary>Where the portal keeps no password for a preset account, it is asked; the page fills in the account's name
    /// with its first "/" as a backslash, and sends it encoded.</summary>
    [Fact]
    public async Task APresetAccountIsSentAsThePageFillsItIn()
    {
        using var fort = Fort(("FORT_FAIL", "no-pass"));
        using var portal = Portal(fort);
        using var ct = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await portal.LoginAsync("", User, Password, NoCode, ct.Token);
        var asset = (await portal.ListAsync("", 1, 10, ct.Token)).Assets[0];
        var names = new List<bool>();
        Task<FortCredentials?> Typed(FortAccount a, bool f, CancellationToken _) { names.Add(f); return Task.FromResult<FortCredentials?>(new("ignored", "synthetic-target")); }
        await portal.OpenAsync(asset, asset.Accounts[0], false, Typed, ct.Token);
        await portal.OpenAsync(asset, asset.Accounts[2], true, Typed, ct.Token);
        Assert.Equal([true, true], names);
        Assert.Equal(["root", "corp\\admin"], Strings(fort, "credentials"));
        Clean(fort);
    }

    /// <summary>"127.0.0.1" from get_super_ip means the portal's own address; another IP address is where the page opens
    /// the session; anything else opens nothing.</summary>
    [Theory]
    [InlineData("127.0.0.1", "127.0.0.1", null)]
    [InlineData("127.0.0.2", "127.0.0.2", null)]
    [InlineData("::1", "::1", null)]
    [InlineData("fort.example", null, "不是 IP 地址")]
    [InlineData("1", null, "不是 IP 地址")]
    [InlineData("fe80::1%a", null, "不是 IP 地址")]
    public async Task TheVipIsWhereTheSessionOpens(string vip, string? host, string? refused)
    {
        using var fort = Fort(("FORT_VIP", vip));
        using var portal = Portal(fort);
        using var ct = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await portal.LoginAsync("", User, Password, NoCode, ct.Token);
        var asset = (await portal.ListAsync("", 1, 10, ct.Token)).Assets[0];
        if (refused == null) Assert.Equal(host, (await portal.OpenAsync(asset, asset.Accounts[0], false, NoQuestion, ct.Token)).Host);
        else
        {
            Assert.Contains(refused, (await Assert.ThrowsAsync<FortPortalException>(() => portal.OpenAsync(asset, asset.Accounts[0], false, NoQuestion, ct.Token))).Message);
            Assert.DoesNotContain("POST sso/get_sso_cmd", Strings(fort, "calls"));
        }
    }

    /// <summary>The page has no error handler for cluster_start_and_mode: a failed answer there is passed over. A list
    /// that is not an object is said, not thrown as a program error.</summary>
    [Fact]
    public async Task WhatThePagePassesOverIsPassedOver()
    {
        using (var fort = Fort(("FORT_FAIL", "cluster-error")))
        using (var portal = Portal(fort))
        {
            await portal.LoginAsync("", User, Password, NoCode, CancellationToken.None);
            Assert.True(portal.IsSignedIn);
        }
        using (var fort = Fort(("FORT_FAIL", "array-answer")))
        using (var portal = Portal(fort))
        {
            await portal.LoginAsync("", User, Password, NoCode, CancellationToken.None);
            Assert.Contains("没有返回资产列表", (await Assert.ThrowsAsync<FortPortalException>(() => portal.ListAsync("", 1, 10, CancellationToken.None))).Message);
        }
    }

    /// <summary>The page stops at any errorMessage of a session's answer, also an empty one, and opens nothing.</summary>
    [Fact]
    public async Task AnEmptyErrorMessageStopsTheSession()
    {
        using var fort = Fort(("FORT_FAIL", "empty-error"));
        using var portal = Portal(fort);
        using var ct = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await portal.LoginAsync("", User, Password, NoCode, ct.Token);
        var asset = (await portal.ListAsync("", 1, 10, ct.Token)).Assets[0];
        Assert.Contains("没有给出会话", (await Assert.ThrowsAsync<FortPortalException>(() => portal.OpenAsync(asset, asset.Accounts[0], false, NoQuestion, ct.Token))).Message);
        Assert.Equal(0, fort.Stats().GetProperty("registered").GetArrayLength());
    }

    /// <summary>The page submits nothing with "false" in it (its check for a failed getLoginData()), so a user name with
    /// it is not sent; one with characters that would add a field is refused as on the tenant portal.</summary>
    [Theory]
    [InlineData("falsetto", "false")]
    [InlineData("synthetic-user&flag=1", "用户名里有")]
    public async Task AUserNameThePageWouldNotSendIsNotSent(string user, string said)
    {
        using var fort = Fort();
        using var portal = Portal(fort);
        using var ct = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        Assert.Contains(said, (await Assert.ThrowsAsync<FortPortalException>(() => portal.LoginAsync("", user, Password, NoCode, ct.Token))).Message);
        Assert.Equal(0, fort.Stats().GetProperty("logins").GetInt32());
    }

    /// <summary>What the page stops at stops here too; a login the portal had let in is left again; a refused one is
    /// followed by setSeesionPwd, as the page does.</summary>
    [Theory]
    [InlineData("password", "登录失败：用户名或密码错误！", 0, true)]
    [InlineData("svs", "认证服务器初始化失败", 0, false)]
    [InlineData("cluster", "集群部署", 0, false)]
    [InlineData("no-usercode", "请在账户里填写租户", 0, false)]
    [InlineData("usercode-redirect", "请在账户里填写租户", 0, false)]
    [InlineData("no-error-list", "没有 errorList", 1, false)]
    [InlineData("code-object", "第二步验证（二步验证码）", 1, false)]
    [InlineData("session-warn", "其他登录会话", 1, false)]
    [InlineData("change-password", "要求先修改密码（密码超过有效期）", 1, false)]
    [InlineData("admin-ip", "没有让这次登录继续：不允许从这个地址登录", 1, false)]
    public async Task ARefusedLoginSaysWhy(string fail, string said, int logouts, bool sessionPwd)
    {
        using var fort = Fort(("FORT_FAIL", fail));
        using var portal = Portal(fort);
        using var ct = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var e = await Assert.ThrowsAsync<FortPortalException>(() => portal.LoginAsync("", User, Password, NoCode, ct.Token));
        Assert.Contains(said, e.Message);
        Assert.False(portal.IsSignedIn);
        Assert.Equal(logouts, fort.Stats().GetProperty("logouts").GetInt32());
        var calls = Strings(fort, "calls");
        Assert.Equal(sessionPwd, calls.Contains("POST login/setSeesionPwd"));
        Assert.DoesNotContain("POST login/setReload2", calls);
        Assert.Equal(fail is "svs" or "cluster" or "no-usercode" or "usercode-redirect" ? 0 : 1, fort.Stats().GetProperty("logins").GetInt32());
    }

    /// <summary>Only "用户名+密码" was recorded: any other way to log in is named and not attempted, and a second step the
    /// portal asks for after the password is not attempted either (that half login is left again).</summary>
    [Theory]
    [InlineData("FORT_AUTH_CODE", "16-", "认证方式（代码 16-）还没有适配", 0, 0)]
    [InlineData("FORT_AUTH_CODE", "128-2-4", "USB Key", 0, 0)]
    [InlineData("FORT_CODE_INCLUDE", "64", "第二步验证（短信验证码）", 1, 1)]
    [InlineData("FORT_CODE_INCLUDE", "8", "第二步验证（二步验证码）", 1, 1)]
    public async Task OtherWaysToLogInAreSaid(string setting, string value, string said, int logins, int logouts)
    {
        using var fort = Fort((setting, value), ("FORT_MODE2", "4"));
        using var portal = Portal(fort);
        using var ct = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        Assert.Contains(said, (await Assert.ThrowsAsync<FortPortalException>(() => portal.LoginAsync("", User, Password, NoCode, ct.Token))).Message);
        Assert.Equal(logins, fort.Stats().GetProperty("logins").GetInt32());
        Assert.Equal(logouts, fort.Stats().GetProperty("logouts").GetInt32());
        Assert.False(portal.IsSignedIn);
        // A user the portal does not know has no way at all.
        Assert.Contains("没有给出这个账号的认证方式", (await Assert.ThrowsAsync<FortPortalException>(() => portal.LoginAsync("", "someone-else", Password, NoCode, ct.Token))).Message);
    }

    /// <summary>With codeInclude1 "2" the page checks the password against the portal's policy and its list of passwords
    /// that are too simple (loaded as the page loads it), and asks for a new one where it fails.</summary>
    [Theory]
    [InlineData(null, null, null, true)]
    [InlineData("""{"fortPasswordLengthMin": 8, "fortDigitalLength": "1"}""", null, "密码数字长度不符合当前密码策略", false)]
    [InlineData(Lenient, "weak", "密码过于简单", true)]
    [InlineData(Lenient, "no-list", "弱密码表", true)]
    public async Task ThePagesPasswordChecksApply(string? policy, string? fail, string? said, bool listRead)
    {
        var settings = new List<(string, string)> { ("FORT_CODE_INCLUDE1", "2"), ("FORT_POLICY", policy ?? Lenient) };
        if (fail == "weak") settings.Add(("FORT_FAIL", "weak"));
        if (fail == "no-list") settings.Add(("FORT_NO_WEAK_LIST", "1"));
        using var fort = Fort([.. settings]);
        using var portal = Portal(fort);
        using var ct = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        if (said == null)
        {
            await portal.LoginAsync("", User, Password, NoCode, ct.Token);
            Assert.True(portal.IsSignedIn);
            Assert.Contains("isWarn:form", Strings(fort, "calls"));
        }
        else
        {
            Assert.Contains(said, (await Assert.ThrowsAsync<FortPortalException>(() => portal.LoginAsync("", User, Password, NoCode, ct.Token))).Message);
            Assert.Equal(1, fort.Stats().GetProperty("logouts").GetInt32());
            Assert.DoesNotContain("POST login/isWarn", Strings(fort, "calls"));
        }
        Assert.Equal(listRead, Strings(fort, "calls").Contains("GET /fort/trust/js/common/mapUtil.js"));
        Clean(fort);
    }

    static JsonElement Answer(string json) => JsonDocument.Parse(json).RootElement.Clone();

    const string Strict = "\"fortPasswordStrategy\": {\"fortPasswordLengthMin\": 8, \"fortPasswordLengthMax\": 16, \"fortCapitalLetterLength\": \"1\", \"fortLowercaseLetterLength\": \"1\", \"fortDigitalLength\": \"1\", \"fortSpecialCharactersLength\": \"1\", \"fortConsecutiveNum\": \"3\"}";

    /// <summary>openEditPWD()'s checks with JavaScript's comparisons, quirks included: no lower-case letter at all passes the
    /// lower-case check, a missing number is no limit, a null "连续" limit stops any password with a letter or digit.</summary>
    [Theory]
    [InlineData("{" + Strict + "}", "alice", "Abcdef1!", null)]
    [InlineData("{" + Strict + "}", "alice", "ABCDEFG1!", null)]
    [InlineData("{" + Strict + "}", "alice", "Abc1!", "密码长度")]
    [InlineData("{" + Strict + "}", "alice", "Abcdefgh1!xyzuvwq", "密码长度")]
    [InlineData("{" + Strict + "}", "alice", "abcdefg1!", "大写字母")]
    [InlineData("{" + Strict + "}", "alice", "Abcdefgh!", "数字长度")]
    [InlineData("{" + Strict + "}", "alice", "Abcdefg12", "特殊符号")]
    [InlineData("{" + Strict + "}", "alice", "Abbbb1!xyz", "连续出现")]
    [InlineData("{" + Strict + "}", "alice", "xAlice1!x", "包含账号")]
    [InlineData("{" + Strict + "}", "alice", "Sangfor1!", "sangfor")]
    [InlineData("{" + Strict + ", \"fortForbiddenCharacter\": [{\"fortForbiddenCharacterValue\": \" abc \"}]}", "alice", "xabcdE1!", "禁用关键字")]
    [InlineData("{" + Strict + ", \"fortForbiddenCharacter\": [{\"other\": 1}]}", "alice", "Abcdef1!", "禁用字符不完整")]
    [InlineData("{" + Strict + ", \"fortPeriod\": 1}", "alice", "Abcdef1!", "首次登录")]
    [InlineData("{" + Strict + ", \"fortInitializePassword\": null}", "alice", "Abcdef1!", null)]
    [InlineData("{" + Strict + ", \"fortInitializePassword\": \"1\"}", "alice", "Abcdef1!", "首次登录")]
    [InlineData("{" + Strict + ", \"fortAdmin\": \"1\"}", "alice", "Abcdef1!", "初始化用户")]
    [InlineData("{" + Strict + ", \"fortAdminIp\": null}", "alice", "Abcdef1!", "没有让这次登录继续：（没有说明）")]
    [InlineData("""{"fortPasswordStrategy": {"fortConsecutiveNum": null}}""", "alice", "Abcdef1!", "连续出现")]
    [InlineData("""{"fortPasswordStrategy": {"fortConsecutiveNum": "0"}}""", "alice", "aaaaaaaa", null)]
    [InlineData("""{"fortPasswordStrategy": {}}""", "alice", "a", null)]
    [InlineData("""{"errorList": []}""", "alice", "Abcdef1!", "没有密码策略")]
    [InlineData("""{"fortPasswordStrategy": {}, "fortForbiddenCharacter": "x"}""", "alice", "Abcdef1!", "禁用字符不完整")]
    [InlineData("""{"fortPasswordStrategy": {}, "fortForbiddenCharacter": ""}""", "alice", "Abcdef1!", null)]
    [InlineData("""{"fortPasswordStrategy": {"fortPasswordLengthMin": "0x10"}}""", "alice", "Abcdef1!", "密码长度")]
    [InlineData("""{"fortPasswordStrategy": {"fortPasswordLengthMin": "infinity"}}""", "alice", "Abcdef1!", null)]
    [InlineData("""{"fortPasswordStrategy": {"fortPasswordLengthMin": "Infinity"}}""", "alice", "Abcdef1!", "密码长度")]
    [InlineData("""{"fortPasswordStrategy": {"fortPasswordLengthMin": " 9 "}}""", "alice", "Abcdef1!", "密码长度")]
    [InlineData("""{"fortPasswordStrategy": {"fortPasswordLengthMin": "9a"}}""", "alice", "Abcdef1!", null)]
    [InlineData("""{"fortPasswordStrategy": {}, "fortPeriod": "1.0"}""", "alice", "Abcdef1!", null)]
    [InlineData("""{"fortPasswordStrategy": {}, "fortPeriod": 1.0}""", "alice", "Abcdef1!", "首次登录")]
    public void ThePolicyIsCheckedAsThePageDoes(string answer, string user, string password, string? said)
    {
        string? stop = FortPortal.PasswordPolicyStop(Answer(answer), user, password);
        if (said == null) Assert.Null(stop);
        else Assert.Contains(said, stop);
    }

    /// <summary>getPassword(): the list is read from that function only, its escapes undone, and a password is rewritten
    /// as the list is before it is looked up.</summary>
    [Fact]
    public void TheListOfSimplePasswordsIsReadAndUsedAsThePageDoes()
    {
        const string script = """var a=1;function getPassword(u){var t=u.replace(/;:;/g,"aaaaa"),u=new Map;return u.put("Weak;:;2024",""),u.put("mail;ooo;",""),u.put("qAz",""),u.put("say \"hi\"",""),u.get(t)}function other(){u.put("outside","")}""";
        var list = FortPortal.WeakList(script);
        Assert.Equal(new HashSet<string>(["Weak;:;2024", "mail;ooo;", "qAz", "say \"hi\""]), list.ToHashSet());
        Assert.Empty(FortPortal.WeakList("function other(){u.put(\"x\",\"\")}"));
        Assert.True(FortPortal.IsWeak("Weak@2024", list));
        Assert.True(FortPortal.IsWeak("mail.com", list));
        // ".com" is a regular expression there: any character before "com".
        Assert.True(FortPortal.IsWeak("mailxcom", list));
        Assert.False(FortPortal.IsWeak("Weak;:;2024", list));
        Assert.True(FortPortal.IsWeak("qAz", list));
        Assert.False(FortPortal.IsWeak("outside", list));
        // The page's Map is a plain object: what every object has counts as listed.
        Assert.True(FortPortal.IsWeak("toString", list));
        Assert.True(FortPortal.IsWeak("constructor", list));
    }
}
