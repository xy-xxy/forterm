#!/usr/bin/env python3
"""Starts the packaged Studio with a real window through its xshell/xftp entries, against a loopback fixture, and checks
what arrives. Own data directory; no credential store is read. Windows and macOS.

  native-check.py --app FOLDER --out FOLDER      (run it with the fixture environment's python)"""
import argparse, hashlib, json, os, pathlib, subprocess, sys, tempfile, threading, time, shutil
for stream in (sys.stdout, sys.stderr): stream.reconfigure(encoding='utf-8', errors='replace')  # a Windows console may not know Chinese
root = pathlib.Path(__file__).resolve().parents[1]
p = argparse.ArgumentParser(); p.add_argument('--app', required=True); p.add_argument('--out', required=True); p.add_argument('--idle', action='store_true')
# --looks: a background picture, the window 85 % opaque and the terminal tabs below, to see them drawn for real.
p.add_argument('--looks', action='store_true')
# --clear: "全局透明度" (the window lets the desktop show through), and the same tabs below. Without blur: a Windows VM
# draws blur as a solid colour (its transparency effects are off), which shows nothing.
p.add_argument('--clear', action='store_true')
p.add_argument('--blur', action='store_true')
a = p.parse_args()
app, out = pathlib.Path(a.app).resolve(), pathlib.Path(a.out).resolve(); out.mkdir(parents=True, exist_ok=True)
windows = os.name == 'nt'
exe = lambda n: str(app / (n + '.exe' if windows else n))
data = pathlib.Path(tempfile.mkdtemp(prefix='ft-native-'))
started = []
def end_all():
    # Only what was started here: somebody may be using the program.
    for q in started:
        if windows: subprocess.run(['taskkill', '/F', '/T', '/PID', str(q.pid)], capture_output=True)
        elif q.poll() is None:
            for child in subprocess.run(['pgrep', '-P', str(q.pid)], capture_output=True, text=True).stdout.split(): subprocess.run(['kill', '-TERM', child])
def too_long(): print('FAILED: took too long', flush=True); end_all(); os._exit(3)
watchdog = threading.Timer(420, too_long); watchdog.daemon = True; watchdog.start()
env = dict(os.environ, FORTERM_STUDIO_DATA=str(data), FORTERM_NO_ERROR_BOX='1')
class Fixture:
    def __init__(self):
        self.process = subprocess.Popen([sys.executable, str(root / 'tooling/ssh_fixture.py')], stdin=subprocess.PIPE, stdout=subprocess.PIPE, stderr=subprocess.DEVNULL, text=True, env=dict(os.environ, FIXTURE_POSIX='1'))
        info = json.loads(self.process.stdout.readline())
        self.key = hashlib.sha256(f"127.0.0.1:{info['port']}".encode()).hexdigest().upper(); self.fingerprint = info['fingerprint']
        self.url = f"ssh://synthetic:synthetic-only@127.0.0.1:{info['port']}"
    def ask(self, line): self.process.stdin.write(line + '\n'); self.process.stdin.flush(); return json.loads(self.process.stdout.readline())
    def typed(self): return bytes.fromhex(''.join(self.ask('stats')['input']))
    def stop(self):
        try: self.process.stdin.write('stop\n'); self.process.stdin.flush(); self.process.wait(5)
        except Exception: self.process.kill()
# The first for the single launches; one each for those that come at the same moment (the same one would be one session).
first_server, *others = servers = [Fixture() for _ in range(6)]
ask, typed, url = first_server.ask, first_server.typed, first_server.url
(data / 'known-hosts.json').write_text(json.dumps({f.key: f.fingerprint for f in servers}))
preferences = {'IdleKeepAlive': a.idle, 'IdleMinutes': 1}
if a.looks:
    import struct, zlib
    def chunk(kind, body): return struct.pack('>I', len(body)) + kind + body + struct.pack('>I', zlib.crc32(kind + body) & 0xffffffff)
    width, height = 640, 400
    rows = b''.join(b'\0' + b''.join(bytes((40 + x * 160 // width, 90 + y * 120 // height, 170, 255)) for x in range(width)) for y in range(height))
    picture = b'\x89PNG\r\n\x1a\n' + chunk(b'IHDR', struct.pack('>IIBBBBB', width, height, 8, 6, 0, 0, 0)) + chunk(b'IDAT', zlib.compress(rows)) + chunk(b'IEND', b'')
    (data / 'background-0a1b2c3d.png').write_bytes(picture)
    preferences.update({'BackgroundImage': 'background-0a1b2c3d.png', 'BackgroundStrength': 0.4, 'WindowOpacity': 0.85, 'TabsAtBottom': True})
if a.clear:
    preferences.update({'ClearWindow': True, 'ClearWindowBlur': a.blur, 'BackgroundStrength': 0.5, 'TabsAtBottom': True})
(data / 'preferences.json').write_text(json.dumps(preferences))
def programs():
    if windows: return [l for l in subprocess.run(['tasklist', '/FI', 'IMAGENAME eq Forterm.exe', '/FO', 'CSV', '/NH'], capture_output=True, text=True).stdout.splitlines() if 'Forterm.exe' in l]
    return subprocess.run(['pgrep', '-f', exe('Forterm')], capture_output=True, text=True).stdout.split()
if programs():
    print('Forterm is running here; not started.', programs())
    for f in servers: f.stop()
    sys.exit(2)
results, failed = [], []
def check(what, ok, detail=''):
    results.append({'check': what, 'ok': bool(ok), 'detail': str(detail)}); print('ok ' if ok else 'FAILED', what, detail, flush=True)
    if not ok: failed.append(what)
def until(condition, seconds):
    end = time.time() + seconds
    while time.time() < end:
        if condition(): return True
        time.sleep(.5)
    return False
def shot(name):
    if not windows: return
    script = "Add-Type -AssemblyName System.Windows.Forms,System.Drawing; $b=[System.Windows.Forms.SystemInformation]::VirtualScreen; $i=New-Object System.Drawing.Bitmap $b.Width,$b.Height; ([System.Drawing.Graphics]::FromImage($i)).CopyFromScreen($b.Left,$b.Top,0,0,$i.Size); $i.Save('" + str(out / (name + '.png')) + "')"
    subprocess.run(['powershell', '-NoProfile', '-Command', script], capture_output=True, timeout=60)
# Windows only: the real mouse and keyboard, and where things are on the screen (UI Automation).
UI = r'''
$ErrorActionPreference='Stop'
[Console]::OutputEncoding=[Text.Encoding]::UTF8
Add-Type -AssemblyName UIAutomationClient,UIAutomationTypes,System.Windows.Forms
Add-Type @"
using System; using System.Runtime.InteropServices;
public static class Native {
  [DllImport("user32.dll")] public static extern bool SetProcessDPIAware();
  [DllImport("user32.dll")] public static extern bool SetCursorPos(int x, int y);
  [DllImport("user32.dll")] public static extern void mouse_event(uint f, uint x, uint y, uint d, UIntPtr e);
  [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr w);
  [DllImport("user32.dll")] public static extern bool IsZoomed(IntPtr w);
  [DllImport("user32.dll")] public static extern bool IsIconic(IntPtr w);
  [DllImport("user32.dll")] public static extern bool ShowWindow(IntPtr w, int cmd);
}
"@
[void][Native]::SetProcessDPIAware()
$A=[System.Windows.Automation.AutomationElement]; $T=[System.Windows.Automation.TreeScope]
function By($p,$v) { New-Object System.Windows.Automation.PropertyCondition($p,$v) }
$process=Get-Process Forterm | Where-Object { $_.MainWindowHandle -ne 0 } | Select-Object -First 1
$C=[System.Windows.Automation.ControlType]
# A window that belongs to another is below it.
function Windows { $main.FindAll($T::Descendants,(By $A::ControlTypeProperty $C::Window)) }
$main=$A::FromHandle($process.MainWindowHandle)
function Find($in,$name,$type=$C::Button) { $in.FindFirst($T::Descendants,(New-Object System.Windows.Automation.AndCondition((By $A::NameProperty $name),(By $A::ControlTypeProperty $type)))) }
function Click($x,$y,$times=1) { [void][Native]::SetCursorPos([int]$x,[int]$y); Start-Sleep -Milliseconds 150; for($i=0;$i -lt $times;$i++){ [Native]::mouse_event(2,0,0,0,[UIntPtr]::Zero); [Native]::mouse_event(4,0,0,0,[UIntPtr]::Zero); Start-Sleep -Milliseconds 60 }; Start-Sleep -Milliseconds 900 }
function ClickOn($e) { $r=$e.Current.BoundingRectangle; Click ($r.X+$r.Width/2) ($r.Y+$r.Height/2) }
[void][Native]::SetForegroundWindow($process.MainWindowHandle); Start-Sleep -Milliseconds 500
'''
def ui(script):
    import base64
    code = base64.b64encode((UI + script).encode('utf-16-le')).decode()
    done = subprocess.run(['powershell', '-NoProfile', '-NonInteractive', '-ExecutionPolicy', 'Bypass', '-EncodedCommand', code], capture_output=True, timeout=90)
    return done.stdout.decode('utf-8', 'replace').strip() or 'ERROR ' + done.stderr.decode('utf-8', 'replace')[-400:]
first = None
try:
    first = subprocess.Popen([exe('xshell'), '-newtab', '合成演示', '-url', url], env=env); started.append(first)
    check('xshell opens one shell', until(lambda: ask('stats')['shells'] == 1, 60))
    check('and the files on the same connection', until(lambda: ask('stats')['sftp'] == 1, 30))
    time.sleep(6); shot('terminal')
    s = ask('stats'); check('one connection, one login, one program', s['connections'] == 1 and s['auth'] == 1 and len(programs()) == 1, f"connections {s['connections']} logins {s['auth']} programs {len(programs())}")
    check('nothing was typed into the terminal', typed() == b'', typed())
    check('the entry waits for the program', first.poll() is None, first.poll())
    two = [subprocess.Popen([exe('xftp'), '-newtab', '合成文件', '-url', url], env=env) for _ in range(2)]; started.extend(two)
    check('later entries hand over and end with 0', until(lambda: all(q.poll() is not None for q in two), 30) and all(q.returncode == 0 for q in two), [q.returncode for q in two])
    time.sleep(5); shot('files')
    s = ask('stats'); check('the same launch twice is one session', s['sftp'] == 2 and s['shells'] == 1 and s['connections'] == 2 and s['auth'] == 2 and len(programs()) == 1, f"sftp {s['sftp']} shells {s['shells']} connections {s['connections']} logins {s['auth']}")
    bare = subprocess.Popen([exe('Forterm')], env=env); started.append(bare)
    check('a second Forterm without arguments hands over and ends with 0', until(lambda: bare.poll() is not None, 30) and bare.returncode == 0 and len(programs()) == 1, f"exit {bare.returncode} programs {len(programs())}")
    many = [subprocess.Popen([exe('xshell'), '-newtab', f'批量 {i + 1}', '-url', f.url], env=env) for i, f in enumerate(others)]; started.extend(many)
    check('five different ones at once are all taken', until(lambda: all(q.poll() is not None for q in many), 40) and all(q.returncode == 0 for q in many), [q.returncode for q in many])
    check('and open five sessions', until(lambda: all(f.ask('stats')['shells'] == 1 for f in others), 60), [f.ask('stats')['shells'] for f in others]); time.sleep(3); shot('many')
    if a.idle:
        check('keep-alive sends into each of the six after a minute', until(lambda: all(f.typed() == b' \x7f' for f in servers), 110), [f.typed() for f in servers])
    else:
        time.sleep(65); check('off: still nothing after a minute', all(f.typed() == b'' for f in servers), [f.typed() for f in servers])
    if windows:
        answer = ui("$w=$main.Current.BoundingRectangle; $s=[System.Windows.Forms.SystemInformation]::WorkingArea; \"$([int]$w.X) $([int]$w.Y) $([int]$w.Right) $([int]$w.Bottom) | $($s.X) $($s.Y) $($s.Right) $($s.Bottom)\"")
        try: w, area = [[int(v) for v in part.split()] for part in answer.split('|')]; inside = w[0] >= area[0] - 9 and w[1] >= area[1] - 9 and w[2] <= area[2] + 9 and w[3] <= area[3] + 9
        except Exception: inside = False
        check('the whole window is on the screen', inside, answer)
        answer = ui("[void][Native]::ShowWindow($process.MainWindowHandle, 6); Start-Sleep -Milliseconds 500; \"$([Native]::IsIconic($process.MainWindowHandle))\"")
        check('the window can be minimised', answer == 'True', answer)
        wake1 = subprocess.Popen([exe('Forterm')], env=env); started.append(wake1)
        woke1 = until(lambda: wake1.poll() is not None, 30) and wake1.returncode == 0 and until(lambda: ui("\"$([Native]::IsIconic($process.MainWindowHandle))\"") == 'False', 10)
        check('a bare launch restores a minimised window', woke1 and len(programs()) == 1, f"exit {wake1.returncode} programs {len(programs())}")
        answer = ui("[void][Native]::ShowWindow($process.MainWindowHandle, 3); Start-Sleep -Milliseconds 400; [void][Native]::ShowWindow($process.MainWindowHandle, 6); Start-Sleep -Milliseconds 500; \"$([Native]::IsIconic($process.MainWindowHandle))\"")
        check('a maximised window can be minimised', answer == 'True', answer)
        wake2 = subprocess.Popen([exe('Forterm')], env=env); started.append(wake2)
        woke2 = (until(lambda: wake2.poll() is not None, 30) and wake2.returncode == 0
                 and until(lambda: ui("\"$([Native]::IsIconic($process.MainWindowHandle)) $([Native]::IsZoomed($process.MainWindowHandle))\"") == 'False True', 10))
        check('a bare launch restores a maximised-then-minimised window back to maximised', woke2 and len(programs()) == 1, f"exit {wake2.returncode} programs {len(programs())}")
        answer = ui("[void][Native]::ShowWindow($process.MainWindowHandle, 9); Start-Sleep -Milliseconds 500; \"$([Native]::IsIconic($process.MainWindowHandle)) $([Native]::IsZoomed($process.MainWindowHandle))\"")
        check('restored back to normal window size for mouse checks', answer == 'False False', answer)
        before = [len(f.typed()) for f in servers]
        answer = ui("ClickOn (Find $main '系统配置'); (Windows | ForEach-Object { $_.Current.Name }) -join '|'"); shot('settings')
        check('the mouse opens the settings', '系统配置' in answer.split('|'), answer)
        answer = ui("foreach($x in Windows){ $x.GetCurrentPattern([System.Windows.Automation.WindowPattern]::Pattern).Close() }; Start-Sleep 1; @(Windows).Count"); check('and close them again', answer == '0', answer)
        answer = ui("$r=$main.Current.BoundingRectangle; $t=Find $main '系统配置'; Click ($t.Current.BoundingRectangle.X-120) ($r.Y+18) 2; $z=[Native]::IsZoomed($process.MainWindowHandle); Click ($t.Current.BoundingRectangle.X-120) ($r.Y+18) 1; \"$z\""); shot('maximised')
        check('a double click on the title bar maximises', answer == 'True', answer)
        # Into the terminal in front: text, Chinese, Enter.
        answer = ui("$r=$main.Current.BoundingRectangle; Click ($r.X+$r.Width*0.5) ($r.Y+$r.Height*0.5); [System.Windows.Forms.SendKeys]::SendWait('echo ok{ENTER}'); Start-Sleep -Milliseconds 800; 'sent'")
        arrived = until(lambda: any(f.typed()[n:] == b'echo ok\r' for f, n in zip(servers, before)), 8)
        check('the keyboard reaches the terminal, and only that one', arrived and sum(len(f.typed()) - n for f, n in zip(servers, before)) == 8, [f.typed()[n:] for f, n in zip(servers, before)]); shot('typed')
        # "关联文件会话" with the real mouse (a user found it unresponsive on Windows; every headless test opens it). First a button
        # of the same kind of header: "新建终端" gives the server one more shell.
        shells = sum(f.ask('stats')['shells'] for f in servers)
        answer = ui("ClickOn (Find $main '新建终端'); Start-Sleep -Milliseconds 1500; 'clicked'")
        check('a button in a column header works with the mouse ("新建终端")', until(lambda: sum(f.ask('stats')['shells'] for f in servers) == shells + 1, 15), answer)
        # Buttons that open a menu: whether one opened is seen on the screen, as what changes below the button (or above it,
        # where a menu near the bottom of the window opens upwards) after the click, with the pointer moved away (no tool tip). "快速命令" and "排序和显示" are the same kind of button, to compare;
        # UI Automation may not see menus at all. PowerShell's names ignore case: $t would be $T (the tree scope).
        probe = ("Add-Type -AssemblyName System.Drawing; "
                 "function Grab($r,$up) { $i=New-Object System.Drawing.Bitmap 320,240; $y=$(if($up){ [int]$r.Y-242 } else { [int]($r.Y+$r.Height+2) }); ([System.Drawing.Graphics]::FromImage($i)).CopyFromScreen([int]$r.X-20,$y,0,0,$i.Size); $i } "
                 "function Differ($a,$b) { $n=0; for($x=0;$x -lt 320;$x+=4){ for($y=0;$y -lt 240;$y+=4){ if($a.GetPixel($x,$y).ToArgb() -ne $b.GetPixel($x,$y).ToArgb()){ $n++ } } }; $n } "
                 "function Away { $w=$main.Current.BoundingRectangle; [void][Native]::SetCursorPos([int]($w.X+$w.Width-40),[int]($w.Y+$w.Height-40)); Start-Sleep -Milliseconds 300 } "
                 "function Opens($name) { $b=Find $main $name; if(-not $b){ return $name + ':none' }; $r=$b.Current.BoundingRectangle; Away; Start-Sleep -Milliseconds 600; $below=Grab $r $false; $above=Grab $r $true; ClickOn $b; Away; Start-Sleep -Milliseconds 900; "
                 "$n=[Math]::Max((Differ $below (Grab $r $false)),(Differ $above (Grab $r $true))); "
                 "[System.Windows.Forms.SendKeys]::SendWait('{ESC}'); Start-Sleep -Milliseconds 500; $name + '=' + $n } ")
        answer = ui(probe + "@((Opens '快速命令'), (Opens '排序和显示'), (Opens '关联文件会话')) -join ' '"); shot('menus')
        print('points changed below each button after a click (of 4800):', answer, flush=True)
        seen = dict(part.split('=', 1) for part in answer.split() if '=' in part)
        changed = lambda name: int(seen.get(name, '0')) if seen.get(name, '0').isdigit() else 0
        check('a menu button opens its menu with the mouse ("快速命令")', changed('快速命令') > 150, answer)
        check('"排序和显示" opens its menu', changed('排序和显示') > 150, answer)
        check('the chain icon of the file column opens the list of file sessions', changed('关联文件会话') > 150, answer)
        # And choosing a file session there shows its files: the menu offers "解除关联" afterwards.
        menu = ("$root=[System.Windows.Automation.AutomationElement]::RootElement; "
                "function Items { foreach($top in @($root.FindAll($T::Children,(By $A::ProcessIdProperty $process.Id)))){ $top.FindAll($T::Descendants,(By $A::ControlTypeProperty $C::MenuItem)) } } ")
        answer = ui(menu + "ClickOn (Find $main '关联文件会话'); Start-Sleep -Milliseconds 600; $listed=(@(Items) | ForEach-Object { $_.Current.Name }) -join '|'; "
                    "$item=@(Items) | Where-Object { $_.Current.Name -like '合成文件*' } | Select-Object -First 1; if($item){ ClickOn $item }; Start-Sleep -Milliseconds 800; "
                    "ClickOn (Find $main '关联文件会话'); Start-Sleep -Milliseconds 600; $relisted=(@(Items) | ForEach-Object { $_.Current.Name }) -join '|'; "
                    "[System.Windows.Forms.SendKeys]::SendWait('{ESC}'); $listed + ' || ' + $relisted"); shot('linked')
        listed, _, relisted = answer.partition(' || ')
        check('its list names the open file session', '合成文件' in listed, answer)
        check('and choosing it shows its files there', '解除关联' in relisted, answer)
    check('still running', first.poll() is None and len(programs()) == 1)
finally:
    end_all()
    if first is not None:
        try: first.wait(20)
        except subprocess.TimeoutExpired: first.kill()
        check('the entry ends with the program', first.returncode is not None, first.returncode)
    for f in servers: f.stop()
    (out / 'native-check.json').write_text(json.dumps(results, ensure_ascii=False, indent=2), encoding='utf-8')
    shutil.rmtree(data, ignore_errors=True)
sys.exit(1 if failed else 0)
