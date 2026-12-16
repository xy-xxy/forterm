using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using Forterm.Studio.Services.Bastion;
using Xunit;

namespace Forterm.Studio.Tests;

/// <summary><see cref="HuaweiCrypto"/>: what the portal's scripts do to the password (<c>$1.</c>, 16 characters, Base64 of
/// RC4) and to every value they send. The RC4 vectors are the published ones.</summary>
public sealed class HuaweiCryptoTests
{
    static string Hex(string key, string text)
    {
        byte[] data = Encoding.Latin1.GetBytes(text);
        HuaweiCrypto.Rc4(Encoding.ASCII.GetBytes(key), data);
        return Convert.ToHexString(data);
    }

    [Theory]
    [InlineData("Key", "Plaintext", "BBF316E8D940AF0AD3")]
    [InlineData("Wiki", "pedia", "1021BF0420")]
    [InlineData("Secret", "Attack at dawn", "45A01F645FC35B383552544B9BF5")]
    public void Rc4MatchesThePublishedVectors(string key, string text, string expected) => Assert.Equal(expected, Hex(key, text));

    [Fact]
    public void ThePasswordIsTheKeyAndTheBase64OfRc4()
    {
        const string Key = "ABCDEFGHJKMNPQRS", Password = "synthetic+P/ss=50% &1";
        string encoded = HuaweiCrypto.EncodePassword(Password, Key);
        Assert.StartsWith("$1." + Key, encoded, StringComparison.Ordinal);
        byte[] bytes = Convert.FromBase64String(encoded[(3 + 16)..]);
        Assert.Equal(Password.Length, bytes.Length);
        Assert.Equal(Hex(Key, Password), Convert.ToHexString(bytes));
        HuaweiCrypto.Rc4(Encoding.ASCII.GetBytes(Key), bytes);
        Assert.Equal(Password, Encoding.Latin1.GetString(bytes));

        // A new key every time, of the scripts' characters.
        string one = HuaweiCrypto.EncodePassword(Password), two = HuaweiCrypto.EncodePassword(Password);
        Assert.NotEqual(one, two);
        Assert.Matches(new Regex(@"^\$1\.[ABCDEFGHJKMNPQRSTWXYZabcdefhijkmnprstwxyz2-8]{16}[A-Za-z0-9+/]+={0,2}\z"), one);
        // A character of one byte is that byte, as charCodeAt gives it; anything beyond cannot be sent.
        Assert.Equal(3 + 16 + 4, HuaweiCrypto.EncodePassword("é", Key).Length);
        Assert.True(HuaweiCrypto.CanEncode("pÿ"));
        Assert.False(HuaweiCrypto.CanEncode("密码"));
        Assert.Throws<ArgumentException>(() => HuaweiCrypto.EncodePassword("密码", Key));
        Assert.Throws<ArgumentException>(() => HuaweiCrypto.EncodePassword(Password, "short"));
        Assert.DoesNotContain("密", Assert.Throws<ArgumentException>(() => HuaweiCrypto.EncodePassword("密钥x", Key)).Message.Replace("密码", "", StringComparison.Ordinal));
    }

    [Fact]
    public void ValuesAreEncodedTwiceAndTheTokenOnce()
    {
        Assert.Equal("!'()*-._~%24%2F%3D%2B%20%26%E4%B8%BB", HuaweiCrypto.EncodeComponent("!'()*-._~$/=+ &主"));
        string form = HuaweiCrypto.Form([new("dip", "198.51.100.1"), new("description", "a b+c&主"), new("pwd", "")], "tok-en_1");
        Assert.Equal("dip=198.51.100.1&description=a%2520b%252Bc%2526%25E4%25B8%25BB&pwd=&ctoken=tok-en_1", form);
        // What a form reader gets, decoded once more, is the value again.
        Assert.Equal("a b+c&主", Uri.UnescapeDataString(WebUtility.UrlDecode(form.Split('&')[1]["description=".Length..])));
        Assert.Equal("a=1", HuaweiCrypto.Form([new("a", "1")], null));
    }
}
