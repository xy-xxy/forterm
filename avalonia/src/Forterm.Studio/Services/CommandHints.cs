using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Forterm.Studio.Controls;
using Forterm.Studio.Library;

namespace Forterm.Studio.Services;

/// <summary>One suggestion: the whole command, and what the list says beside it (where it comes from, or what it does).</summary>
public sealed record CommandHint(string Text, string Note);

/// <summary>What is suggested for what has been typed: <see cref="Ghost"/>, the rest of the best one (drawn after the
/// cursor, Tab types it), and <see cref="Others"/>, further ones for the list below (at most <see cref="CommandHints.MostOthers"/>).
/// Every suggestion begins with what was typed, so taking one is typing its rest.</summary>
public sealed record CommandSuggestion(string Input, CommandHint Best, IReadOnlyList<CommandHint> Others)
{
    public string Ghost => Best.Text[Input.Length..];
}

/// <summary>"命令提示" (alpha.23): while the user types at a shell prompt, what could come next. From the commands typed
/// before on that host (<see cref="CommandHistory"/>, most recent first), the quick commands, and common Linux commands
/// with a note on what they do. Only suggestions that begin with what was typed: taking one types the rest, nothing is
/// erased or replaced.</summary>
public sealed class CommandHints(CommandHistory history)
{
    public const int MostOthers = 5;

    public CommandHistory History => history;

    /// <summary>Suggestions for <paramref name="input"/> on the host <paramref name="key"/> (see <see cref="CommandHistory.Key"/>);
    /// null when there is none, or nothing has been typed.</summary>
    public CommandSuggestion? Suggest(string? key, string input, IEnumerable<QuickCommand>? quick, bool remembered = true)
    {
        if (input.Trim().Length == 0 || input.Length > 400) return null;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var found = new List<CommandHint>();
        void Take(string text, string note)
        {
            if (found.Count > MostOthers || text.Length <= input.Length || !text.StartsWith(input, StringComparison.Ordinal) || !seen.Add(text)) return;
            found.Add(new CommandHint(text, note));
        }
        if (remembered && key != null) foreach (string past in history.Recent(key)) Take(past, "输入过");
        foreach (var q in quick ?? []) if (q.LineCount == 1) Take(q.FirstLine, "快速命令：" + q.Name);
        foreach (var (text, note) in Common) Take(text, note);
        return found.Count == 0 ? null : new CommandSuggestion(input, found[0], found.Skip(1).ToArray());
    }

    /// <summary>The prompt and what follows it on a line of the screen, or null when the line does not begin with what
    /// looks like a shell's prompt (a program's question, a menu, a password). The prompt is the longest beginning of the
    /// line, ending before a space and within its first 200 characters, that looks like one
    /// (<see cref="StudioTerminalControl.LooksLikePrompt"/>): oh-my-zsh's "➜  web git:(main) ✗" is one prompt, not "➜  web".
    /// What was typed rarely looks like a prompt itself ("echo a # b" does not).</summary>
    public static (string Prompt, string Input)? Split(string line)
    {
        int found = -1;
        for (int i = 1; i <= Math.Min(line.Length, 200); i++)
        {
            if (i < line.Length && line[i] != ' ') continue;
            string prompt = line[..i];
            if (prompt.Trim().Length > 0 && StudioTerminalControl.LooksLikePrompt(prompt)) found = i;
        }
        if (found < 0) return null;
        return (line[..found], found < line.Length ? line[(found + 1)..] : "");
    }

    /// <summary>Common commands of Linux servers and what they do. Nothing that destroys by itself (rm -rf, mkfs, dd,
    /// shutdown): a suggestion is one Tab and one Enter away.</summary>
    public static readonly IReadOnlyList<(string Text, string Note)> Common =
    [
        ("ls -la", "列出所有文件，含隐藏文件和权限"), ("ls -lh", "列出文件，大小便于阅读"), ("ls -lt", "按修改时间排列"),
        ("cd ..", "上一级目录"), ("cd -", "回到上一个目录"), ("pwd", "显示当前目录"),
        ("df -h", "各磁盘的空间"), ("du -sh *", "当前目录下各项的大小"), ("du -sh", "当前目录的总大小"), ("free -h", "内存使用"),
        ("top", "进程和资源实时查看"), ("htop", "更好看的 top（需要安装）"), ("ps aux", "所有进程"), ("ps -ef | grep ", "按名字找进程"),
        ("kill -9 ", "强制结束进程（填进程号）"), ("uptime", "运行时间和负载"), ("uname -a", "内核和系统信息"), ("cat /etc/os-release", "发行版版本"),
        ("hostname -I", "本机 IP 地址"), ("ip addr", "网卡和 IP 地址"), ("ip route", "路由表"), ("ss -tlnp", "正在监听的 TCP 端口和进程"),
        ("ss -anp | grep ", "按端口或进程找连接"), ("netstat -tlnp", "正在监听的端口（旧工具）"), ("ping -c 4 ", "测试网络连通"),
        ("curl -I ", "只看网址的响应头"), ("curl -sS ", "请求网址"), ("wget ", "下载文件"), ("telnet ", "测试端口是否通"),
        ("tail -f ", "实时跟踪日志"), ("tail -n 200 ", "看文件最后 200 行"), ("head -n 50 ", "看文件前 50 行"), ("less ", "分页查看文件"),
        ("cat ", "显示文件内容"), ("grep -rn ", "在目录里递归搜索文字"), ("grep -i ", "忽略大小写搜索"), ("find . -name ", "按名字找文件"),
        ("find . -mtime -1", "一天内改过的文件"), ("wc -l ", "统计行数"), ("sort | uniq -c | sort -rn", "统计重复次数并排序"),
        ("chmod +x ", "加上执行权限"), ("chmod 644 ", "文件权限改为 rw-r--r--"), ("chmod 755 ", "权限改为 rwxr-xr-x"), ("chown -R ", "递归修改属主"),
        ("mkdir -p ", "创建目录（含上级）"), ("cp -r ", "复制目录"), ("cp -a ", "复制并保留属性"), ("mv ", "移动或改名"), ("ln -s ", "创建软链接"),
        ("tar -czvf ", "打包压缩为 .tar.gz"), ("tar -xzvf ", "解压 .tar.gz"), ("tar -tzvf ", "查看 .tar.gz 里有什么"), ("unzip ", "解压 .zip"), ("zip -r ", "压缩为 .zip"),
        ("systemctl status ", "服务状态"), ("systemctl restart ", "重启服务"), ("systemctl start ", "启动服务"), ("systemctl stop ", "停止服务"),
        ("systemctl enable ", "开机自启"), ("systemctl list-units --type=service", "所有服务"), ("journalctl -u ", "某个服务的日志"),
        ("journalctl -f", "实时跟踪系统日志"), ("journalctl -xe", "最近的系统日志和错误"), ("dmesg -T | tail", "内核消息"),
        ("docker ps", "运行中的容器"), ("docker ps -a", "所有容器"), ("docker images", "镜像列表"), ("docker logs -f --tail 200 ", "跟踪容器日志"),
        ("docker exec -it ", "进入容器"), ("docker compose up -d", "后台启动 compose 服务"), ("docker compose ps", "compose 服务状态"),
        ("kubectl get pods -A", "所有命名空间的 Pod"), ("kubectl get pods -n ", "某个命名空间的 Pod"), ("kubectl logs -f ", "跟踪 Pod 日志"),
        ("kubectl describe pod ", "Pod 详情"), ("kubectl get svc -A", "所有服务"),
        ("git status", "工作区状态"), ("git log --oneline -20", "最近 20 次提交"), ("git pull", "拉取更新"), ("git diff", "未提交的改动"),
        ("vim ", "编辑文件"), ("vi ", "编辑文件"), ("nano ", "编辑文件（简单）"), ("history | grep ", "在命令历史里找"),
        ("which ", "命令在哪里"), ("crontab -l", "定时任务"), ("crontab -e", "编辑定时任务"), ("date", "当前时间"), ("timedatectl", "时间和时区"),
        ("lsblk", "磁盘和分区"), ("mount | column -t", "挂载情况"), ("lsof -i :", "谁在用某个端口"), ("vmstat 1 5", "CPU、内存、IO 概况"),
        ("iostat -x 1 3", "磁盘 IO（需要 sysstat）"), ("last -n 20", "最近登录记录"), ("who", "当前登录用户"), ("id", "当前用户和所在组"),
        ("sudo -i", "切换为 root（sudo）"), ("su -", "切换为 root"), ("exit", "退出当前 shell"), ("clear", "清屏"),
        ("echo $PATH", "可执行文件的查找路径"), ("env | grep ", "查环境变量"), ("source ~/.bashrc", "重新加载 bash 配置"),
        ("firewall-cmd --list-all", "防火墙规则（firewalld）"), ("iptables -L -n", "防火墙规则（iptables）"),
        ("nginx -t", "检查 nginx 配置"), ("nginx -s reload", "重新加载 nginx 配置"), ("java -version", "Java 版本"), ("python3 --version", "Python 版本"),
        ("yum install -y ", "安装软件（yum）"), ("dnf install -y ", "安装软件（dnf）"), ("apt install -y ", "安装软件（apt）"), ("apt update", "更新软件列表（apt）"),
        ("rpm -qa | grep ", "查已安装的软件包"), ("scp ", "复制文件到别的机器"), ("rsync -avz ", "同步文件"),
    ];
}

/// <summary>Commands typed at a shell prompt, per host, most recent first (at most <see cref="MostPerHost"/> per host,
/// <see cref="MostHosts"/> hosts, <see cref="MostBytes"/> on disk). Saved in <c>command-history.json</c> of the data
/// directory (plain text, like a shell's own history), keyed by a hash of the host, never its name; one instance per
/// directory (<see cref="For"/>), shared by every window, so that one window's save or "清空" is every window's. Written
/// a moment after the last change, off the UI thread. A file that cannot be read is never overwritten (until "清空").
/// What looks like it holds a secret is never kept (<see cref="IsSecret"/>), nor a line that begins with a space (the
/// shells' own way of keeping one out), nor one with control characters or longer than 400. Without a directory, it is
/// kept in memory only.</summary>
public sealed partial class CommandHistory
{
    public const int MostPerHost = 300, MostHosts = 60, Longest = 400, MostBytes = 2 * 1024 * 1024;
    const string FileName = "command-history.json";
    static readonly JsonSerializerOptions Json = new() { WriteIndented = false, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
    static readonly Dictionary<string, CommandHistory> Shared = new(StringComparer.Ordinal);

    readonly string? path;
    readonly object gate = new();
    readonly SemaphoreSlim writing = new(1, 1);
    Dictionary<string, Entry> hosts = new(StringComparer.Ordinal);
    bool unreadable, scheduled;

    sealed class Entry
    {
        public DateTime Used { get; set; }
        public List<string> Commands { get; set; } = new();
    }

    /// <summary>The history of a data directory, the same for every window.</summary>
    public static CommandHistory For(string directory)
    {
        lock (Shared)
        {
            string full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
            if (!Shared.TryGetValue(full, out var history)) Shared[full] = history = new CommandHistory(full);
            return history;
        }
    }

    public CommandHistory(string? directory)
    {
        path = directory == null ? null : Path.Combine(directory, FileName);
        if (path == null || !File.Exists(path)) return;
        try
        {
            if (new FileInfo(path).Length > 2 * MostBytes) { unreadable = true; return; }
            var loaded = JsonSerializer.Deserialize<Dictionary<string, Entry>>(File.ReadAllBytes(path), Json) ?? new();
            foreach (var (key, entry) in loaded.Take(MostHosts))
                if (IsKey(key) && entry?.Commands is { } commands)
                    hosts[key] = new Entry { Used = entry.Used, Commands = commands.Where(c => c is { Length: > 0 } && Keeps(c)).Distinct(StringComparer.Ordinal).Take(MostPerHost).ToList() };
        }
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException or NotSupportedException)
        {
            hosts = new(StringComparer.Ordinal);
            unreadable = true;
        }
    }

    /// <summary>The key of a host: SHA-256 of its address, port and (for a session the controller opened, whose user is a
    /// one-time ticket) the title the controller gave it. Not a secret: it keeps names out of the file, nothing more.</summary>
    public static string Key(string host, int port, string? title = null) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes("forterm-command-history:" + host.Trim().ToLowerInvariant() + ":" + port + (title != null ? ":" + title : ""))));

    static bool IsKey(string key) => key is { Length: 64 } && key.All(char.IsAsciiHexDigit) || key == "local";

    public IReadOnlyList<string> Recent(string key) { lock (gate) return hosts.TryGetValue(key, out var entry) ? entry.Commands.ToArray() : []; }

    /// <summary>A command was run: it goes to the front (once). False when it is not kept.</summary>
    public bool Add(string key, string command)
    {
        command = command.TrimEnd();
        if (!IsKey(key) || command.Trim().Length == 0 || !Keeps(command)) return false;
        lock (gate)
        {
            if (!hosts.TryGetValue(key, out var entry))
            {
                if (hosts.Count >= MostHosts) hosts.Remove(hosts.MinBy(h => h.Value.Used).Key);
                hosts[key] = entry = new Entry();
            }
            entry.Used = DateTime.UtcNow;
            entry.Commands.Remove(command);
            entry.Commands.Insert(0, command);
            if (entry.Commands.Count > MostPerHost) entry.Commands.RemoveRange(MostPerHost, entry.Commands.Count - MostPerHost);
        }
        SaveSoon();
        return true;
    }

    public int Count { get { lock (gate) return hosts.Values.Sum(h => h.Commands.Count); } }

    /// <summary>"清空命令历史": in memory and on disk (also a file that could not be read).</summary>
    public void Clear()
    {
        lock (gate)
        {
            hosts.Clear();
            unreadable = false;
        }
        if (path == null) return;
        writing.Wait();
        try { File.Delete(path); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        finally { writing.Release(); }
    }

    /// <summary>A save a moment after the last change, off the UI thread.</summary>
    void SaveSoon()
    {
        lock (gate)
        {
            if (path == null || unreadable || scheduled) return;
            scheduled = true;
        }
        _ = Task.Run(async () =>
        {
            await Task.Delay(Delay);
            await FlushAsync();
        });
    }

    /// <summary>Tests: how long a save waits for more.</summary>
    internal static TimeSpan Delay { get; set; } = TimeSpan.FromMilliseconds(800);

    /// <summary>Writes what is there now (atomically), within <see cref="MostBytes"/>: the hosts used longest ago go first.</summary>
    internal async Task FlushAsync()
    {
        byte[] data;
        lock (gate)
        {
            scheduled = false;
            if (path == null || unreadable) return;
            var kept = new Dictionary<string, Entry>(hosts, StringComparer.Ordinal);
            data = JsonSerializer.SerializeToUtf8Bytes(kept, Json);
            while (data.Length > MostBytes && kept.Count > 0)
            {
                kept.Remove(kept.MinBy(h => h.Value.Used).Key);
                data = JsonSerializer.SerializeToUtf8Bytes(kept, Json);
            }
        }
        await writing.WaitAsync();
        try
        {
            // Nothing kept (cleared meanwhile): no file.
            if (data.Length <= 2) { File.Delete(path); return; }
            string temp = path + ".tmp";
            await File.WriteAllBytesAsync(temp, data);
            File.Move(temp, path, overwrite: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        finally { writing.Release(); }
    }

    static bool Keeps(string command) =>
        command.Length <= Longest && !command.StartsWith(' ') && !command.Any(char.IsControl) && !IsSecret(command);

    /// <summary>What may hold a password, a key or a token: such a command is saved nowhere. Some tools take one on their
    /// command line so often that none of their lines is kept.</summary>
    public static bool IsSecret(string command) => SecretWords().IsMatch(command) || SecretShapes().IsMatch(command) || SecretTools().IsMatch(command);

    [GeneratedRegex(@"pass(word|wd|phrase)?\b|passwd|\bpwd\s*=|token|secret|api[_-]?key|access[_-]?key|private[_-]?key|credential|authorization|bearer\s|cookie|identified\s+by|sshpass|\bvault\b|community|isakmp|key-string|--stdin|\bsudo\b[^|;&]{0,200}\s-S\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex SecretWords();

    // mysql -pXXXX, --password..., anything before "@" in an address, curl -u user:pass, a variable of a secret set anywhere
    // (MYSQL_PWD=, DB_PASS=, export TOKEN=), a key or signature in a query string.
    [GeneratedRegex(@"(^|\s)-p\S|--pass\S*|://[^/\s@]{1,300}@|(^|\s)-u\s?\S{1,200}:\S|\w{0,100}(PWD|PASS|PASSWD|PASSWORD|TOKEN|SECRET|KEY|AUTH|CRED)\w{0,100}=|[?&](sig|signature|key|token|access_token|auth|password|pwd|secret)=", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex SecretShapes();

    // Tools that take a password, key or community on their command line, and logins to registries and clouds.
    [GeneratedRegex(@"(^|[\s;|&(])(mongo|mongosh|redis-cli|sqlplus|sqlcmd|isql|ipmitool|mosquitto_pub|mosquitto_sub|ldapsearch|ldapadd|ldapmodify|ldapdelete|ldappasswd|smbclient|rpcclient|lftp|etcdctl|snmpwalk|snmpget|snmpset|snmpbulkwalk|ssh-keygen|openssl|usermod|useradd|chpasswd|htpasswd|mysqladmin|mysqldump|kinit|7z|7za)(\s|$)|\b(docker|podman|nerdctl|buildah|skopeo|helm|oc|az|npm|cf|gh)\s+(registry\s+)?login\b|\b(zip|unzip)\b.*\s-P\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex SecretTools();
}
