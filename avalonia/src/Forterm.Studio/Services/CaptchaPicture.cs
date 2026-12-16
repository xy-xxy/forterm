using Avalonia.Media.Imaging;

namespace Forterm.Studio.Services;

/// <summary>A captcha's picture on its way from a bastion portal to the user's eyes: it is only checked and drawn, never
/// read by the program.</summary>
public static class CaptchaPicture
{
    /// <summary>What may be decoded: a captcha is some hundred pixels wide, and the picture comes from a server.</summary>
    internal const int MostSide = 2000, MostPixels = 1_000_000;

    /// <summary>The first bytes of a JPEG, PNG, GIF or BMP.</summary>
    public static bool LooksLikePicture(ReadOnlySpan<byte> bytes) =>
        bytes.StartsWith((ReadOnlySpan<byte>)[0xFF, 0xD8, 0xFF]) || bytes.StartsWith((ReadOnlySpan<byte>)[0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A])
        || bytes.StartsWith("GIF8"u8) || bytes.StartsWith("BM"u8);

    /// <summary>Null when it is no picture, or one too large to be a captcha (told from its header, before decoding).</summary>
    public static Bitmap? Decode(byte[] bytes)
    {
        if (!LooksLikePicture(bytes)) return null;
        try
        {
            using (var header = new MemoryStream(bytes, writable: false))
            using (var codec = SkiaSharp.SKCodec.Create(header))
                if (codec?.Info is not { Width: > 0 and <= MostSide, Height: > 0 and <= MostSide } info || (long)info.Width * info.Height > MostPixels) return null;
            using var stream = new MemoryStream(bytes, writable: false);
            return new Bitmap(stream);
        }
        catch (Exception e) when (e is IOException or ArgumentException or InvalidOperationException or NotSupportedException) { return null; }
    }
}
