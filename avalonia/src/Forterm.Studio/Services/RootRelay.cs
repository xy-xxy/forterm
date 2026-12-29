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

public enum RootKind { Regular, Directory, Link, Other }

/// <summary>An item as the user saw it in the file column: its kind and, for a regular file, its size.</summary>
public sealed record RootItem(RootKind Kind, long? Size);

/// <summary>What is in a folder as root counted it (the folder itself not counted), with the fingerprint that later
/// commands compare, and (when asked) every path in it, relative to the folder's directory ("./name/…").</summary>
public sealed record RootTree(int Directories, int Files, int Links, int Others, long Bytes, string Fingerprint, IReadOnlyList<string> Paths, bool Cut)
{
    public int Count => Directories + Files + Links + Others;

    /// <summary>"fingerprint\n", "dirs files links others bytes\n", then (with <paramref name="names"/>) NUL-terminated
    /// paths, at most 4 MiB of them (<see cref="Cut"/> when there were more).</summary>
    internal static RootTree Parse(byte[] output, bool names)
    {
        int first = Array.IndexOf(output, (byte)'\n');
        int second = first < 0 ? -1 : Array.IndexOf(output, (byte)'\n', first + 1);
        if (second < 0) throw new RelayException("文件夹的统计看不懂，没有继续");
        string fingerprint = Encoding.ASCII.GetString(output, 0, first).Trim();
        var counts = Encoding.ASCII.GetString(output, first + 1, second - first - 1).Trim().Split(' ');
        if (fingerprint.Length != 64 || !fingerprint.All(char.IsAsciiHexDigit) || counts.Length != 5) throw new RelayException("文件夹的统计看不懂，没有继续");
        var n = new long[5];
        for (int i = 0; i < 5; i++)
            if (!long.TryParse(counts[i], NumberStyles.None, CultureInfo.InvariantCulture, out n[i])) throw new RelayException("文件夹的统计看不懂，没有继续");
        if (n[0] < 1) throw new RelayException("文件夹的统计看不懂，没有继续");
        var paths = new List<string>();
        int start = second + 1, rest = output.Length - start;
        while (names && start < output.Length)
        {
            int end = Array.IndexOf(output, (byte)0, start);
            if (end < 0) break; // cut by the limit
            paths.Add(Encoding.UTF8.GetString(output, start, end - start));
            start = end + 1;
        }
        static int Small(long value) => (int)Math.Min(value, int.MaxValue);
        return new RootTree(Small(n[0] - 1), Small(n[1]), Small(n[2]), Small(n[3]), n[4], fingerprint.ToLowerInvariant(), paths, names && rest >= 4194304);
    }
}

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
/// <para>Every operation on a file enters its directory physically (<c>cd -P</c>, and only when that is the path itself:
/// no link on the way) and works there by relative names, and only in a directory the login account cannot change
/// (alpha.25, <see cref="Guard"/>): not the account's, not writable by others or by a group of the account, no ACL.
/// Where the account can change the directory it could swap what root is about to read, write or follow (a link to
/// /etc/shadow put in place of a file between root's check and its use), and it needs no root there anyway. A folder
/// (delete, permissions, compress, download) is handled only when none of its directories is such a directory
/// (<see cref="TreeGuard"/>), and, where the user confirmed what is in it, only while it is unchanged
/// (<see cref="Fingerprint"/>).</para>
/// <para>Listing uses GNU find's -printf where there is one, otherwise a loop of POSIX sh, test and ls (no times);
/// everything else is POSIX (cat, cp -p, mv, ln, mkdir, chmod, rm, tar, awk, chown -h, sha256sum, cut), head -c and
/// find -print0 with xargs -0.</para></summary>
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
    /// <summary>Who must not be able to change a directory root works in: the login account (tests: someone else, since
    /// their directories are their own).</summary>
    public long Account { get; init; }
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
    public static async Task<RootRelay> StartAsync(IRelayFiles files, IRelayTerminal terminal, CancellationToken ct, string? parent = null, long expectedUser = 0, long? account = null)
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
        byte[]? read = null;
        try { read = await files.ReadAsync(BootId, 64, ct); boot = Encoding.ASCII.GetString(read).Trim(); }
        catch (Exception e) when (e is IOException or SshException or UnauthorizedAccessException) { }
        if (boot != null && !Regex.IsMatch(boot, "^[0-9a-f-]{36}$")) boot = null;
        // Compared by the commands as it was read (cmp): the machine of the file channel is the terminal's.
        if (boot != null) await files.WriteNewAsync(Join(staging, "boot"), read!, ct);
        return new RootRelay(files, terminal, staging, made.User, boot) { ExpectedUser = expectedUser, Account = account ?? made.User };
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
        IReadOnlyList<string> names;
        // Root's directory of a line that stopped before handing it over: removed when it is empty (the account may).
        try { names = await files.NamesAsync(dir, ct); }
        catch (Exception e) when (depth > 0 && e is UnauthorizedAccessException or SftpPermissionDeniedException) { names = []; }
        foreach (string name in names)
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

    /// <summary>The directory of a path and its name, as root works with them; "/" itself is never one.</summary>
    static (string Directory, string Name) Split(string path)
    {
        string full = Absolute(path);
        if (full == "/") throw new RelayException("不对根目录本身这样操作");
        int slash = full.LastIndexOf('/');
        // A name the server gave: control characters are stopped where it is quoted (Quote), never typed.
        return (slash == 0 ? "/" : full[..slash], full[(slash + 1)..]);
    }

    /// <summary>A name in the directory root is in, so that the shell never takes it for an option.</summary>
    static string Here(string name) => Quote("./" + name);

    /// <summary>Root goes into the directory by its physical path and on only when that is the path itself, as the kernel
    /// gives it (getcwd; bash's cd -P computes PWD from the words before it goes there): no link anywhere on the way. From then on it uses relative names, and what is on the way no longer matters.</summary>
    static string Enter(string directory) =>
        $"d={Quote(directory)}; command cd -P -- \"$d\" && test \"$(command env pwd -P)\" = \"$d\" || exit 90;";

    /// <summary>awk over <c>ls -dn</c> lines (mode, links, uid, gid): fails when one of them is a directory the login
    /// account <c>u</c> can change: its own, writable by others, writable by its group where the account is in that group
    /// (<c>g</c>: " gid gid "; "  " when they could not be found, and then any group counts), or with an ACL ("+"). No
    /// line at all (ls did not answer) fails too.</summary>
    const string Writable = "{m=$1; if ($3==u || substr(m,11,1)==\"+\" || substr(m,9,1)==\"w\" || substr(m,6,1)==\"w\" && (g==\"  \" || index(g,\" \"$4\" \"))) n++} END{if (n || !NR) exit 1}";

    /// <summary>After <see cref="Enter"/>: the directory root is in is one the login account cannot change (93 otherwise);
    /// sets what <see cref="TreeGuard"/> uses.</summary>
    string Guard => $" G=$(command id -G -- {Number(Account)} 2>/dev/null); w='{Writable}'; command ls -dn . | command awk -v u={Number(Account)} -v g=\" $G \" \"$w\" || exit 93;"
        + $" test ! -r /proc/self/mounts || command awk -v p=\"$d/\" '{InFuse}' /proc/self/mounts || exit 93;";

    /// <summary>awk over /proc/self/mounts (Linux): fails when the directory <c>p</c> ("…/") is in a FUSE file system,
    /// which a user may have mounted and which can answer anything it likes, also a link where it said a file.</summary>
    const string InFuse = "$3 ~ /^fuse/ {m=$2; gsub(/\\\\040/, \" \", m); if (m != \"/\" && index(p, m \"/\") == 1) n++} END{if (n) exit 1}";

    /// <summary>awk over /proc/self/mounts: fails when a file system is mounted at the folder <c>p</c> ("…/") or in it.</summary>
    const string Mounted = "{m=$2; gsub(/\\\\040/, \" \", m); if (index(m \"/\", p) == 1) n++} END{if (n) exit 1}";

    /// <summary>After <see cref="Guard"/>: no directory of the folder <paramref name="name"/> is one the login account can
    /// change (95 otherwise), and no other file system is mounted at it or in it (96 otherwise: rm -rf, chmod and tar would
    /// go into it; /proc/self/mounts where there is one, else what find sees with and without -xdev). Links are not followed.</summary>
    string TreeGuard(string name)
    {
        string here = Here(name);
        return $" p=\"${{d%/}}\"/{Quote(name)}; test ! -r /proc/self/mounts || command awk -v p=\"$p/\" '{Mounted}' /proc/self/mounts || exit 96;"
            + $" test \"$(command find {here} -xdev -print0 | command wc -c)\" = \"$(command find {here} -print0 | command wc -c)\" || exit 96;"
            + $" command find {here} -type d -print0 | command xargs -0 -r ls -dn -- | command awk -v u={Number(Account)} -v g=\" $G \" \"$w\" || exit 95;";
    }

    /// <summary>What a folder is now, line by line (inode, mode, links, owner, group, size, time, name of everything in it,
    /// links not followed): its SHA-256 is what the user confirmed.</summary>
    static string Fingerprint(string here) => $"command find {here} -print0 | command xargs -0 -r ls -dlni -- | command sha256sum | command cut -c1-64";

    /// <summary>No regular file of the folder has another name (76 otherwise): a hard link may be another file, made where
    /// the account could once write; chmod would change it, tar would read it.</summary>
    static string NoHardLinks(string here) => $" test -z \"$(command find {here} -type f -links +1 | command head -n 1)\" || exit 76;";

    /// <summary>No more than <paramref name="most"/> entries (81 otherwise), found without walking the whole folder.</summary>
    static string Bounded(string here, int most = FileActions.MaxItems) => $" test \"$(command find {here} | command head -n {most + 1} | command wc -l)\" -le {most} || exit 81;";

    /// <summary>The folder is still what the user confirmed (94 otherwise).</summary>
    static string Unchanged(string here, string fingerprint) =>
        IsHash(fingerprint) ? $" test \"$({Fingerprint(here)})\" = {fingerprint.ToLowerInvariant()} || exit 94;" : throw new ArgumentException("指纹应当是 64 位十六进制");

    /// <summary>The item is still of the kind the user saw (and, for a regular file, of its size): 92 otherwise.</summary>
    static string Still(string here, RootItem item) => (item.Kind switch
    {
        RootKind.Link => $" test -L {here}",
        RootKind.Directory => $" test -d {here} && test ! -L {here}",
        RootKind.Regular => $" test -f {here} && test ! -L {here}",
        _ => $" test -e {here} && test ! -L {here} && test ! -f {here} && test ! -d {here}",
    }) + " || exit 92;" + (item is { Kind: RootKind.Regular, Size: { } size } ? $" unset BLOCK_SIZE LS_BLOCK_SIZE; set -- $(command ls -ldn -- {here}); test \"$5\" = {Number(size)} || exit 92;" : "");

    /// <summary>Where root's tools are taken from: the system's own directories only (after <c>su</c> without "-", PATH
    /// may still name directories of the login account). Tests add their stand-ins.</summary>
    internal string Tools { get; set; } = "/usr/sbin:/usr/bin:/sbin:/bin";

    /// <summary>The line typed for <paramref name="op"/>, in a subshell (the terminal's directory, variables and options
    /// stay). Root's tools are the system's (<see cref="Tools"/>: after su without "-" PATH may still name the login
    /// account's directories), ls's block size and TAR_OPTIONS go where sizes are compared and tar runs, and
    /// errexit, nounset and noglob are off (a pipefail left on can only refuse). Root enters the staging directory
    /// physically (<c>cd -P</c>) and goes on only when it belongs to the login account and holds the token (and the boot id
    /// is this machine's); then it makes its own directory <paramref name="r"/> there, enters it, and goes on only when
    /// what it entered is, by the path the kernel gives for it (getcwd: <c>env pwd -P</c>, not the shell's PWD), that
    /// directory in the staging directory, and its own and empty (the account can rename entries of the staging directory,
    /// also root's, and put its own directory or a link in their place). <c>done</c> is made while the directory is still
    /// root's, and only then is the directory handed over (handed over first, the account could make <c>done</c> a link
    /// to a directory such as /etc/cron.hourly, and mv would put <c>st</c> there). The line itself always ends well (a root
    /// shell with errexit stays open). The operation runs there, with stdin /dev/null, umask 077, only as the expected user;
    /// it takes what Studio staged as <c>../name</c> by a rename (<see cref="Take"/>). <c>out</c>, <c>err</c> and, last,
    /// <c>done</c> ("exit-status uid") are handed to the account, links not followed, then the directory. A check that
    /// fails writes nothing: Studio waits in vain and says so.</summary>
    internal string Line(string r, string op)
    {
        string user = Number(owner);
        string tools = Regex.IsMatch(Tools, "^[A-Za-z0-9/:._-]+$") ? Tools : Quote(Tools);
        string machine = boot != null ? " && command cmp -s boot " + BootId : "";
        return $" ( set -C; set +euf; PATH={tools}; command cd -P -- {Quote(staging)} || exit; s=$(command env pwd -P); set -- $(command ls -ldn .); test -f token && test \"$3\" = {user}{machine} || exit;"
            + $" r={r}; command mkdir -m 700 ./$r && command cd -P ./$r && test \"$(command env pwd -P)\" = \"$s/$r\" && test -O . && test -z \"$(command ls -A)\" || exit;"
            + $" ( umask 077; test \"$(command id -u)\" = {Number(ExpectedUser)} || exit 97; {op} ) </dev/null >out 2>err; echo \"$? $(command id -u)\" >st; command chown -h {user} out err st; command mv -f st done; command chown -h {user} . ) || :";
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
            string r = "r" + Number(++sequence) + "-" + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(4));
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
                    RelayNode? ended;
                    // The directory is root's (0700) until the very end: the account may not look into it before.
                    try { ended = await files.StatAsync(done, ct); }
                    catch (Exception e) when (e is UnauthorizedAccessException or SftpPermissionDeniedException) { ended = null; }
                    if (ended != null) { mark = await files.ReadAsync(done, 64, ct); break; }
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
        90 => what + "：目录不存在，或者路径里有链接",
        91 => what + "：不是普通文件（或是链接）",
        92 => what + "：它在你确认之后变了（类型或大小不同），没有继续",
        93 => what + "：登录账号（或其他人）能改动它所在的目录，root 模式不在这样的目录里操作。那里的文件请退出 root 模式，直接用登录账号处理",
        94 => what + "：文件夹在你确认之后有变化，没有继续；请刷新后重新操作",
        95 => what + "：文件夹里有登录账号（或其他人）能改动的子目录，root 模式不处理这个文件夹",
        89 => what + "：文件超过 1 MiB，不能在线编辑",
        88 => what + "：同名的已经存在，没有覆盖",
        87 => what + "：root 没能复制暂存的内容" + (o.Error.Length > 0 ? "：" + o.Error : ""),
        86 => what + "：文件在打开之后被改过，没有保存（草稿保留）",
        85 => what + "：暂存的内容和 Studio 放进去的不一样（不完整，或被换过），没有使用",
        84 => what + "：没能替换原文件，原文件没有变" + (o.Error.Length > 0 ? "：" + o.Error : ""),
        82 => what + "：没能建立" + (o.Error.Length > 0 ? "：" + o.Error : ""),
        81 => what + $"：文件夹超过 {FileActions.MaxItems} 项，已停止，没有做任何修改",
        80 => what + "：解开没有完成，那个文件夹里可能已经有一部分文件" + (o.Error.Length > 0 ? "：" + o.Error : ""),
        96 => what + "：文件夹里（或它本身）挂载着别的文件系统，root 模式不处理这个文件夹",
        76 => what + "：它（或文件夹里的文件）还有别的名字（硬链接），可能就是别处的文件；root 模式不读、不改它",
        83 => what + "：没能在目标目录里建立文件（那里的文件系统可能不支持硬链接）" + (o.Error.Length > 0 ? "：" + o.Error : ""),
        _ => what + $"失败（退出码 {o.Exit}）" + (o.Error.Length > 0 ? "：" + o.Error : ""),
    });

    /// <summary>Runs nothing: says which user the terminal is now (root is 0).</summary>
    public async Task<long> ProbeAsync(CancellationToken ct)
    {
        Outcome o;
        try { o = await RunAsync("test \"$LOGNAME\" = \"$(command id -un)\" || exit 78; command env | command grep -q '^BASH_FUNC_' && exit 77; :", TimeSpan.FromSeconds(15), ct); }
        catch (RelayNotRootException e) { return e.User; }
        // su without "-" keeps the login account's environment: what it exported (PATH, functions that bash takes for its own
        // test or command, PROMPT_COMMAND) works in root's shell before Studio types anything.
        if (o.Exit is 78 or 77) throw new RelayException($"终端“{terminal.Title}”像是用 su（没有 -）切换的：root 的 shell 还带着登录账号的环境{(o.Exit == 77 ? "（有导出的 shell 函数）" : "（LOGNAME 不是 root）")}，登录账号能借它以 root 身份做事。请在那里输入 exit，再用 su -（带 -）切换，然后点“已切换”");
        return ExpectedUser;
    }

    /// <summary>The entries of a directory as root sees them, links not followed. GNU find where it can print, otherwise
    /// (find fails: it has no -printf) POSIX sh with test and ls (no times); what both listed is listed once.</summary>
    public async Task<IReadOnlyList<RemoteEntry>> ListAsync(string directory, CancellationToken ct)
    {
        // Names and kinds only: listed wherever root can go, also where the account can change things.
        string op = Enter(Absolute(directory))
            + " command find . -mindepth 1 -maxdepth 1 -printf '%y\\t%s\\t%T@\\t%f\\0' ||"
            + " { for f in * .[!.]* ..?*; do set -- $(command ls -ldn -- \"$f\"); test $# -gt 4 || continue; printf '%s\\t%s\\t\\t%s\\0' \"$1\" \"$5\" \"$f\"; done; }";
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
            // GNU find: one letter and the size; the POSIX loop: ls's mode ("drwxr-xr-x") and its size column ("8," for a device).
            bool mode = fields.Length == 4 && fields[0].Length >= 10 && fields[2].Length == 0;
            long size = 0;
            if (fields.Length != 4 || fields[0].Length != 1 && !mode || !long.TryParse(fields[1], NumberStyles.None, CultureInfo.InvariantCulture, out size) && !mode)
                throw new RelayException("目录列表看不懂，没有显示");
            string name = fields[3];
            if (name is "." or ".." || !seen.Add(name)) continue;
            if (string.IsNullOrWhiteSpace(name) || name.IndexOfAny(['/', '\\', '\0', '\r', '\n']) >= 0) throw new IOException("目录包含不安全的名称，未将服务器返回路径用于操作");
            if (entries.Count >= MostEntries) throw new IOException("单目录超过20000项，请使用更具体的路径");
            DateTimeOffset? modified = fields[2].Length > 0 && double.TryParse(fields[2], NumberStyles.Float, CultureInfo.InvariantCulture, out double seconds) && seconds > 0 && seconds < 253402300799
                ? DateTimeOffset.FromUnixTimeMilliseconds((long)(seconds * 1000)) : null;
            char type = mode ? fields[0][0] switch { 'd' => 'd', '-' => 'f', 'l' => 'l', _ => 'o' } : fields[0][0];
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
        var (directory, name) = Split(path);
        string f = Here(name);
        // data is made in root's own directory of this command, then root goes to the file.
        string copy = most is { } m ? $"command head -c {Number(m + 1)} -- {f} >&6" : $"command cat -- {f} >&6 || exit 87";
        string op = $"exec 6> data || exit 87; ( {Enter(directory)}{Guard} test -f {f} && test ! -L {f} || exit 91; set -- $(command ls -ldn -- {f}); test \"$2\" = 1 || exit 76; {copy} ) || exit $?;"
            + (most is { } most2 ? $" test $(command wc -c < data) -le {Number(most2)} || exit 89;" : "") + $" command chown -h {Number(owner)} data";
        var o = await RunAsync(op, Copying(size), ct, keep: true);
        if (o.Exit == 89 && most is { } limit && limit != RemoteText.MaxBytes) throw new RelayException($"读取 {path}：文件超过 {FileActions.Size(limit)}");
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
        // The staged content is opened before root leaves its own directory of this command.
        string op = $"{Take(staged)} exec 5< ./in || exit 87; {Enter(Absolute(directory))}{Guard} t={Here(FileActions.ValidName(name))}; c={Here(Temporary())}; test ! -e \"$t\" && test ! -L \"$t\" || exit 88;"
            + $" command head -c {Number(size + 1)} <&5 > \"$c\" || {{ command rm -f -- \"$c\"; exit 87; }}; test \"$(command sha256sum < \"$c\" | command cut -c1-64)\" = {hash.ToLowerInvariant()} || {{ command rm -f -- \"$c\"; exit 85; }};"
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
        var (directory, name) = Split(path);
        string op = $"{Take(staged)} exec 5< ./in || exit 87; {Enter(directory)}{Guard} f={Here(name)}; c={Here(Temporary())}; t={Here(Temporary())}; test -f \"$f\" && test ! -L \"$f\" || exit 91;"
            + $" test \"$(command sha256sum < \"$f\" | command cut -c1-64)\" = {oldHash.ToLowerInvariant()} || exit 86;"
            + $" command head -c {Number(size + 1)} <&5 > \"$c\" || {{ command rm -f -- \"$c\"; exit 87; }}; test \"$(command sha256sum < \"$c\" | command cut -c1-64)\" = {newHash.ToLowerInvariant()} || {{ command rm -f -- \"$c\"; exit 85; }};"
            + " : > \"$t\" && command cp -p -- \"$f\" \"$t\" && command cat -- \"$c\" >| \"$t\" && command mv -f -- \"$t\" \"$f\"; s=$?; command rm -f -- \"$c\" \"$t\"; test $s = 0 || exit 84";
        var o = await RunAsync(op, TimeSpan.FromSeconds(60), ct, writes: true);
        if (o.Exit != 0) throw Failed(o, "保存 " + path);
    }

    /// <summary>Root makes a directory (root's, 0755).</summary>
    public async Task MakeDirectoryAsync(string directory, string name, CancellationToken ct)
    {
        var o = await RunAsync($"{Enter(Absolute(directory))}{Guard} t={Here(FileActions.ValidName(name))}; test ! -e \"$t\" && test ! -L \"$t\" || exit 88; ( umask 022; command mkdir -- \"$t\" )", TimeSpan.FromSeconds(30), ct, writes: true);
        if (o.Exit != 0) throw Failed(o, "新建文件夹");
    }

    /// <summary>Root makes an empty file (root's, 0644), exclusively.</summary>
    public async Task CreateEmptyAsync(string directory, string name, CancellationToken ct)
    {
        var o = await RunAsync($"{Enter(Absolute(directory))}{Guard} t={Here(FileActions.ValidName(name))}; test ! -e \"$t\" && test ! -L \"$t\" || exit 88; ( umask 022; : > \"$t\" )", TimeSpan.FromSeconds(30), ct, writes: true);
        if (o.Exit != 0) throw Failed(o, "新建文件");
    }

    // ---------- alpha.25: delete, rename, permissions, compress, folders ----------

    /// <summary>What is in a folder, for the user to confirm (and then compared, <see cref="Fingerprint"/>): counted in the
    /// folder itself, which must be one the account cannot change throughout. <paramref name="names"/>: also every path
    /// in it (NUL-separated, relative to its directory, at most 4 MiB), so that each can be checked as a local name before
    /// anything is written.</summary>
    public async Task<RootTree> PlanAsync(string path, CancellationToken ct, bool names = false, int most = FileActions.MaxItems)
    {
        var (directory, name) = Split(path);
        string here = Here(name);
        // Bounded first: a big folder is not walked through (three times) before it is refused.
        string op = Enter(directory) + Guard + $" test -d {here} && test ! -L {here} || exit 92; unset BLOCK_SIZE LS_BLOCK_SIZE;"
            + Bounded(here, most) + TreeGuard(name) + $" {Fingerprint(here)};"
            + $" command find {here} -print0 | command xargs -0 -r ls -dln -- | command awk '{{t=substr($1,1,1); if (t==\"d\") d++; else if (t==\"-\") {{f++; s+=$5}} else if (t==\"l\") l++; else o++}} END{{printf \"%.0f %.0f %.0f %.0f %.0f\\n\", d, f, l, o, s}}'"
            + (names ? $"; command find {here} -print0 | command head -c 4194304" : "");
        var o = await RunAsync(op, TimeSpan.FromMinutes(5), ct, output: true);
        if (o.Exit != 0) throw Failed(o, "查看 " + path);
        return RootTree.Parse(o.Output, names);
    }

    /// <summary>Root removes a file, a link (not what it points to) or a special file, when it is still what the user saw.</summary>
    public async Task RemoveAsync(string path, RootItem item, CancellationToken ct)
    {
        if (item.Kind == RootKind.Directory) throw new ArgumentException("文件夹用 RemoveTreeAsync");
        var (directory, name) = Split(path);
        string here = Here(name);
        var o = await RunAsync(Enter(directory) + Guard + Still(here, item) + $" command rm -f -- {here}", TimeSpan.FromSeconds(60), ct, writes: true);
        if (o.Exit != 0) throw Failed(o, "删除 " + path);
    }

    /// <summary>Root removes a folder with everything in it (links themselves, never what they point to), only while it
    /// is what the user confirmed and none of its directories is one the account can change. Stopped part way, what is
    /// removed stays removed.</summary>
    public async Task RemoveTreeAsync(string path, string fingerprint, CancellationToken ct)
    {
        var (directory, name) = Split(path);
        string here = Here(name);
        var o = await RunAsync(Enter(directory) + Guard + $" test -d {here} && test ! -L {here} || exit 92;" + Bounded(here) + TreeGuard(name) + Unchanged(here, fingerprint) + $" command rm -rf -- {here}", TimeSpan.FromMinutes(10), ct, writes: true);
        if (o.Exit != 0) throw Failed(o, "删除 " + path);
    }

    /// <summary>Root gives an item a new name in its directory: never over another (also not a dangling link), and only
    /// when it is still of the kind the user saw.</summary>
    public async Task RenameAsync(string path, RootItem item, string newName, CancellationToken ct)
    {
        var (directory, name) = Split(path);
        string here = Here(name), target = Here(FileActions.ValidName(newName));
        var o = await RunAsync(Enter(directory) + Guard + Still(here, item with { Size = null }) + $" test ! -e {target} && test ! -L {target} || exit 88; command mv -- {here} {target}", TimeSpan.FromSeconds(60), ct, writes: true);
        if (o.Exit != 0) throw Failed(o, "重命名 " + path);
    }

    /// <summary>An item's mode as root sees it (with setuid, setgid and sticky), its kind and size; links not followed.</summary>
    public async Task<PermissionSnapshot> InspectAsync(string path, CancellationToken ct)
    {
        var (directory, name) = Split(path);
        string here = Here(name);
        var o = await RunAsync(Enter(directory) + $" set -- $(command ls -ldn -- {here}); test $# -ge 5 || exit 92; printf '%s %s\\n' \"$1\" \"$5\"", TimeSpan.FromSeconds(30), ct, output: true);
        if (o.Exit != 0) throw Failed(o, "查看 " + path);
        var fields = Encoding.ASCII.GetString(o.Output).Trim().Split(' ');
        if (fields.Length != 2 || ModeOf(fields[0]) is not { } mode) throw new RelayException("权限的结果看不懂，没有继续");
        long.TryParse(fields[1], NumberStyles.None, CultureInfo.InvariantCulture, out long size);
        return new PermissionSnapshot(Absolute(path), fields[0][0] == 'd', mode, size, DateTime.MinValue, fields[0]);
    }

    /// <summary>The mode bits of an <c>ls -l</c> mode ("drwxr-sr-x", "-rwSr--r--+"): permissions and setuid, setgid, sticky.</summary>
    internal static uint? ModeOf(string text)
    {
        if (text.Length < 10) return null;
        uint mode = 0;
        for (int i = 0; i < 9; i++)
        {
            char c = text[1 + i];
            uint bit = 1u << (8 - i);
            if (i % 3 != 2)
            {
                if (c == "rw"[i % 3]) mode |= bit;
                else if (c != '-') return null;
                continue;
            }
            // The x of each class carries its special bit: s/S for user and group, t/T for others (upper case: no x).
            (char on, char off, uint special) = i switch { 2 => ('s', 'S', 0x800u), 5 => ('s', 'S', 0x400u), _ => ('t', 'T', 0x200u) };
            if (c == 'x') mode |= bit;
            else if (c == on) mode |= bit | special;
            else if (c == off) mode |= special;
            else if (c != '-') return null;
        }
        return mode;
    }

    /// <summary>chmod's words for "these permission bits, and the special bits as they are": every permission off, then the
    /// wanted ones on (with who given, the umask plays no part).</summary>
    internal static string Symbolic(uint mode)
    {
        var parts = new List<string> { "a-rwx" };
        for (int i = 0; i < 3; i++)
        {
            uint bits = (mode >> (6 - 3 * i)) & 7;
            string letters = ((bits & 4) != 0 ? "r" : "") + ((bits & 2) != 0 ? "w" : "") + ((bits & 1) != 0 ? "x" : "");
            if (letters.Length > 0) parts.Add("ugo"[i] + "+" + letters);
        }
        return string.Join(",", parts);
    }

    /// <summary>Root sets an item's permission bits (special bits and owner stay); never of a link.</summary>
    public async Task ChangeModeAsync(string path, RootItem item, uint mode, CancellationToken ct)
    {
        if (item.Kind == RootKind.Link) throw new RelayException("不修改链接的权限");
        var (directory, name) = Split(path);
        string here = Here(name);
        var o = await RunAsync(Enter(directory) + Guard + Still(here, item with { Size = null }) + (item.Kind == RootKind.Directory ? "" : $" set -- $(command ls -ldn -- {here}); test \"$2\" = 1 || exit 76;") + $" command chmod {Symbolic(mode & 0x1FF)} {here}", TimeSpan.FromSeconds(60), ct, writes: true);
        if (o.Exit != 0) throw Failed(o, "修改权限 " + path);
    }

    /// <summary>Root sets the permission bits of a folder's directories (and, with <paramref name="fileMode"/>, of its
    /// regular files), links not followed, special bits kept, only while it is what the user confirmed and none of its
    /// directories is one the account can change.</summary>
    public async Task ChangeTreeModeAsync(string path, string fingerprint, uint mode, uint? fileMode, CancellationToken ct)
    {
        var (directory, name) = Split(path);
        string here = Here(name);
        string op = Enter(directory) + Guard + $" test -d {here} && test ! -L {here} || exit 92;" + Bounded(here) + TreeGuard(name) + NoHardLinks(here) + Unchanged(here, fingerprint)
            + $" command find {here} -type d -exec chmod {Symbolic(mode & 0x1FF)} {{}} +" + (fileMode is { } f ? $" && command find {here} -type f -exec chmod {Symbolic(f & 0x1FF)} {{}} +" : "");
        var o = await RunAsync(op, TimeSpan.FromMinutes(10), ct, writes: true);
        if (o.Exit != 0) throw Failed(o, "修改权限 " + path);
    }

    /// <summary>Root packs an item into a new <c>name.tar.gz</c> beside it (root's, 0600: it may hold what only root may
    /// read), links as links; a folder only when none of its directories is one the account can change. A failed tar
    /// removes only the archive it began. Returns the archive's name.</summary>
    public async Task<string> CompressAsync(string path, RootItem item, CancellationToken ct)
    {
        var (directory, name) = Split(path);
        string here = Here(name), archive = FileActions.ValidName(name + ".tar.gz"), a = Here(archive);
        string op = Enter(directory) + Guard + Still(here, item with { Size = null }) + (item.Kind == RootKind.Directory ? TreeGuard(name) : "") + NoHardLinks(here)
            + $" test ! -e {a} && test ! -L {a} || exit 88; exec 3> {a} || exit 82; unset TAR_OPTIONS GZIP; command tar -czf - -- {here} >&3 || {{ s=$?; command rm -f -- {a}; exit $s; }}";
        var o = await RunAsync(op, TimeSpan.FromMinutes(10), ct, writes: true);
        if (o.Exit != 0) throw Failed(o, "压缩 " + path);
        return archive;
    }

    /// <summary>Root packs a folder (links as links, while it is what the user confirmed and none of its directories is one
    /// the account can change) into a tar.gz in its own directory of this command, for the login account. Returns where it
    /// is in the staging directory; the caller reads it there and releases it.</summary>
    public async Task<string> PackAsync(string path, string fingerprint, long size, CancellationToken ct)
    {
        var (directory, name) = Split(path);
        string here = Here(name);
        string op = $"exec 6> data || exit 87; ( {Enter(directory)}{Guard} test -d {here} && test ! -L {here} || exit 92;{Bounded(here)}{TreeGuard(name)}{NoHardLinks(here)}{Unchanged(here, fingerprint)} unset TAR_OPTIONS GZIP; command tar -czf - -- {here} >&6 ) || exit $?; command chown -h {Number(owner)} data";
        var o = await RunAsync(op, Copying(size * 2), ct, keep: true);
        if (o.Exit != 0) throw Failed(o, "打包 " + path);
        return o.Directory + "/data";
    }

    /// <summary>Root makes a folder <paramref name="name"/> (root's, 0755) in a directory and unpacks into it a staged
    /// tar.gz of Studio's own (<see cref="FileActions.PackAsync"/>: entries under <c>name/</c>), which it first copies
    /// bounded into a new file of its own beside the target (removed at once; tar reads it by its descriptor) and uses only
    /// when its SHA-256 is <paramref name="hash"/>. The name
    /// must be free: nothing is merged into or written through what is there.</summary>
    public async Task UnpackNewAsync(string staged, string directory, string name, long size, string hash, CancellationToken ct)
    {
        if (!IsHash(hash)) throw new ArgumentException("SHA-256 应当是 64 位十六进制");
        string target = Here(FileActions.ValidName(name));
        string op = $"{Take(staged)} exec 5< ./in || exit 87; {Enter(Absolute(directory))}{Guard} test ! -e {target} && test ! -L {target} || exit 88; c={Here(Temporary())};"
            + $" command head -c {Number(size + 1)} <&5 > \"$c\" || {{ command rm -f -- \"$c\"; exit 87; }}; test \"$(command sha256sum < \"$c\" | command cut -c1-64)\" = {hash.ToLowerInvariant()} || {{ command rm -f -- \"$c\"; exit 85; }};"
            + $" exec 6< \"$c\"; command rm -f -- \"$c\"; ( umask 022; command mkdir -- {target} ) || exit 82; ( umask 022; unset TAR_OPTIONS GZIP; command tar -xzf - <&6 ) || exit 80";
        var o = await RunAsync(op, Copying(size * 3), ct, writes: true);
        if (o.Exit != 0) throw Failed(o, $"在 {directory} 里解开 {name}");
    }

    /// <summary>A name Studio staged: its own names only.</summary>
    static string Staged(string staged) => Regex.IsMatch(staged, "^c[0-9]+-[0-9a-f]{8}$") ? staged : throw new ArgumentException("不是暂存的名称", nameof(staged));

    /// <summary>What Studio staged, taken into root's own directory of this command as <c>in</c> by a rename (nothing of
    /// the account's is opened: a FIFO would hold the terminal, a link to a device would open it) and used only when it is
    /// a regular file (85 otherwise). Its content is still the account's: it is copied before it is checked.</summary>
    static string Take(string staged) => $"command mv -f -- ../{Staged(staged)} ./in || exit 85; test -f ./in && test ! -L ./in || exit 85;";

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
