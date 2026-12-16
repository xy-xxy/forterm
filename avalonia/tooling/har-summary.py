#!/usr/bin/env python3
"""Turns a browser HAR recording (DevTools → Network → "Save all as HAR") of a bastion portal into a summary that keeps
the shape of the conversation and none of its secrets: the order of the requests, methods, paths, parameter and field
names, status codes, cookie names and the structure of JSON answers. Every value that could be a password, a one-time
code, a cookie, a token, a ticket, an address, a user or an asset name is replaced by its kind and length.

Local only: reads one file, writes summary (and optional static .js copies outside the repo), opens no connection.

  har-summary.py RECORDING.har SUMMARY.txt [--scripts DIR]
"""
import argparse, base64, html, json, os, re, sys, urllib.parse
from collections import Counter, defaultdict
from datetime import datetime

REPO_ROOT = os.path.realpath(os.path.join(os.path.dirname(__file__), '..', '..'))
RE_RECORD_HINT = '请在浏览器 DevTools → Network 勾选 Preserve log 重新录制，使用 "Save all as HAR with content" 导出，并确认文件开头是 {。'

SENSITIVE = re.compile(r'pass|pwd|secret|token|otp|totp|mfa|code|captcha|ticket|cookie|session|sess|auth|key|sign|nonce|salt|cred|jwt|csrf|xsrf|verify|sms|phone|mobile|mail|user|name|account|login|tenant|host|ip|addr|url|uri|path|redirect|callback', re.I)
ENUMISH = re.compile(r'^[a-z_]{1,12}$')
IPV4 = re.compile(r'(?<![\d.])(?:\d{1,3}\.){3}\d{1,3}(?![\d.])')
HOSTISH = re.compile(r'(?<![\w.-])(?:[A-Za-z0-9-]{1,63}\.){1,10}[A-Za-z]{2,63}(?![\w-])')
LONG = re.compile(r'[A-Za-z0-9+/=_-]{16,}')
BROWSER = {'accept', 'accept-encoding', 'accept-language', 'cache-control', 'connection', 'content-length', 'content-type', 'cookie', 'dnt', 'host',
           'if-modified-since', 'if-none-match', 'origin', 'pragma', 'priority', 'referer', 'upgrade-insecure-requests', 'user-agent', 'upgrade',
           'origin-agent-cluster', 'range', 'te', 'purpose'}
STATIC = re.compile(r'\.(?:js|mjs|jgz|css|png|jpe?g|gif|svg|ico|woff2?|ttf|eot|map|webp)(?:$|\?)', re.I)
# A server-side entry file as one path segment (index.php, login.jsp): the name of a script, not of a host. One name and
# one of these suffixes only, so that a real host name (portal.example.invalid, corp.lan, a.corp.php) is still taken out.
ENTRY_FILE = re.compile(r'[A-Za-z0-9_-]{1,32}\.(?:php|jsp|aspx|jgz)')

hosts = {}
def host_name(netloc):
    if netloc not in hosts: hosts[netloc] = '‹门户›' if not hosts else f'‹其他主机{len(hosts)}›'
    return hosts[netloc]

def kind(value, strict_query=False):
    """What a value is, never what it says."""
    if value is None: return 'null'
    if isinstance(value, bool): return 'true' if value else 'false'
    if isinstance(value, (int, float)): return '数字'
    s = str(value)
    if s == '': return '空'
    if re.fullmatch(r'-?\d{1,18}', s): return f'数字文本({len(s)})'
    if re.fullmatch(r'[0-9a-fA-F-]{32,36}', s): return '标识'
    if s.count('.') == 2 and all(re.fullmatch(r'[A-Za-z0-9_-]+', p) for p in s.split('.')) and len(s) > 40: return f'JWT({len(s)})'
    if '://' in s: return '网址(' + url_shape(s, strict_query=strict_query) + ')'
    return f'文本({len(s)})'

# The portal's own product numbers and names (protocols, client tools): constants of the vendor, nobody's data. Only
# under these field names of the fort portal, and only when they are digits, ASCII words, spaces and the ":" and "|" of
# its lists: no dots or dashes, so that no address, host name or id of an installation can pass.
VENDOR = re.compile(r'^(?:fortProtocolClient|fortOperationsProtocol|fortOperationsProtocolId|fortOperationsProtocolName|fortClientToolId|fortResourceTypeId|opsMethod)$')
VENDOR_VALUE = re.compile(r'^[0-9A-Za-z:| ]{1,400}$')
ENUM_INT = {'loginType'}
ENVELOPE_SIBLINGS = {'msg', 'message', 'errorMsg', 'data', 'result', 'status', 'heartCount', 'success'}

def text_value(key, value):
    """Short lower-case words under harmless keys (protocol: ssh, status: ok) stay; everything else is its kind."""
    leaf = str(key or '').split('.')[-1]
    if isinstance(value, str) and VENDOR.match(leaf) and VENDOR_VALUE.match(value): return value
    if isinstance(value, str) and ENUMISH.match(value) and not SENSITIVE.search(key or ''): return value
    if isinstance(value, bool) or value is None: return kind(value)
    if isinstance(value, int) and not isinstance(value, bool) and leaf in ENUM_INT and 0 <= value <= 99: return str(value)
    if isinstance(value, (int, float)) and not SENSITIVE.search(key or '') and abs(value) < 1000 and float(value).is_integer(): return str(int(value))
    return kind(value)

def field(name):
    """A field or parameter name: kept (marked, so that the last guard does not take it for a host name), unless it
    holds numbers long enough to be somebody's."""
    name = re.sub(r'\d{6,}', '{数字}', str(name))[:80]
    return '⟦' + name.replace('⟦', '').replace('⟧', '') + '⟧'

def segment(seg):
    if seg == '': return seg
    s = urllib.parse.unquote(seg)
    if re.fullmatch(r'\d+', s): return '{数字}'
    if re.fullmatch(r'[0-9a-fA-F-]{32,36}', s): return '{标识}'
    if ENTRY_FILE.fullmatch(s) and not re.search(r'\d{6,}', s): return s
    if (m := re.fullmatch(r'.{1,200}\.(png|jpe?g|gif|webp|svg)', s, re.I)) and (s.count('.') > 1 or re.search(r'\d{6,}', s)): return '{文件}.' + m.group(1).lower()
    if IPV4.search(s) or HOSTISH.fullmatch(s): return '{地址}'
    if LONG.fullmatch(s) and re.search(r'\d', s): return '{令牌}'
    if len(s) > 40: return '{文本}'
    return s

ticket_kinds = defaultdict(set)
def ticket_kind(ticket):
    """Which characters a launch ticket is made of and how long it is (what a program that checks one must let through)."""
    rest = re.sub(r'[A-Za-z0-9]', '', ticket)
    other = ''.join(sorted(set(re.sub(r'[+/=_%.:?&-]', '', rest))))
    return '字母数字' + ''.join(' ' + c for c in sorted(set(re.sub(r'[^+/=_%.:?&-]', '', rest)))) + (' 和其他字符' if other else '') + f'，约 {max(1, round(len(ticket) / 50)) * 50} 字'

def url_shape(url, strict_query=False):
    try: u = urllib.parse.urlsplit(url)
    except ValueError: return '无法解析'
    qval = (lambda _k, v: kind(v, strict_query=True)) if strict_query else param_value
    if u.scheme not in ('http', 'https', 'ws', 'wss'):
        scheme_low = u.scheme.lower()
        if scheme_low.startswith(('isomp', 'sso')):
            ticket_kinds[scheme_low].add(ticket_kind(url.split('://', 1)[-1]))
            return f'{scheme_low}://‹票据›'
        # A launch address such as ssh://ticket:password@host:port: only its form.
        user = '‹票据›:‹密码›@' if u.password is not None else ('‹用户›@' if u.username else '')
        try: port = ':‹端口›' if u.port else ''
        except ValueError: port = ':‹端口›'
        rest = '/'.join('' if x == '' else '{路径}' for x in u.path.split('/')) if u.path not in ('', '/') else ''
        query = urllib.parse.parse_qsl(u.query, keep_blank_values=True)
        q = '&'.join(f'{field(k)}={qval(k, v)}' for k, v in query)
        return f'{u.scheme}://{user}' + ('‹地址›' if u.hostname else '') + port + rest + (f'?{q}' if q else '')
    path = '/'.join(segment(s) for s in u.path.split('/'))
    query = urllib.parse.parse_qsl(u.query, keep_blank_values=True)
    q = '&'.join(f'{field(k)}={qval(k, v)}' for k, v in query)
    return f'{u.scheme}://{host_name(u.netloc)}{path}' + (f'?{q}' if q else '')

def shape(data, key='', depth=0, is_response=False):
    if depth > 8: return '…'
    if isinstance(data, dict):
        envelope_code = is_response and depth == 0 and bool(ENVELOPE_SIBLINGS & set(data.keys()))
        out = {}
        for k, v in list(data.items())[:60]:
            if envelope_code and k == 'code' and isinstance(v, int) and not isinstance(v, bool) and -1000 <= v <= 40000:
                out[field(k)] = str(v)
            else:
                out[field(k)] = shape(v, k, depth + 1, is_response=False)
        if len(data) > 60: out['…'] = f'另有 {len(data) - 60} 项'
        return out
    if isinstance(data, list):
        if not data: return []
        # A page of rows and its total ([[…], 42]): the kind of both.
        if len(data) == 2 and isinstance(data[0], list) and not isinstance(data[1], (list, dict)):
            return [shape(data[0], key, depth + 1, is_response=False), '总数 ' + kind(data[1])]
        limit = 5 if str(key or '').split('.')[-1] == 'rows' else 1
        return [shape(x, key, depth + 1, is_response=False) for x in data[:limit]] + ([f'…共 {len(data)} 项'] if len(data) > limit else [])
    return text_value(key, data)

# The anti-forgery token of a page, under the names portals give it: numbered (#1, #2, …) wherever it goes.
PAGE_TOKEN = re.compile(r'^(?:c|csrf|xsrf|form|page)?_?-?token$', re.I)
def param_value(key, value):
    return text_value(key, value) + (token_number(value) if PAGE_TOKEN.match(key) and key.lower() != 'token' and len(value) >= 16 else '')

LAUNCH_SCHEME = re.compile(r'\b(?:xshell|xftp|ssh|sftp|ftp|rdp|vnc|telnet|isomp|ssodb|sso)[a-z]*://[^\s"\'<>]+', re.I)

def body_shape(text, mime, is_response=False):
    if text is None or text == '': return None
    mime = (mime or '').lower()
    if 'json' in mime or text.lstrip()[:1] in ('{', '['):
        try: return json.dumps(shape(json.loads(text), is_response=is_response), ensure_ascii=False)
        except ValueError: pass
    if 'x-www-form-urlencoded' in mime:
        return '表单 ' + ', '.join(f'{field(k)}={param_value(k, v)}' for k, v in urllib.parse.parse_qsl(text, keep_blank_values=True))
    if 'html' in mime:
        forms = re.findall(r'<form[^>]*action=["\']([^"\']*)', text, re.I)
        inputs = re.findall(r'<input[^>]*name=["\']([^"\']+)', text, re.I)
        launch = sorted({m.split(':', 1)[0].lower() for m in LAUNCH_SCHEME.findall(text)})
        return (f'HTML {len(text)} 字' + (f'；表单 {len(forms)} 个，输入项 {", ".join(sorted(set(inputs))[:30])}' if forms or inputs else '')
            + hidden_shape(text) + picture_shape(text) + (f'；含启动地址 {", ".join(launch)}' if launch else ''))
    found = sorted({m.split(':', 1)[0].lower() for m in LAUNCH_SCHEME.findall(text)})
    return f'{mime or "未知类型"} {len(text)} 字' + (f'；含启动地址 {", ".join(found)}' if found else '')

PLAIN_NAME = re.compile(r'[A-Za-z][A-Za-z_-]{0,39}')
seen_tokens = {}
def token_number(value):
    """Which of the tokens seen so far this is (#1, #2, …): says whether one stays or changes, never what it is."""
    return f'#{seen_tokens.setdefault(value, len(seen_tokens) + 1)}'

def attribute(tag, name):
    m = re.search(r'(?:^|\s)' + name + r'\s*=\s*(?:"([^"]*)"|\'([^\']*)\')', tag, re.I)
    return None if m is None else html.unescape(m.group(1) if m.group(1) is not None else m.group(2))

def hidden_shape(text):
    """The hidden inputs of a page (where a portal keeps its anti-forgery token): names and kinds."""
    out = []
    for tag in re.findall(r'<input\b([^<>]{0,2000})>', text, re.I)[:200]:
        if (attribute(tag, 'type') or '').lower() != 'hidden': continue
        name = attribute(tag, 'id') or attribute(tag, 'name') or ''
        if not PLAIN_NAME.fullmatch(name): continue
        value = attribute(tag, 'value') or ''
        out.append(f'{field(name)}={param_value(name, value)}')
    return f'；隐藏项 {", ".join(out[:30])}' if out else ''

def picture_shape(text):
    """Where the first pictures of a page come from: the path's form, or only the type of one that is in the page."""
    out, seen = [], Counter(attribute(tag, 'src') for tag in re.findall(r'<img\b([^<>]{0,4000})', text, re.I))
    for src, times in list(seen.items())[:5]:
        if not src: continue
        if src.lower().startswith('data:'): out.append(f'data:{re.match(r"data:(image/[a-z+]{1,10})?", src, re.I).group(1) or "…"}（{times} 处）'); continue
        shape_of = url_shape(urllib.parse.urljoin('https://page.invalid/', src)).replace(host_label('page.invalid'), '')
        out.append(f'{shape_of}（{times} 处）')
    return f'；图片 {", ".join(out)}' if out else ''

def host_label(netloc):
    """The label given to the made-up base of relative addresses, which is not a host of the recording."""
    label = hosts.pop(netloc, None)
    return f'https://{label}' if label else '\0'

def cookie_name(name):
    """Some portals put user or session numbers into the names of their cookies."""
    return LONG.sub(lambda m: '{编号}' if re.search(r'\d', m.group(0)) else m.group(0), re.sub(r'\d{6,}', '{数字}', name))

def response_text(content):
    if not isinstance(content, dict): return None
    text = content.get('text')
    if not isinstance(text, str): return None
    if content.get('encoding') == 'base64':
        try: text = base64.b64decode(text).decode('utf-8', 'replace')
        except Exception: return None
    return text

def scrub(text):
    text = IPV4.sub('‹地址›', text)
    text = re.sub(r'(⟦[^⟧]*⟧)|' + HOSTISH.pattern, lambda m: m.group(1) or (m.group(0) if m.group(0).lower().endswith(('.js', '.css', '.html')) or ENTRY_FILE.fullmatch(m.group(0)) else '‹主机名›'), text)
    return text.replace('⟦', '').replace('⟧', '')

def fail(msg, code=1):
    print(msg, file=sys.stderr)
    sys.exit(code)

def is_same_as_repo(path):
    try: return os.path.exists(path) and os.path.samefile(REPO_ROOT, path)
    except OSError: return False

def is_repo_case_insensitive():
    if os.name == 'nt': return True
    alt_leaf = os.path.join(os.path.dirname(REPO_ROOT), os.path.basename(REPO_ROOT).swapcase())
    return any(cand != REPO_ROOT and is_same_as_repo(cand) for cand in (REPO_ROOT.swapcase(), alt_leaf))

def has_repo_ancestor(start_path):
    cur = start_path
    while True:
        if is_same_as_repo(cur): return True
        if os.path.islink(cur):
            rcur = os.path.realpath(cur)
            while True:
                if is_same_as_repo(rcur): return True
                rparent = os.path.dirname(rcur)
                if rparent == rcur: break
                rcur = rparent
        parent = os.path.dirname(cur)
        if parent == cur: break
        cur = parent
    return False

def check_scripts_dir(scripts_dir):
    if not isinstance(scripts_dir, str) or not scripts_dir.strip():
        fail('错误：脚本输出目录不能为空。', 2)
    abs_dir = os.path.abspath(scripts_dir)
    real_dir = os.path.realpath(scripts_dir)
    pairs = [(REPO_ROOT, abs_dir), (REPO_ROOT, real_dir)]
    if is_repo_case_insensitive():
        rc = REPO_ROOT.casefold()
        pairs += [(rc, abs_dir.casefold()), (rc, real_dir.casefold())]
    for root_cmp, target_cmp in pairs:
        try:
            if os.path.commonpath([root_cmp, target_cmp]) == root_cmp:
                fail('错误：脚本输出目录必须在仓库目录之外，已拒绝创建或写入。', 2)
        except ValueError:
            pass
    if has_repo_ancestor(abs_dir) or has_repo_ancestor(real_dir):
        fail('错误：脚本输出目录必须在仓库目录之外，已拒绝创建或写入。', 2)
    return real_dir

def load_har(source):
    try:
        with open(source, 'rb') as f: raw = f.read()
    except OSError:
        fail('错误：无法读取 HAR 文件，请检查文件路径与读取权限。')
    if len(raw) == 0:
        fail(f'错误：HAR 文件为空（0 字节）。{RE_RECORD_HINT}')
    stripped_bom = raw[3:] if raw.startswith(b'\xef\xbb\xbf') else raw
    if raw.startswith(b'\x00') or stripped_bom.startswith(b'\x00'):
        kind_desc = f'全部为空字节 0x00（共 {len(raw)} 字节）' if stripped_bom.strip(b'\x00') == b'' else f'开头包含空字节 0x00（共 {len(raw)} 字节）'
        fail(f'错误：HAR 文件已损坏，{kind_desc}。{RE_RECORD_HINT}')
    try: decoded = raw.decode('utf-8-sig')
    except UnicodeDecodeError:
        fail(f'错误：HAR 文件不是有效的 UTF-8 文本编码。{RE_RECORD_HINT}')
    if not decoded.strip():
        fail(f'错误：HAR 文件内容为空白文本（共 {len(raw)} 字节）。{RE_RECORD_HINT}')
    try: har = json.loads(decoded)
    except ValueError as err:
        loc = f'（第 {err.lineno} 行第 {err.colno} 列）' if hasattr(err, 'lineno') and hasattr(err, 'colno') else ''
        fail(f'错误：HAR 文件不是有效的 JSON{loc}，无法解析。{RE_RECORD_HINT}')
    if not isinstance(har, dict) or not isinstance(har.get('log'), dict) or not isinstance(har['log'].get('entries'), list):
        fail('错误：HAR 文件结构无效（缺少 log.entries 列表），请确认文件为标准 HAR 格式。')
    for e in har['log']['entries']:
        if not isinstance(e, dict) or not isinstance(e.get('request'), dict) or not isinstance(e.get('response'), dict):
            fail('错误：HAR 文件条目结构不完整（缺少 request 或 response 对象）。')
        if not isinstance(e['request'].get('url'), str) or not isinstance(e['request'].get('method'), str):
            fail('错误：HAR 文件请求条目缺少有效的 method 或 url 字符串。')
    return har

def script_candidate(req, res):
    status = res.get('status')
    if status != 200 or isinstance(status, bool): return None
    try: u = urllib.parse.urlsplit(req.get('url', ''))
    except ValueError: return None
    path = u.path.lower()
    content = res.get('content') or {}
    if not isinstance(content, dict): return None
    mime = str(content.get('mimeType') or '').lower()
    if 'html' in mime or 'json' in mime: return None
    # Beside *.js: what a portal serves as JavaScript from a /js/ directory under other names (no suffix, .jgz, .mjs).
    # A server-side file (…/js/user.php, or any path with a server script + PATH_INFO such as …/user.php/a.js) may make
    # its answer for the session: only one at the end of a /js/ path named as a script (login.js.php, without PATH_INFO)
    # is taken, and what could be the session's in it is masked.
    served = False
    if SERVER_FILE.search(path):
        if mime.split(';', 1)[0].strip() not in JS_MIME or '/js/' not in path: return None
        if len(SERVER_FILE.findall(path)) != 1 or not SERVER_JS_FILE.search(path): return None
        served, named = True, False
    elif not path.endswith('.js'):
        if mime.split(';', 1)[0].strip() not in JS_MIME: return None
        if not (path.endswith(('.mjs', '.jgz')) or '/js/' in path): return None
        named = False
    else: named = True
    text = response_text(content)
    if not text: return None
    trimmed = text.lstrip('\ufeff \t\r\n\f\v')
    if not trimmed or trimmed[:20].lower().startswith(('<!doctype html', '<html')): return None
    if trimmed[:1] in ('{', '['):
        try:
            json.loads(trimmed)
            return None
        except ValueError:
            pass
        except RecursionError:
            return None
    if not named and only_data(trimmed): return None
    return masked_script(text) if served else text

SERVER_FILE = re.compile(r'\.(?:php|jsp|aspx|do|action)(?:/|$)', re.I)
SERVER_JS_FILE = re.compile(r'\.js\.(?:php|jsp|aspx|do|action)$', re.I)
SCRIPT_TOKEN = re.compile(r'(["\'])(?=[^"\']*\d)[A-Za-z0-9+/=_-]{24,}\1')
SCRIPT_HOST = re.compile(r'(://)(?![\'"+])[^\s\'"/<>]+')

def masked_script(text):
    """A script that a server-side file wrote: quoted tokens, addresses and the hosts of its URLs do not leave."""
    text = SCRIPT_TOKEN.sub(lambda m: f'{m.group(1)}‹令牌({len(m.group(0)) - 2})›{m.group(1)}', text)
    return IPV4.sub('‹地址›', SCRIPT_HOST.sub(r'\1‹主机名›', text))

def left_script(req, res):
    """The kind of name of a JavaScript answer that was not taken: its last suffixes only, never the name."""
    content = res.get('content')
    if res.get('status') != 200 or not isinstance(content, dict) or str(content.get('mimeType') or '').split(';', 1)[0].strip().lower() not in JS_MIME: return None
    try: last = urllib.parse.urlsplit(req['url']).path.split('/')[-1]
    except ValueError: return None
    parts = [x if re.fullmatch(r'js|mjs|jgz|gz|min|php|jsp|aspx|do|action|css|html?', x, re.I) else '*' for x in last.split('.')[1:]]
    return '.' + '.'.join(parts).lower() if parts else '无后缀'

JS_MIME = {'application/javascript', 'text/javascript', 'application/x-javascript'}
DATA_CALL = re.compile(r'(?:/\*\*/\s*)?(?:[\w$.\[\]"\']{1,120}\s*\(|(?:(?:var|let|const|window\.)\s*)?[\w$.]{1,120}\s*=)\s*')

def only_data(text):
    """An answer dressed as a script (JSONP, "var user = {…};"): somebody's data, not the portal's code."""
    m = DATA_CALL.match(text)
    if not m: return False
    rest = text[m.end():]
    try: _, end = json.JSONDecoder().raw_decode(rest)
    except ValueError: return False
    except RecursionError: return True
    return re.fullmatch(r'[\s);]*', rest[end:]) is not None

STATIC_JS_SUFFIX = re.compile(r'((?:[._-](?:min|bundle|chunk))+)$', re.I)
STEM_HOSTISH = re.compile(r'(?:[A-Za-z0-9-]{1,63}\.){1,10}[A-Za-z]{2,63}')

def safe_script_name(url):
    u = urllib.parse.urlsplit(url)
    raw = re.split(r'[/\\]', urllib.parse.unquote(u.path))[-1]
    raw = IPV4.sub('addr', raw)
    stem = re.sub(r'\.(?:js|mjs|jgz)$', '', raw, flags=re.I)
    m = STATIC_JS_SUFFIX.search(stem)
    core, suffix = (stem[:m.start()], m.group(1)) if m else (stem, '')
    if HOSTISH.search(core) or STEM_HOSTISH.search(core):
        core = STEM_HOSTISH.sub('host', HOSTISH.sub('host', core))
    stem = core + suffix
    stem = re.sub(r'[^A-Za-z0-9._-]', '_', stem)
    stem = re.sub(r'\.{2,}', '.', stem).strip('._-')
    stem = (stem[:77].rstrip('._-') if stem else '') or 'script'
    return f'{stem}.js'

def main(source, target, scripts_dir=None):
    real_dir = check_scripts_dir(scripts_dir) if scripts_dir is not None else None
    hosts.clear()
    seen_tokens.clear()
    ticket_kinds.clear()
    har = load_har(source)
    entries = sorted(har['log']['entries'], key=lambda e: e.get('startedDateTime', '') if isinstance(e.get('startedDateTime'), str) else '')
    start = entries[0].get('startedDateTime', '') if entries and isinstance(entries[0].get('startedDateTime'), str) else ''
    def at(e):
        try: return int((datetime.fromisoformat(e['startedDateTime'].replace('Z', '+00:00')) - datetime.fromisoformat(start.replace('Z', '+00:00'))).total_seconds() * 1000)
        except Exception: return 0
    out, skipped, scripts, left = [], Counter(), [], Counter()
    try:
        for e in entries:
            req, res = e['request'], e['response']
            if real_dir is not None and (script_text := script_candidate(req, res)) is not None:
                scripts.append((req['url'], safe_script_name(req['url']), script_text))
            elif real_dir is not None and (suffix := left_script(req, res)) is not None: left[suffix] += 1
            if STATIC.search(req['url']) and res.get('status') in (200, 304): skipped[host_name(urllib.parse.urlsplit(req['url']).netloc)] += 1; continue
            lines = [f'{at(e):>8} ms  {req["method"]} {url_shape(req["url"])}  →  {res.get("status")}']
            # Names only: every header the browser does not add by itself (a portal's own, such as rd1/rd2 or a token).
            notable = [h['name'] for h in (req.get('headers') or []) if not h['name'].startswith(':') and h['name'].lower() not in BROWSER and not h['name'].lower().startswith('sec-')]
            if notable: lines.append('           请求头（只列名字）：' + ', '.join(sorted(set(notable))))
            if req.get('cookies'): lines.append('           带的 Cookie：' + ', '.join(sorted({cookie_name(c['name']) for c in (req.get('cookies') or [])})))
            if (post := req.get('postData')) is not None:
                b = body_shape(post.get('text'), post.get('mimeType'), is_response=False)
                if b is None and post.get('params'): b = '表单 ' + ', '.join(f'{field(p["name"])}={text_value(p["name"], p.get("value", ""))}' for p in post['params'])
                if b: lines.append('           请求体：' + b)
            cookies = [cookie_name(c['name']) + ('（HttpOnly）' if c.get('httpOnly') else '') for c in (res.get('cookies') or [])]
            if cookies: lines.append('           设置 Cookie：' + ', '.join(cookies))
            tokens = [h['name'] for h in (res.get('headers') or []) if 'token' in h['name'].lower()]
            if tokens: lines.append('           返回头（只列名字）：' + ', '.join(sorted(set(tokens))))
            location = next((h['value'] for h in (res.get('headers') or []) if h['name'].lower() == 'location'), None)
            if location: lines.append('           跳转到：' + url_shape(urllib.parse.urljoin(req['url'], location)))
            res_content = res.get('content') or {}
            b = body_shape(response_text(res_content), res_content.get('mimeType'), is_response=True)
            if b: lines.append('           返回：' + b)
            for m in (e.get('_webSocketMessages') or [])[:40]:
                lines.append(f'           WebSocket {"→" if m.get("type") == "send" else "←"} ' + (body_shape(m.get('data'), 'application/json', is_response=False) or ''))
            out.append('\n'.join(lines))
    except (KeyError, TypeError, AttributeError):
        fail('错误：HAR 文件条目字段类型无效，无法生成摘要。')
    # Last guard: nothing that looks like an address or a long token leaves.
    text = scrub('\n'.join(out))
    summary = f'请求 {len(out)} 个（另有静态文件 {sum(skipped.values())} 个，没有列出）\n' + text + '\n'
    if ticket_kinds: summary += '启动票据的字符：' + '；'.join(f'{k} {"、".join(sorted(v))}' for k, v in sorted(ticket_kinds.items())) + '\n'
    try:
        with open(target, 'w', encoding='utf-8', errors='replace') as f: f.write(summary)
        if real_dir is not None:
            os.makedirs(real_dir, mode=0o700, exist_ok=True)
            if has_repo_ancestor(real_dir):
                fail('错误：脚本输出目录必须在仓库目录之外，已中止写入。', 2)
            manifest_lines = []
            for idx, (req_url, safe_name, script_text) in enumerate(scripts, 1):
                filename = f'{idx:03d}-{safe_name}'
                candidate_path = os.path.join(real_dir, filename)
                if os.path.islink(candidate_path) or not os.path.samefile(os.path.dirname(os.path.realpath(candidate_path)), real_dir):
                    fail('错误：检测到不安全的脚本输出路径，已中止写入。')
                with open(candidate_path, 'w', encoding='utf-8', errors='replace') as f: f.write(script_text)
                scrubbed_shape = re.sub(r'[\x00-\x1f\x7f]+', ' ', scrub(url_shape(req_url, strict_query=True)))
                manifest_lines.append(f'{filename}\t{len(script_text)} 字\t{scrubbed_shape}')
            manifest_path = os.path.join(real_dir, 'manifest.txt')
            if os.path.islink(manifest_path) or not os.path.samefile(os.path.dirname(os.path.realpath(manifest_path)), real_dir):
                fail('错误：检测到不安全的清单输出路径，已中止写入。')
            with open(manifest_path, 'w', encoding='utf-8', errors='replace') as f:
                f.write('\n'.join(manifest_lines) + ('\n' if manifest_lines else ''))
    except OSError:
        fail('错误：无法写入输出文件或脚本目录，请检查路径与写入权限。')
    print(f'已写入 {target}：{len(out)} 个请求')
    if real_dir is not None:
        print(f'已提取 {len(scripts)} 个静态脚本至 {real_dir}')
        if left: print('没有提取的脚本（按后缀）：' + '，'.join(f'{k} {n} 个' for k, n in sorted(left.items())))

class CliParser(argparse.ArgumentParser):
    def error(self, _message):
        self.print_usage(sys.stderr)
        fail('错误：命令行参数无效，用法：har-summary.py RECORDING.har SUMMARY.txt [--scripts DIR]', 2)

def parse_cli(argv=None):
    parser = CliParser(prog='har-summary.py', description='将浏览器录制的堡垒机 HAR 转为脱敏摘要，可选安全提取状态 200 的 .js 静态脚本。')
    parser.add_argument('source', metavar='RECORDING.har', help='输入的 HAR 录制文件路径')
    parser.add_argument('target', metavar='SUMMARY.txt', help='输出的脱敏摘要文件路径')
    parser.add_argument('--scripts', dest='scripts_dir', metavar='DIR', default=None, help='仓库外的静态 .js 脚本提取目录')
    return parser.parse_args(argv)

if __name__ == '__main__':
    args = parse_cli()
    main(args.source, args.target, args.scripts_dir)
