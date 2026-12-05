using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace Forterm.Studio.Services.Bastion;

/// <summary>Request/field encryption and header nonce of the Yab (<c>/3.0/</c>) cloud bastion portal's web script (<c>IqIL</c>):
/// AES-128-CBC (PKCS7) with the 16-character ASCII IV split into two 8-character halves around the first 8 Base64 characters
/// of the ciphertext, and lower-case SHA-256 of <c>random16 + timestampMs</c> for the <c>nonce</c> header.</summary>
public static class YabCrypto
{
    public const string DefaultKey = "EkLWDIjRJlC1lB9s";
    const string Alphabet = "ABCDEFGHJKMNPQRSTWXYZabcdefhijkmnprstwxyz2345678";
    static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    public static string RandomString(int length = 16)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(length);
        return string.Create(length, Alphabet, static (span, chars) =>
        {
            for (int i = 0; i < span.Length; i++) span[i] = chars[RandomNumberGenerator.GetInt32(chars.Length)];
        });
    }

    public static string Encrypt(string plaintext, string key = DefaultKey, string? iv = null)
    {
        ArgumentNullException.ThrowIfNull(plaintext);
        ArgumentNullException.ThrowIfNull(key);
        byte[] keyBytes = Encoding.UTF8.GetBytes(key);
        if (keyBytes.Length != 16) throw new ArgumentException("AES 密钥必须是 16 字节", nameof(key));
        iv ??= RandomString(16);
        if (iv.Length != 16 || !iv.All(ch => ch is >= '!' and <= '~'))
            throw new ArgumentException("AES 初始向量必须是 16 位可见非空白 ASCII 字符", nameof(iv));
        using var aes = Aes.Create();
        aes.Key = keyBytes;
        byte[] encrypted = aes.EncryptCbc(Encoding.UTF8.GetBytes(plaintext), Encoding.ASCII.GetBytes(iv), PaddingMode.PKCS7);
        string ct = Convert.ToBase64String(encrypted);
        return string.Concat(iv.AsSpan(0, 8), ct.AsSpan(0, 8), iv.AsSpan(8, 8), ct.AsSpan(8));
    }

    public static string Decrypt(string cipher, string key = DefaultKey)
    {
        if (key == null || Encoding.UTF8.GetByteCount(key) != 16) throw new ArgumentException("AES 密钥必须是 16 字节", nameof(key));
        if (cipher == null || cipher.Length < 24) throw new FormatException("密文长度不足");
        string iv = string.Concat(cipher.AsSpan(0, 8), cipher.AsSpan(16, 8));
        if (iv.Length != 16 || !iv.All(ch => ch is >= '!' and <= '~'))
            throw new FormatException("密文初始向量无效");
        byte[] ivBytes = Encoding.ASCII.GetBytes(iv);
        string ct = string.Concat(cipher.AsSpan(8, 8), cipher.AsSpan(24));
        if (ct.Any(char.IsWhiteSpace)) throw new FormatException("密文包含空白字符");
        byte[] cipherBytes = Convert.FromBase64String(ct);
        if (cipherBytes.Length == 0 || cipherBytes.Length % 16 != 0) throw new CryptographicException("密文长度不是分组大小的整数倍");
        using var aes = Aes.Create();
        aes.Key = Encoding.UTF8.GetBytes(key);
        byte[] plainBytes = aes.DecryptCbc(cipherBytes, ivBytes, PaddingMode.PKCS7);
        try { return StrictUtf8.GetString(plainBytes); }
        catch (DecoderFallbackException e) { throw new CryptographicException("解密结果不是有效的 UTF-8 文本", e); }
    }

    public static string Nonce(string random16, long timestampMs)
    {
        ArgumentNullException.ThrowIfNull(random16);
        byte[] bytes = Encoding.UTF8.GetBytes(random16 + timestampMs.ToString(CultureInfo.InvariantCulture));
        return Convert.ToHexStringLower(SHA256.HashData(bytes));
    }
}
