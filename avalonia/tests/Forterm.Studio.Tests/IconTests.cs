using System.Buffers.Binary;
using System.Diagnostics;
using Avalonia.Headless.XUnit;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Forterm.Studio.ViewModels;
using Forterm.Studio.Views;
using SkiaSharp;
using Xunit;

namespace Forterm.Studio.Tests;

/// <summary>The program's icon (tooling/make-icon.py): its container, what is drawn in it, and that the script still draws it.</summary>
public sealed class IconTests
{
    static readonly int[] Sizes = [16, 20, 24, 32, 40, 48, 64, 128, 256];
    static readonly byte[] PngMark = [0x89, (byte)'P', (byte)'N', (byte)'G', 13, 10, 26, 10];

    /// <summary>One size of an icon file: straight RGBA, from the top.</summary>
    sealed record Picture(int Size, bool IsPng, byte[] Pixels)
    {
        public (int R, int G, int B, int A) this[int x, int y] { get { int i = 4 * (y * Size + x); return (Pixels[i], Pixels[i + 1], Pixels[i + 2], Pixels[i + 3]); } }
        /// <summary>The pixel at a place given in the square of 1024 that the script measures in.</summary>
        public (int R, int G, int B, int A) At(double x, double y) => this[(int)(x * Size / 1024), (int)(y * Size / 1024)];
    }

    static byte[] Shipped()
    {
        using var stream = AssetLoader.Open(new Uri("avares://Forterm/Assets/forterm.ico"));
        using var copy = new MemoryStream();
        stream.CopyTo(copy);
        return copy.ToArray();
    }

    /// <summary>Reads the file as strictly as an old icon reader: every image where the list says, one after the other, nothing left over.</summary>
    static List<Picture> Read(byte[] ico)
    {
        Assert.Equal([0, 0, 1, 0], ico[..4]);
        int count = BinaryPrimitives.ReadUInt16LittleEndian(ico.AsSpan(4)), next = 6 + 16 * count;
        var all = new List<Picture>();
        for (int i = 0; i < count; i++)
        {
            var entry = ico.AsSpan(6 + 16 * i, 16);
            int size = entry[0] == 0 ? 256 : entry[0], length = BinaryPrimitives.ReadInt32LittleEndian(entry[8..]);
            Assert.Equal(entry[0], entry[1]);
            Assert.Equal(1, BinaryPrimitives.ReadUInt16LittleEndian(entry[4..]));
            Assert.Equal(32, BinaryPrimitives.ReadUInt16LittleEndian(entry[6..]));
            Assert.Equal(next, BinaryPrimitives.ReadInt32LittleEndian(entry[12..]));
            var data = ico.AsSpan(next, length).ToArray();
            next += length;
            bool png = data.AsSpan().StartsWith(PngMark);
            all.Add(new(size, png, png ? Png(data, size) : Bmp(data, size)));
        }
        Assert.Equal(ico.Length, next);
        return all;
    }

    static byte[] Png(byte[] data, int size)
    {
        Assert.Equal(size, BinaryPrimitives.ReadInt32BigEndian(data.AsSpan(16)));
        Assert.Equal(size, BinaryPrimitives.ReadInt32BigEndian(data.AsSpan(20)));
        Assert.Equal([8, 6], data[24..26]); // eight bits, RGBA
        using var bitmap = SKBitmap.Decode(data, new SKImageInfo(size, size, SKColorType.Rgba8888, SKAlphaType.Unpremul));
        Assert.NotNull(bitmap);
        return bitmap.Bytes;
    }

    static byte[] Bmp(byte[] data, int size)
    {
        Assert.Equal(40, BinaryPrimitives.ReadInt32LittleEndian(data));
        Assert.Equal(size, BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(4)));
        Assert.Equal(2 * size, BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(8))); // the picture and its mask
        Assert.Equal(32, BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(14)));
        int mask = (size + 31) / 32 * 4 * size;
        Assert.Equal(40 + 4 * size * size + mask, data.Length);
        Assert.All(data[^mask..], b => Assert.Equal(0, b));
        var pixels = new byte[4 * size * size];
        for (int y = 0; y < size; y++)
            for (int x = 0; x < size; x++)
            {
                int from = 40 + 4 * ((size - 1 - y) * size + x), to = 4 * (y * size + x);
                (pixels[to], pixels[to + 1], pixels[to + 2], pixels[to + 3]) = (data[from + 2], data[from + 1], data[from], data[from + 3]);
            }
        return pixels;
    }

    static void Near((int R, int G, int B, int A) expected, (int R, int G, int B, int A) actual, int by) =>
        Assert.True(Math.Abs(expected.R - actual.R) <= by && Math.Abs(expected.G - actual.G) <= by && Math.Abs(expected.B - actual.B) <= by && Math.Abs(expected.A - actual.A) <= by, $"expected {expected}, is {actual}");

    [AvaloniaFact]
    public void TheIconHasEverySizeThatWindowsAndTheMacPackageTake()
    {
        var all = Read(Shipped());
        Assert.Equal(Sizes, all.Select(p => p.Size));
        Assert.Equal([128, 256], all.Where(p => p.IsPng).Select(p => p.Size)); // package-studio-mac.py scales the largest PNG
    }

    [AvaloniaFact]
    public void TheIconIsAWhiteFWithAnEmeraldPromptAndABlueCursorOnADarkTile()
    {
        var icon = Read(Shipped()).Single(p => p.Size == 256);
        foreach (var (x, y) in new[] { (0, 0), (255, 0), (0, 255), (255, 255), (16, 16), (239, 16) }) Assert.Equal(0, icon[x, y].A);
        Near((0xEB, 0xEF, 0xF4, 255), icon.At(300, 500), 10); // the F: its stem,
        Near((0xFF, 0xFF, 0xFF, 255), icon.At(560, 280), 12); // and its top bar,
        Assert.True(icon.At(745, 250).R > 200 && icon.At(745, 320).R < 60); // which is cut off at 45 degrees
        Assert.True(icon.At(350, 400).R > 200 && icon.At(350, 740).R < 40 && icon.At(250, 640).R > 180 && icon.At(250, 300).R < 40); // it leans forwards
        Near((0x34, 0xD3, 0x99, 255), icon.At(500, 480), 14); // the prompt: the bright upper half,
        Near((0x08, 0x84, 0x6A, 255), icon.At(455, 655), 12); // the dark lower one,
        Assert.True(icon.At(420, 470).G > icon.At(560, 580).G); // brightest where it leaves the F
        Near((0x5A, 0xC8, 0xFA, 255), icon.At(656, 745), 8); // the cursor
        Near((0x0E, 0x2E, 0x36, 255), icon.At(820, 420), 8); // the tile: teal above,
        Near((0x06, 0x0F, 0x15, 255), icon.At(512, 940), 4); // nearly black below
        // Shadows fall downwards; the one of the cursor is its light.
        var below = icon.At(512, 1000);
        Assert.True(below is { R: 0, G: 0, B: 0, A: > 25 and < 110 } && icon.At(512, 24).A < below.A / 3, $"{below}, {icon.At(512, 24)}");
        Assert.True(icon.At(650, 798).B > icon.At(650, 690).B + 20);
    }

    [AvaloniaFact]
    public void TheIconCanBeReadInEverySizeAndHasNoDarkSeam()
    {
        foreach (var icon in Read(Shipped()))
        {
            int last = icon.Size - 1;
            foreach (var (x, y) in new[] { (0, 0), (last, 0), (0, last), (last, last) }) Assert.True(icon[x, y].A <= 8, $"{icon.Size}: {icon[x, y]}");
            var stem = icon.At(300, 560); var prompt = icon.At(520, 510); var cursor = icon.At(656, 745); var tile = icon.At(820, 540);
            Assert.True(stem is { R: > 150, G: > 150, B: > 150, A: 255 }, $"{icon.Size}: F {stem}");
            Assert.True(prompt.A == 255 && prompt.G > 120 && prompt.G > prompt.R + 60 && prompt.G > prompt.B + 15, $"{icon.Size}: prompt {prompt}");
            Assert.True(cursor.A == 255 && cursor.B > 150 && cursor.B > cursor.G && cursor.G > cursor.R + 50, $"{icon.Size}: cursor {cursor}");
            Assert.True(tile is { R: < 40, G: < 70, B: < 80, A: 255 }, $"{icon.Size}: tile {tile}");
            // Half covered pixels along the upper edge keep the colour of the edge (straight, not premultiplied).
            for (int x = 0; x <= last; x++)
                for (int y = 0; y < icon.Size / 8; y++)
                    if (icon[x, y] is { A: > 100 and < 250 } p) Assert.True(p.G >= 55 && p.B >= 55, $"{icon.Size}: seam {p} at {x},{y}");
        }
    }

    [AvaloniaFact]
    public void TheWindowsShowTheIcon()
    {
        using (var stream = new MemoryStream(Shipped()))
        using (var bitmap = new Bitmap(stream)) Assert.Equal(new(256, 256), bitmap.PixelSize);
        using var h = new StudioHarness();
        var window = new MainWindow { DataContext = h.Model };
        var settings = new SettingsWindow { DataContext = new SettingsViewModel(h.Data) };
        Assert.NotNull(window.Icon);
        Assert.NotNull(settings.Icon);
        settings.Close();
        window.Close();
    }

    /// <summary>Twice the same bytes, and the picture that is in the repository. Between machines only the picture is compared:
    /// another zlib may pack the same pixels differently.</summary>
    [Fact]
    public async Task TheScriptDrawsTheIconAndAlwaysTheSame()
    {
        string folder = Paths.TempDirectory();
        try
        {
            var drawn = await Task.WhenAll(Draw(Path.Combine(folder, "one.ico")), Draw(Path.Combine(folder, "two.ico")));
            Assert.Equal(drawn[0], drawn[1]);
            var kept = Read(await File.ReadAllBytesAsync(Path.Combine(Paths.Root, "src", "Forterm.Studio", "Assets", "forterm.ico"), TestContext.Current.CancellationToken));
            var now = Read(drawn[0]);
            Assert.Equal(kept.Select(p => (p.Size, p.IsPng)), now.Select(p => (p.Size, p.IsPng)));
            foreach (var (a, b) in kept.Zip(now)) Assert.True(a.Pixels.Zip(b.Pixels).All(p => Math.Abs(p.First - p.Second) <= 1), $"{a.Size}: run tooling/make-icon.py");
        }
        finally { Directory.Delete(folder, true); }
    }

    static async Task<byte[]> Draw(string file)
    {
        // UTF-8 at both ends (as LoopbackFixture does), or a path that is not ASCII is unreadable in an error on Windows.
        var start = new ProcessStartInfo(Paths.Python)
        {
            RedirectStandardOutput = true, RedirectStandardError = true,
            StandardOutputEncoding = new System.Text.UTF8Encoding(false), StandardErrorEncoding = new System.Text.UTF8Encoding(false)
        };
        start.Environment["PYTHONIOENCODING"] = "utf-8";
        start.ArgumentList.Add(Path.Combine(Paths.Root, "tooling", "make-icon.py"));
        start.ArgumentList.Add(file);
        using var process = Process.Start(start)!;
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var output = process.StandardOutput.ReadToEndAsync(limit.Token);
        var error = process.StandardError.ReadToEndAsync(limit.Token);
        try { await process.WaitForExitAsync(limit.Token); }
        catch (OperationCanceledException) { process.Kill(true); throw; }
        await output;
        Assert.True(process.ExitCode == 0, await error);
        return await File.ReadAllBytesAsync(file);
    }
}
