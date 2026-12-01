using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Forterm.Core;
using Renci.SshNet.Common;

namespace Forterm.Studio.Services;

/// <summary>The shell that does what the file channel's account may not: a terminal the user switched to root
/// (<c>su -</c>) on the machine of the files.</summary>
public interface IRelayTerminal
{
    string Title { get; }
    /// <summary>Types one line into that shell when it waits at its prompt; null when it was typed, otherwise why not.</summary>
    Task<string?> TypeAsync(string line, CancellationToken ct);
}

/// <summary>What <see cref="RootRelay"/> needs of the file channel (the login account's own rights): its staging
/// directory and the small files the commands leave there.</summary>
public interface IRelayFiles
{
    /// <summary>The account's home directory (absolute).</summary>
    Task<string> HomeAsync(CancellationToken ct);
    /// <summary>Without following a link; null when there is nothing.</summary>
    Task<RelayNode?> StatAsync(string path, CancellationToken ct);
    Task MakeDirectoryAsync(string path, CancellationToken ct);
    Task SetModeAsync(string path, uint mode, CancellationToken ct);
    /// <summary>A file that must not exist yet.</summary>
    Task WriteNewAsync(string path, byte[] content, CancellationToken ct);
    /// <summary>At most <paramref name="max"/> bytes; a longer file is refused.</summary>
    Task<byte[]> ReadAsync(string path, int max, CancellationToken ct);
    Task DeleteAsync(string path, CancellationToken ct);
    Task<IReadOnlyList<string>> NamesAsync(string directory, CancellationToken ct);
    Task RemoveDirectoryAsync(string path, CancellationToken ct);
}

public sealed record RelayNode(bool Directory, bool Link, long User, uint Mode, DateTime Modified);

public class RelayException(string message) : IOException(message);

/// <summary>The terminal ran the command as another user than root: it left <c>su</c>, or never entered it. Nothing of
/// the operation ran.</summary>
public sealed class RelayNotRootException(long user) : RelayException($"中转终端现在不是 root（id -u 是 {user}）：可能 su 已经退出。请在终端里重新输入 su -，然后点“已切换”")
{
    public long User { get; } = user;
}

/// <summary>"root 模式" of the file column (alpha.22). The file channel logs in as an account that may not read or write
/// where root's files are, and root cannot log in; the user switches a terminal of the same machine to root (<c>su -</c>),
/// and every operation that needs root is one command line Studio types into it. Nothing is read from the screen: the
/// command leaves what it found and how it ended in a staging directory of the login account
/// (<c>~/.forterm-relay/&lt;random&gt;</c>, 0700), which Studio reads over the file channel. Contents (files read,
/// uploaded or saved) go through that directory and are removed after use. One command at a time.
/// <para>Root works in a directory the login account controls, and must not be turned against the system by it (see
/// <see cref="Line"/>): it enters the staging directory with <c>cd -P</c> and checks that it is the account's (and the
/// token in it, and the machine's boot id where Linux has one); it writes only into a new directory of its own made there
/// (checked to be inside, by inode), by relative names, hands it over at the very end, and never follows a link while
/// doing so. What root takes from the staging directory it reads bounded, into its own new file beside the target, and
/// uses only when the SHA-256 is the one Studio expects. The user is checked before the operation (nothing runs as
/// anyone else), every tool goes through <c>command</c> (root's aliases and functions do not apply), stdin is /dev/null,
/// and everything written is created exclusively (<c>set -C</c>; an intended overwrite says <c>&gt;|</c>).</para>
/// <para>Listing uses GNU find's -printf where there is one, otherwise a loop of POSIX sh, test and ls (no times);
/// everything else is POSIX (cat, cp -p, mv, ln, mkdir, chmod, chown -h, sha256sum, cut) and head -c.</para></summary>
public sealed class RootRelay : IAsyncDisposable
{
    public const string Folder = ".forterm-relay";
    public const int MostEntries = 20000;
    const int MostListing = 32 * 1024 * 1024, MostError = 4096;
    const string BootId = "/proc/sys/kernel/random/boot_id";

    readonly IRelayFiles files;
    readonly IRelayTerminal terminal;
    readonly SemaphoreSlim one = new(1, 1);
    readonly string staging;
    readonly long owner;
    readonly string? boot;
    int sequence, contents, disposed;

    RootRelay(IRelayFiles files, IRelayTerminal terminal, string staging, long owner, string? boot)
    {
        this.files = files;
        this.terminal = terminal;
        this.staging = staging;
        this.owner = owner;
        this.boot = boot;
    }

    /// <summary>The user a command must run as: root (tests run as themselves).</summary>
    public long ExpectedUser { get; init; }
    /// <summary>How often the end of a command is looked for.</summary>
    internal TimeSpan Poll { get; init; } = TimeSpan.FromMilliseconds(150);
    /// <summary>Tests: how long any command is waited for, instead of its own limit.</summary>
    internal TimeSpan? Limit { get; set; }
    public string TerminalTitle => terminal.Title;
    public string Staging => staging;
    /// <summary>The login account of the file channel (owner of the staging directory).</summary>
    public long Owner => owner;
    /// <summary>The boot id the commands compare (Linux), or null where the file channel could not read it.</summary>
    public string? Boot => boot;

    /// <summary>Makes the staging directory (and removes those older than a day that were left behind). Nothing is typed.</summary>
    public static async Task<RootRelay> StartAsync(IRelayFiles files, IRelayTerminal terminal, CancellationToken ct, string? parent = null, long expectedUser = 0)
    {
        string home = parent ?? await files.HomeAsync(ct);
        if (!home.StartsWith('/') || home.Any(char.IsControl)) throw new RelayException("文件通道没有给出可用的家目录，root 模式需要在那里放暂存文件");
        string top = Join(home, Folder);
        var node = await files.StatAsync(top, ct);
        if (node == null) { await files.MakeDirectoryAsync(top, ct); node = await files.StatAsync(top, ct); }
        if (node is not { Directory: true, Link: false }) throw new RelayException($"{top} 不是目录（或是链接），root 模式没有开始");
        if ((node.Mode & 0x3F) != 0) await files.SetModeAsync(top, 0x1C0, ct);
        await ForgetOldAsync(files, top, node.User, ct);
        string staging = Join(top, Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(8)));
        await files.MakeDirectoryAsync(staging, ct);
        var made = await files.StatAsync(staging, ct);
        if (made is not { Directory: true, Link: false }) throw new RelayException("暂存目录没有建好，root 模式没有开始");
        if ((made.Mode & 0x1FF) != 0x1C0) await files.SetModeAsync(staging, 0x1C0, ct);
        if (((await files.StatAsync(staging, ct))?.Mode & 0x3F) != 0) throw new RelayException("暂存目录不能设成只有本账号能读写，root 模式没有开始");
        await files.WriteNewAsync(Join(staging, "token"), Encoding.ASCII.GetBytes(Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16))), ct);
        // The machine of the file channel, where Linux tells it: a shared home (NFS) would otherwise pass for the same one.
        string? boot = null;
        try { boot = Encoding.ASCII.GetString(await files.ReadAsync(BootId, 64, ct)).Trim(); }
        catch (Exception e) when (e is IOException or SshException or UnauthorizedAccessException) { }
        if (boot != null && !Regex.IsMatch(boot, "^[0-9a-f-]{36}$")) boot = null;
        return new RootRelay(files, terminal, staging, made.User, boot) { ExpectedUser = expectedUser };
    }

    /// <summary>Staging directories a day old: an earlier root mode that did not end (the program closed, the connection
    /// went away). Best effort.</summary>
    static async Task ForgetOldAsync(IRelayFiles files, string top, long user, CancellationToken ct)
    {
        try
        {
            foreach (string name in (await files.NamesAsync(top, ct)).Take(64))
            {
                if (name.Length != 16 || !name.All(char.IsAsciiHexDigitLower)) continue;
                string dir = Join(top, name);
                if (await files.StatAsync(dir, ct) is not { Directory: true, Link: false } old || old.User != user || old.Modified > DateTime.UtcNow.AddDays(-1)) continue;
                await RemoveAllAsync(files, dir, ct);
            }
        }
        catch (Exception e) when (e is IOException or SshException or UnauthorizedAccessException) { }
    }

    /// <summary>A staging directory with what is in it: files, links (not followed) and root's directories of one command.</summary>
    static async Task RemoveAllAsync(IRelayFiles files, string dir, CancellationToken ct, int depth = 0)
    {
        foreach (string name in await files.NamesAsync(dir, ct))
        {
            string path = Join(dir, name);
            try
            {
                if (depth == 0 && await files.StatAsync(path, ct) is { Directory: true, Link: false }) await RemoveAllAsync(files, path, ct, depth + 1);
                else await files.DeleteAsync(path, ct);
            }
            catch (Exception e) when (e is IOException or SshException or UnauthorizedAccessException) { }
        }
        await files.RemoveDirectoryAsync(dir, ct);
    }

    public static string Join(string directory, string name) => directory == "/" ? "/" + name : directory.TrimEnd('/') + "/" + name;

    /// <summary>A path or name as the shell takes it: single-quoted. One with a control character is never typed: quoting
    /// does not stop the line editor from acting on ^U, ^C, ESC and the like.</summary>
    internal static string Quote(string value)
    {
        if (value.Any(c => char.IsControl(c) || (int)c is 0x2028 or 0x2029)) throw new RelayException("名称里有控制字符，不输入到终端");
        return "'" + value.Replace("'", "'\\''") + "'";
    }

    static string Absolute(string path)
    {
        if (!path.StartsWith('/') || path.Split('/').Any(p => p is "." or "..")) throw new RelayException("root 模式只用明确的绝对路径");
        return path.Length > 1 ? path.TrimEnd('/') : path;
    }

    static string Number(long value) => value.ToString(CultureInfo.InvariantCulture);

    /// <summary>The line typed for <paramref name="op"/>, in a subshell (the terminal's directory, variables and options
    /// stay). Root enters the staging directory physically (<c>cd -P</c>) and goes on only when it belongs to the login
    /// account and holds the token (and the boot id is this machine's); then it makes its own directory <paramref name="r"/>
    /// there, enters it, and checks by inode that it is still inside. The operation runs there, with stdin /dev/null,
    /// umask 077, only as the expected user; it may read what Studio staged as <c>../name</c> (the directory checked, not
    /// whatever its path names now). <c>out</c>, <c>err</c> and, last, <c>done</c> ("exit-status uid") are handed to the
    /// account with the directory, links not followed. A check that fails writes nothing: Studio waits in vain and says so.</summary>
    internal string Line(string r, string op)
    {
        string user = Number(owner);
        string machine = boot != null ? $" && test \"$(command cat {BootId})\" = {boot}" : "";
        return $" ( set -C; command cd -P -- {Quote(staging)} || exit; set -- $(command ls -ldn .); test -f token && test ! -L token && test \"$3\" = {user}{machine} || exit;"
            + $" set -- $(command ls -di .); command mkdir -m 700 {r} && command cd -P {r} || exit; set -- $1 $(command ls -di ..); test \"$1\" = \"$2\" || exit;"
            + $" ( umask 077; test \"$(command id -u)\" = {Number(ExpectedUser)} || exit 97; {op} ) </dev/null >out 2>err; echo \"$? $(command id -u)\" >st; command chown -h {user} out err st .; command mv -f st done )";
    }

    public sealed record Outcome(int Exit, byte[] Output, string Error, string Directory);

    /// <summary>Types one command and waits for its end (<paramref name="limit"/>). What it printed is kept only when
    /// <paramref name="output"/>; its directory with what else it made only when <paramref name="keep"/>. A command that
    /// changes something (<paramref name="writes"/>) and was typed but not seen to end (time, cancel) may still take
    /// effect: that is a <see cref="CommitUncertainException"/>, never "not done".</summary>
    async Task<Outcome> RunAsync(string op, TimeSpan limit, CancellationToken ct, bool output = false, bool writes = false, bool keep = false)
    {
        if (Volatile.Read(ref disposed) != 0) throw new RelayException("root 模式已经退出");
        await one.WaitAsync(ct);
        try
        {
            if (Volatile.Read(ref disposed) != 0) throw new RelayException("root 模式已经退出");
            string r = "r" + Number(++sequence) + "-" + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(6));
            string dir = Join(staging, r), done = Join(dir, "done");
            if (await terminal.TypeAsync(Line(r, op), ct) is { } why) throw new RelayException(why);
            limit = Limit ?? limit;
            var end = DateTime.UtcNow + limit;
            byte[]? mark = null;
            try
            {
                while (true)
                {
                    ct.ThrowIfCancellationRequested();
                    if (await files.StatAsync(done, ct) != null) { mark = await files.ReadAsync(done, 64, ct); break; }
                    if (DateTime.UtcNow > end) break;
                    await Task.Delay(Poll, ct);
                }
            }
            catch (Exception e) when (writes && e is OperationCanceledException or IOException or SshException)
            {
                throw new CommitUncertainException("命令已经输入到中转终端，但没有等到结果（" + (e is OperationCanceledException ? "已取消" : e.Message) + "）；它可能已经生效，请刷新后核对，不要直接重试", e);
            }
            string late = $"中转终端“{terminal.Title}”没有在 {limit.TotalSeconds:0} 秒内完成。请看一下这个终端：它要停在 root 的提示符；它和文件栏要是同一台机器；堡垒机也可能拦下了这条命令。";
            if (mark == null) throw writes ? new CommitUncertainException(late + "操作可能已经生效，请刷新后核对，不要直接重试") : new RelayException(late);
            var parts = Encoding.ASCII.GetString(mark).Trim().Split(' ');
            if (parts.Length != 2 || !int.TryParse(parts[0], CultureInfo.InvariantCulture, out int exit) || !long.TryParse(parts[1], CultureInfo.InvariantCulture, out long user))
                throw new RelayException("中转命令的结果看不懂，没有继续");
            // It has ended: what it left is read to the end (each request has its own deadline), also when the caller
            // gave up meanwhile, so that a finished write is never told as cancelled.
            byte[] printed = output ? await files.ReadAsync(Join(dir, "out"), MostListing, CancellationToken.None) : [];
            string error = "";
            try { error = Clean(await files.ReadAsync(Join(dir, "err"), MostError * 4, CancellationToken.None)); } catch (Exception e) when (e is IOException or SshException) { }
            foreach (string leftover in new[] { "out", "err", "done" })
                try { await files.DeleteAsync(Join(dir, leftover), CancellationToken.None); } catch (Exception e) when (e is IOException or SshException or UnauthorizedAccessException) { }
            if (!keep || exit != 0 || user != ExpectedUser) await ForgetAsync(dir);
            if (user != ExpectedUser) throw new RelayNotRootException(user);
            return new Outcome(exit, printed, error, r);
        }
        finally { one.Release(); }
    }

    /// <summary>A command's directory with what is left in it (best effort).</summary>
    async Task ForgetAsync(string dir)
    {
        try { await RemoveAllAsync(files, dir, CancellationToken.None, 1); }
        catch (Exception e) when (e is IOException or SshException or UnauthorizedAccessException or ObjectDisposedException) { }
    }

    /// <summary>What a command said on stderr, as it may be shown: no control or format characters, at most 300.</summary>
    static string Clean(byte[] bytes)
    {
        string text = Encoding.UTF8.GetString(bytes, 0, Math.Min(bytes.Length, MostError));
        var kept = new StringBuilder();
        foreach (char c in text)
        {
            if (c is '\n' or '\r' or '\t') { if (kept.Length > 0 && kept[^1] != ' ') kept.Append(' '); continue; }
            if (char.IsControl(c) || char.GetUnicodeCategory(c) is UnicodeCategory.Format or UnicodeCategory.PrivateUse) continue;
            if (kept.Length >= 300) { kept.Append('…'); break; }
            kept.Append(c);
        }
        return kept.ToString().Trim();
    }

    static RelayException Failed(Outcome o, string what) => new(o.Exit switch
    {
        90 => what + "：目录不存在，或者是链接",
        91 => what + "：不是普通文件（或是链接）",
        89 => what + "：文件超过 1 MiB，不能在线编辑",
        88 => what + "：同名的已经存在，没有覆盖",
        87 => what + "：root 没能复制暂存的内容" + (o.Error.Length > 0 ? "：" + o.Error : ""),
        86 => what + "：文件在打开之后被改过，没有保存（草稿保留）",
        85 => what + "：暂存的内容不完整，没有保存",
        83 => what + "：没能在目标目录里建立文件（那里的文件系统可能不支持硬链接）" + (o.Error.Length > 0 ? "：" + o.Error : ""),
        _ => what + $"失败（退出码 {o.Exit}）" + (o.Error.Length > 0 ? "：" + o.Error : ""),
    });

    /// <summary>Runs nothing: says which user the terminal is now (root is 0).</summary>
    public async Task<long> ProbeAsync(CancellationToken ct)
    {
        try { await RunAsync(":", TimeSpan.FromSeconds(15), ct); return ExpectedUser; }
        catch (RelayNotRootException e) { return e.User; }
    }

    /// <summary>The entries of a directory as root sees them, links not followed. GNU find where it can print, otherwise
    /// (find fails: it has no -printf) POSIX sh with test and ls (no times); what both listed is listed once.</summary>
    public async Task<IReadOnlyList<RemoteEntry>> ListAsync(string directory, CancellationToken ct)
    {
        string op = $"d={Quote(Absolute(directory))}; test -d \"$d\" && test ! -L \"$d\" || exit 90;"
            + " command find \"$d\" -mindepth 1 -maxdepth 1 -printf '%y\\t%s\\t%T@\\t%f\\0' 2>/dev/null ||"
            + " { command cd -- \"$d\" || exit 90; for f in * .[!.]* ..?*; do if test -L \"$f\"; then t=l; elif test -d \"$f\"; then t=d; elif test -f \"$f\"; then t=f; elif test -e \"$f\"; then t=o; else continue; fi;"
            + " set -- $(command ls -ldn -- \"$f\"); s=$5; case $s in ''|*[!0-9]*) s=0;; esac; printf '%s\\t%s\\t\\t%s\\0' \"$t\" \"$s\" \"$f\"; done; }";
        var o = await RunAsync(op, TimeSpan.FromSeconds(60), ct, output: true);
        if (o.Exit != 0) throw Failed(o, "列出目录");
        return Parse(Absolute(directory), o.Output);
    }

    /// <summary>NUL-terminated records "type\tsize\tmtime\tname"; a name may hold tabs, never NUL. A name the file
    /// column does not take (separators, line breaks) stops the listing, as for SFTP. A name twice (a shell that globs
    /// dot files itself) is listed once.</summary>
    internal static IReadOnlyList<RemoteEntry> Parse(string directory, byte[] output)
    {
        var entries = new List<RemoteEntry>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        int start = 0;
        while (start < output.Length)
        {
            int end = Array.IndexOf(output, (byte)0, start);
            if (end < 0) throw new RelayException("目录列表不完整，没有显示");
            string record = Encoding.UTF8.GetString(output, start, end - start);
            start = end + 1;
            var fields = record.Split('\t', 4);
            if (fields.Length != 4 || fields[0].Length != 1 || !long.TryParse(fields[1], NumberStyles.None, CultureInfo.InvariantCulture, out long size))
                throw new RelayException("目录列表看不懂，没有显示");
            string name = fields[3];
            if (name is "." or ".." || !seen.Add(name)) continue;
            if (string.IsNullOrWhiteSpace(name) || name.IndexOfAny(['/', '\\', '\0', '\r', '\n']) >= 0) throw new IOException("目录包含不安全的名称，未将服务器返回路径用于操作");
            if (entries.Count >= MostEntries) throw new IOException("单目录超过20000项，请使用更具体的路径");
            DateTimeOffset? modified = fields[2].Length > 0 && double.TryParse(fields[2], NumberStyles.Float, CultureInfo.InvariantCulture, out double seconds) && seconds > 0 && seconds < 253402300799
                ? DateTimeOffset.FromUnixTimeMilliseconds((long)(seconds * 1000)) : null;
            char type = fields[0][0];
            entries.Add(new RemoteEntry(Join(directory, name), name, type == 'd', type == 'l', type == 'f', size) { Modified = modified });
        }
        return entries.OrderByDescending(f => f.Directory && !f.Link).ThenBy(f => f.Name, StringComparer.OrdinalIgnoreCase).ToArray();
    }

    /// <summary>A name in the staging directory for a content Studio puts there.</summary>
    public string NewStaged() => "c" + Interlocked.Increment(ref contents).ToString(CultureInfo.InvariantCulture) + "-" + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(4));

    /// <summary>Root copies a regular file (not a link) into its own directory of this command, for the login account; at
    /// most <paramref name="most"/> bytes where given (the editor). Returns where it is in the staging directory; the
    /// caller reads it there and releases it.</summary>
    public async Task<string> FetchAsync(string path, long size, CancellationToken ct, long? most = null)
    {
        string copy = most is { } m ? $"command head -c {Number(m + 1)} -- \"$f\" > data && test $(command wc -c < data) -le {Number(m)} || exit 89;" : "command cat -- \"$f\" > data || exit 87;";
        string op = $"f={Quote(Absolute(path))}; test -f \"$f\" && test ! -L \"$f\" || exit 91; {copy} command chown -h {Number(owner)} data";
        var o = await RunAsync(op, Copying(size), ct, keep: true);
        if (o.Exit != 0) throw Failed(o, "读取 " + path);
        return o.Directory + "/data";
    }

    /// <summary>Root puts a staged content into a directory as a new file (root's, 0644). It reads the staged file bounded
    /// (<paramref name="size"/>) into its own new file beside the target (0600) and goes on only when that is
    /// <paramref name="hash"/>: what the account put or swapped into the staging directory meanwhile (a link to another of
    /// root's files, a device) is never published. The name must be free; the copy takes it with a hard link, which never
    /// replaces anything.</summary>
    public async Task InstallNewAsync(string staged, string directory, string name, long size, string hash, CancellationToken ct)
    {
        if (!IsHash(hash)) throw new ArgumentException("SHA-256 应当是 64 位十六进制");
        string dir = Absolute(directory);
        string op = $"d={Quote(dir)}; t={Quote(Join(dir, FileActions.ValidName(name)))}; c={Quote(Join(dir, Temporary()))}; test -d \"$d\" && test ! -L \"$d\" || exit 90; test ! -e \"$t\" && test ! -L \"$t\" || exit 88;"
            + $" command head -c {Number(size + 1)} -- ../{Staged(staged)} > \"$c\" || exit 87; test \"$(command sha256sum < \"$c\" | command cut -c1-64)\" = {hash.ToLowerInvariant()} || {{ command rm -f -- \"$c\"; exit 85; }};"
            + " command chmod 644 \"$c\" && command ln -- \"$c\" \"$t\"; s=$?; command rm -f -- \"$c\"; test $s = 0 && exit 0; test -e \"$t\" && exit 88; exit 83";
        var o = await RunAsync(op, Copying(size), ct, writes: true);
        if (o.Exit != 0) throw Failed(o, "放到 " + directory);
    }

    /// <summary>Root replaces a regular file with a staged content, as a safe save does: only when the file still has
    /// <paramref name="oldHash"/>. Root reads the staged content bounded into its own new file (0600) and goes on only when
    /// that is <paramref name="newHash"/>; then a second new file gets the old one's owner, group, mode and times (cp -p),
    /// then that content, then takes the file's place (mv). Nothing of the account's is read after the check.</summary>
    public async Task ReplaceAsync(string staged, string path, string oldHash, string newHash, long size, CancellationToken ct)
    {
        if (!IsHash(oldHash) || !IsHash(newHash)) throw new ArgumentException("SHA-256 应当是 64 位十六进制");
        string file = Absolute(path), dir = file[..Math.Max(1, file.LastIndexOf('/'))];
        string op = $"f={Quote(file)}; c={Quote(Join(dir, Temporary()))}; t={Quote(Join(dir, Temporary()))}; test -f \"$f\" && test ! -L \"$f\" || exit 91;"
            + $" test \"$(command sha256sum < \"$f\" | command cut -c1-64)\" = {oldHash.ToLowerInvariant()} || exit 86;"
            + $" command head -c {Number(size + 1)} -- ../{Staged(staged)} > \"$c\" || exit 87; test \"$(command sha256sum < \"$c\" | command cut -c1-64)\" = {newHash.ToLowerInvariant()} || {{ command rm -f -- \"$c\"; exit 85; }};"
            + " : > \"$t\" && command cp -p -- \"$f\" \"$t\" && command cat -- \"$c\" >| \"$t\" && command mv -f -- \"$t\" \"$f\"; s=$?; command rm -f -- \"$c\" \"$t\"; test $s = 0 || exit 84";
        var o = await RunAsync(op, TimeSpan.FromSeconds(60), ct, writes: true);
        if (o.Exit != 0) throw Failed(o, "保存 " + path);
    }

    /// <summary>Root makes a directory (root's, 0755).</summary>
    public async Task MakeDirectoryAsync(string directory, string name, CancellationToken ct)
    {
        string dir = Absolute(directory);
        var o = await RunAsync($"d={Quote(dir)}; t={Quote(Join(dir, FileActions.ValidName(name)))}; test -d \"$d\" && test ! -L \"$d\" || exit 90; test ! -e \"$t\" && test ! -L \"$t\" || exit 88; ( umask 022; command mkdir -- \"$t\" )", TimeSpan.FromSeconds(30), ct, writes: true);
        if (o.Exit != 0) throw Failed(o, "新建文件夹");
    }

    /// <summary>Root makes an empty file (root's, 0644), exclusively.</summary>
    public async Task CreateEmptyAsync(string directory, string name, CancellationToken ct)
    {
        string dir = Absolute(directory);
        var o = await RunAsync($"d={Quote(dir)}; t={Quote(Join(dir, FileActions.ValidName(name)))}; test -d \"$d\" && test ! -L \"$d\" || exit 90; test ! -e \"$t\" && test ! -L \"$t\" || exit 88; ( umask 022; : > \"$t\" )", TimeSpan.FromSeconds(30), ct, writes: true);
        if (o.Exit != 0) throw Failed(o, "新建文件");
    }

    /// <summary>A name Studio staged: its own names only.</summary>
    static string Staged(string staged) => Regex.IsMatch(staged, "^c[0-9]+-[0-9a-f]{8}$") ? staged : throw new ArgumentException("不是暂存的名称", nameof(staged));

    /// <summary>A name for root's own copies beside a target: hidden, short, new.</summary>
    static string Temporary() => ".forterm-" + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(6));

    static bool IsHash(string hash) => hash.Length == 64 && hash.All(char.IsAsciiHexDigit);

    /// <summary>A minute, and a minute more for every 1 GiB.</summary>
    static TimeSpan Copying(long size) => TimeSpan.FromSeconds(60 + Math.Clamp(size, 0, 1L << 40) / (1L << 30) * 60);

    /// <summary>A content in the staging directory is no longer needed (best effort): Studio's own, or what root left
    /// in its directory of a command (that directory goes too).</summary>
    public async Task ReleaseAsync(string staged)
    {
        try
        {
            await files.DeleteAsync(Join(staging, staged), CancellationToken.None);
            if (staged.IndexOf('/') is > 0 and var slash) await files.RemoveDirectoryAsync(Join(staging, staged[..slash]), CancellationToken.None);
        }
        catch (Exception e) when (e is IOException or SshException or UnauthorizedAccessException or ObjectDisposedException) { }
    }

    /// <summary>Removes the staging directory (best effort; what root left there belongs to the login account, or can be
    /// removed by it).</summary>
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0) return;
        await one.WaitAsync();
        try
        {
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            try { await RemoveAllAsync(files, staging, limit.Token); }
            catch (Exception e) when (e is IOException or SshException or UnauthorizedAccessException or OperationCanceledException or ObjectDisposedException) { }
        }
        finally { one.Release(); }
    }
}
