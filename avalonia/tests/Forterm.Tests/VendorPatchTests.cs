using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Avalonia.Headless.XUnit;
using Xunit;
namespace Forterm.Tests;

/// <summary>The records of the patched terminal libraries say what is in the tree: taking FORTERM.patch back gives the
/// upstream files with the recorded hashes, nothing else differs, and the patch id of the assembly is described in the notes.</summary>
public sealed class VendorPatchTests
{
    static string Sha(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));

    [Theory]
    [InlineData("Iciclecreek.Terminal", typeof(Iciclecreek.Terminal.TerminalControl))]
    [InlineData("XTerm.NET", typeof(XTerm.Terminal))]
    public void TheRecordedPatchIsWhatChangedUpstream(string library, Type any)
    {
        string root = Path.Combine(TransportTests.FindRoot(), "vendor", library);
        using var record = JsonDocument.Parse(File.ReadAllText(Path.Combine(root, "FORTERM-UPSTREAM.json")));
        byte[] patch = File.ReadAllBytes(Path.Combine(root, "FORTERM.patch"));
        Assert.Equal(record.RootElement.GetProperty("patchSHA256").GetString(), Sha(patch));

        var sections = Sections(Encoding.UTF8.GetString(patch));
        var names = record.RootElement.GetProperty("patchedFiles").EnumerateArray().Select(f => f.GetString()!).ToList();
        var added = record.RootElement.TryGetProperty("addedFiles", out var list) ? list.EnumerateArray().Select(f => f.GetString()!).ToList() : [];
        Assert.Equal(names.Concat(added).Order(StringComparer.Ordinal), sections.Keys.Order(StringComparer.Ordinal));

        var upstream = record.RootElement.GetProperty("sourceFilesSHA256").EnumerateObject().ToDictionary(f => f.Name, f => f.Value.GetString()!);
        foreach (var (file, hash) in upstream)
        {
            if (file.EndsWith(".csproj", StringComparison.Ordinal)) continue; // Forterm builds the library with a project file of its own
            byte[] now = File.ReadAllBytes(Path.Combine(root, file));
            Assert.True(hash == Sha(sections.TryGetValue(file, out var hunks) ? Encoding.UTF8.GetBytes(TakeBack(file, Encoding.UTF8.GetString(now), hunks)) : now), file + " is not upstream's with the recorded patch");
        }
        foreach (string file in added) Assert.Equal("", TakeBack(file, File.ReadAllText(Path.Combine(root, file)), sections[file]));
        var sources = Directory.EnumerateFiles(root, "*.cs", SearchOption.AllDirectories).Select(f => Path.GetRelativePath(root, f).Replace('\\', '/')).Where(f => !f.StartsWith("obj/", StringComparison.Ordinal) && !f.StartsWith("bin/", StringComparison.Ordinal));
        Assert.Empty(sources.Except(upstream.Keys).Except(added));

        string id = any.Assembly.GetCustomAttributes<AssemblyMetadataAttribute>().Single(a => a.Key == "FortermPatchId").Value!;
        Assert.Contains(id, File.ReadAllText(Path.Combine(root, "FORTERM-PATCH-NOTES.md")));
    }

    /// <summary>The hunks of a unified diff by file.</summary>
    static Dictionary<string, List<string>> Sections(string patch)
    {
        var result = new Dictionary<string, List<string>>(StringComparer.Ordinal); List<string>? current = null; int old = 0, now = 0;
        foreach (string line in patch.Split('\n'))
        {
            if (old <= 0 && now <= 0)
            {
                if (line.StartsWith("+++ b/", StringComparison.Ordinal)) { result[line[6..]] = current = []; continue; }
                if (Regex.Match(line, @"^@@ -\d+(?:,(\d+))? \+\d+(?:,(\d+))? @@") is not { Success: true } at) { if (line.StartsWith('\\')) current!.Add(line); continue; }
                old = at.Groups[1].Success ? int.Parse(at.Groups[1].Value) : 1; now = at.Groups[2].Success ? int.Parse(at.Groups[2].Value) : 1;
            }
            else { if (line is [not ('+' or '\\'), ..]) old--; if (line is [not ('-' or '\\'), ..]) now--; }
            current!.Add(line);
        }
        return result;
    }

    static string TakeBack(string file, string text, List<string> hunks)
    {
        var lines = text.Split('\n'); var result = new List<string>(); int next = 0; char last = ' '; bool endless = false;
        foreach (string line in hunks)
        {
            if (line.StartsWith("@@", StringComparison.Ordinal))
            {
                var at = Regex.Match(line, @"\+(\d+)"); int from = Math.Max(0, int.Parse(at.Groups[1].Value) - 1);
                while (next < from) result.Add(lines[next++]);
                continue;
            }
            // "\ No newline at end of file" belongs to the line before it.
            if (line.StartsWith('\\')) { if (last != '+') endless = true; continue; }
            last = line[0];
            if (last != '-') Assert.True(lines[next++] == line[1..], $"{file}:{next} is not what the patch says");
            if (last != '+') result.Add(line[1..]);
        }
        bool tail = next < lines.Length; while (next < lines.Length) result.Add(lines[next++]);
        string back = string.Join('\n', result);
        return tail || endless || back.Length == 0 ? back : back + "\n";
    }

    /// <summary>What Studio adds to the terminal is off unless the host asks: Forterm.Desktop keeps the cursor it had, and a
    /// clear that drops the scrollback.</summary>
    [AvaloniaFact]
    public void TheAdditionsAreOffByDefault()
    {
        var control = new Iciclecreek.Terminal.TerminalControl(); var view = new Iciclecreek.Terminal.TerminalView();
        Assert.False(control.SteadyCursorOnMove || view.SteadyCursorOnMove);
        Assert.False(control.KeepScrollbackOnClear || view.KeepScrollbackOnClear || new XTerm.Options.TerminalOptions().KeepScrollbackOnClear);
        using var terminal = new XTerm.Terminal(new XTerm.Options.TerminalOptions { Cols = 20, Rows = 4, Scrollback = 50 });
        Assert.False(terminal.KeepScrollbackOnClear);
        for (int i = 0; i < 10; i++) terminal.Write($"row{i}\r\n");
        terminal.Write("\u001b[H\u001b[2J");
        Assert.Equal(7, terminal.Buffer.YBase); // erased where it was: the rows of the screen are not kept
        Assert.Equal("row6", terminal.Buffer.GetLine(6)!.TranslateToString(true));
        terminal.Write("\u001b[3J");
        Assert.Equal(0, terminal.Buffer.YBase);
        Assert.True(control.PasteFilter == null && control.PasteSender == null && control.CopyFilter == null && control.HighlightProvider == null && view.GhostText == null);
    }
}
