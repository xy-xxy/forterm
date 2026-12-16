using System.Security.Cryptography;
using System.Text;

namespace Forterm.Studio.Services.Bastion;

/// <summary>How the Huawei bastion portal's own scripts encode what they send (read from its static scripts, 2026-12-16):
/// <c>AC.encodeFormPwd</c> for the login password (<c>"$1." + key + btoa(rc4(key, password))</c> with 16 random characters
/// as the key) and <c>AC.ajaxParamEncode</c>, which URL-encodes every value once more than the form itself does.
/// RC4 with the key beside it hides nothing: what protects the password is TLS with the pinned certificate.</summary>
public static class HuaweiCrypto
{
    public const string Prefix = "$1.";
    public const int KeyLength = 16;

    /// <summary><c>AC.encodeFormPwd</c>. The scripts work on UTF-16 units and put each into one byte: a character beyond
    /// U+00FF cannot be sent that way (the page itself would send something else), so it is refused.</summary>
    public static string EncodePassword(string password, string? key = null)
    {
        ArgumentNullException.ThrowIfNull(password);
        // The scripts' AC.randomStr uses the same characters as the other portal's.
        key ??= YabCrypto.RandomString(KeyLength);
        if (key.Length != KeyLength || !key.All(char.IsAsciiLetterOrDigit)) throw new ArgumentException("RC4 密钥必须是 16 位字母或数字", nameof(key));
        if (!CanEncode(password)) throw new ArgumentException("密码里有堡垒机网页无法发送的字符", nameof(password));
        byte[] bytes = Encoding.Latin1.GetBytes(password);
        try
        {
            Rc4(Encoding.ASCII.GetBytes(key), bytes);
            return Prefix + key + Convert.ToBase64String(bytes);
        }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    public static bool CanEncode(string password) => password.All(c => c <= 0xFF);

    /// <summary>RC4 in place (its own inverse).</summary>
    internal static void Rc4(ReadOnlySpan<byte> key, Span<byte> data)
    {
        Span<byte> s = stackalloc byte[256];
        for (int i = 0; i < 256; i++) s[i] = (byte)i;
        for (int i = 0, j = 0; i < 256; i++)
        {
            j = (j + s[i] + key[i % key.Length]) & 255;
            (s[i], s[j]) = (s[j], s[i]);
        }
        for (int n = 0, i = 0, j = 0; n < data.Length; n++)
        {
            i = (i + 1) & 255;
            j = (j + s[i]) & 255;
            (s[i], s[j]) = (s[j], s[i]);
            data[n] ^= s[(s[i] + s[j]) & 255];
        }
    }

    /// <summary>JavaScript's <c>encodeURIComponent</c>: as <see cref="Uri.EscapeDataString(string)"/>, but <c>!'()*</c> stay.</summary>
    public static string EncodeComponent(string text) =>
        Uri.EscapeDataString(text).Replace("%21", "!", StringComparison.Ordinal).Replace("%27", "'", StringComparison.Ordinal)
            .Replace("%28", "(", StringComparison.Ordinal).Replace("%29", ")", StringComparison.Ordinal).Replace("%2A", "*", StringComparison.Ordinal);

    /// <summary>The fields as the page sends them: every value through <c>encodeURIComponent</c> (<c>ajaxParamEncode</c>),
    /// except <paramref name="token"/> (its <c>ctoken</c>, added last and as it is), then jQuery's form encoding.</summary>
    public static string Form(IEnumerable<KeyValuePair<string, string>> fields, string? token)
    {
        var all = fields.Select(f => (f.Key, Value: EncodeComponent(f.Value)));
        if (token != null) all = all.Append((Key: "ctoken", Value: token));
        return string.Join("&", all.Select(f => EncodeComponent(f.Key) + "=" + EncodeComponent(f.Value))).Replace("%20", "+", StringComparison.Ordinal);
    }
}
