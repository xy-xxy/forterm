#!/usr/bin/env python3
"""A stand-in for a Huawei bastion portal (/index.php/…), for Studio's tests: 127.0.0.1 only, an ECDSA P-256 certificate
made at start (CN=127.0.0.1), synthetic users and machines (RFC 5737 addresses). It is as strict as the portal's own
pages are regular: the order of the fields, every value URL-encoded twice (the page's ajaxParamEncode and the form), the
ctoken as it is and last, X-Requested-With on every script call and on no page, the session cookie, a captcha that is
used up by every attempt and by every new picture, and the fields that om/sso and get_description_stat take.

Prints one JSON line {"port", "fingerprint"} and then answers commands on stdin:
  "stats", "captcha" (what the person at the screen reads on the latest picture), "expire" (the login ends), "stop".
Environment:
  HW_FAIL: "", "cas" (logs in through CAS), "ga" (an app must be bound first), "back-to-login" and "elsewhere" (where
           login_redirect leads), "no-machines" ("主机运维" is refused: redirects), "lost-answer" (lets the login in and
           hangs up), "picture-elsewhere", "picture-html", "picture-large", "no-picture", "bad-ticket",
           "slow-redirect" (login_redirect takes 1.5 s),
           or a RetCode such as "SSO_TIME_DENIED"; "refusal" (an unknown one whose text holds an address and a ticket).
  HW_DOMAIN: what get_ad_domain answers (default "").
"""
import base64, datetime, hashlib, http.server, ipaddress, json, os, re, secrets, shutil, ssl, struct, sys, tempfile, threading, time, urllib.parse, zlib
from cryptography import x509
from cryptography.hazmat.primitives import hashes, serialization
from cryptography.hazmat.primitives.asymmetric import ec
from cryptography.x509.oid import NameOID

USER, PASSWORD = 'synthetic-user', 'synthetic+P/ss=50% &1'
TARGET_PASSWORD = 'syn+th&tic=50% 目标'
KEY_ALPHABET = 'ABCDEFGHJKMNPQRSTWXYZabcdefhijkmnprstwxyz2345678'
COOKIE = 'SYNTHSESSION'
FAIL, DOMAIN = os.getenv('HW_FAIL', ''), os.getenv('HW_DOMAIN', '')
PROTOCOLS = {'0': 'SYSDEF', '1': 'TELNET', '2': 'SSH', '3': 'FTP', '4': 'SFTP', '5': 'RDP', '6': 'VNC', '10': 'Oracle'}
PORTS = {'0': '', '1': '23', '2': '22', '3': '21', '4': '22', '5': '3389', '6': '5900', '10': '1521'}

lock = threading.RLock()
stats = {'calls': [], 'bad': [], 'logins': 0, 'refused': 0, 'wrongCaptchas': 0, 'pictures': 0, 'refreshes': 0, 'logouts': 0,
         'searches': [], 'lists': [], 'notes': 0, 'domains': 0, 'opened': []}
session = {'cookie': None, 'token': secrets.token_hex(20), 'captcha': None, 'file': None, 'in': False, 'expired': False}
next_id = [5000]


def account(name, protid, authmode, kind='private', port=None):
    next_id[0] += 1
    return {'id': str(next_id[0]), 'acctname': name, 'account_type': kind, 'prot': PROTOCOLS[protid], 'protid': protid,
            'portno': PORTS[protid] if port is None else port, 'authmode': authmode, 'loginattr': '0',
            'servicename': 'synthsid' if protid == '10' else '', 'role': 'normal' if protid == '10' else ''}


def machines():
    auto, typed = '10', '20'
    special = [
        ('synthetic-linux-01', 'Linux', [account('root', '2', auto), account('root', '4', auto), account('ops', '2', auto)]),
        ('synthetic-linux-02', 'Linux', [account('root', '2', typed), account('root', '4', typed), account('[EMPTY]', '0', typed)]),
        ('synthetic-win-03', 'Windows 2019', [account('administrator', '5', auto), account('[EMPTY]', '5', typed)]),
        ('synthetic-note-04', 'Linux', [account('root', '2', auto), account('root', '4', typed)]),
        ('synthetic-db-05', 'Linux', [account('sys', '10', auto), account('legacy', '1', auto)]),
        ('synthetic-none-06', 'Linux', []),
        ('synthetic-self-07', 'Linux', [account('[SELF]', '2', typed)]),
        ('synthetic-vnc-08', 'Linux', [account('', '6', typed)]),
        ('synthetic-shared-09', 'Linux', [account('root', '2', auto), account('root', '2', auto, 'shared'), account('root', '2', auto, port='2222')]),
        ('synthetic-any-10', 'Windows 11', [account('svc', '0', auto), account('', '0', auto)]),
        ('synthetic-mixed-11', 'Linux', [account('root', '2', typed), account('[EMPTY]', '5', typed)]),
        ('synthetic-self-note-12', 'Linux', [account('[SELF]', '2', auto)]),
        ('synthetic-multiport-13', 'Linux', [account('root', '2', auto), account('root', '4', auto), account('root', '2', auto, port='2222'), account('root', '4', auto, port='2222')]),
        ('synthetic-dupid-14', 'Linux', [account('root', '2', auto), account('root', '2', auto), account('root', '2', auto, port='2222'), account('root', '2', auto, port='2222')]),
    ]
    rows = []
    for n in range(1, 24):
        name, minor, accounts = special[n - 1] if n <= len(special) else (f'synthetic-linux-{n:02d}', 'Linux', [account('root', '2', auto)])
        ip, astid = f'198.51.100.{n}', str(700 + n)
        for a in accounts:
            a.update({'astid': astid, 'deptid': '1', 'ip': ip, 'astname': name})
        rows.append({'id': astid, 'astname': name, 'ip': ip, 'minor': minor, 'asset_group': '合成主机组', 'encoding': 'UTF-8', 'vpcid': '0',
                     'vpcname': '', 'deptid': '1', 'connect_status': '1', 'accounts': accounts})
    return rows


MACHINES = machines()


def js_encode(text):
    return urllib.parse.quote(text, safe="!'()*-._~")


def rc4(key, data):
    s, j, out = list(range(256)), 0, bytearray()
    for i in range(256):
        j = (j + s[i] + key[i % len(key)]) & 255
        s[i], s[j] = s[j], s[i]
    i = j = 0
    for byte in data:
        i = (i + 1) & 255
        j = (j + s[i]) & 255
        s[i], s[j] = s[j], s[i]
        out.append(byte ^ s[(s[i] + s[j]) & 255])
    return bytes(out)


def picture():
    """A grey PNG of noise: what it says is only known through the "captcha" command, as only a person would read it."""
    width, height = 120, 40
    rows = b''.join(b'\0' + bytes(200 + b % 56 for b in secrets.token_bytes(width)) for _ in range(height))
    def chunk(kind, data):
        return struct.pack('>I', len(data)) + kind + data + struct.pack('>I', zlib.crc32(kind + data))
    return b'\x89PNG\r\n\x1a\n' + chunk(b'IHDR', struct.pack('>IIBBBBB', width, height, 8, 0, 0, 0, 0)) + chunk(b'IDAT', zlib.compress(rows)) + chunk(b'IEND', b'')


def new_captcha():
    session['captcha'] = ''.join(secrets.choice('abcdefghkmnpqrstuvwxy2345678') for _ in range(4))
    session['file'] = secrets.token_hex(8) + '.jpg'


def certificate():
    key = ec.generate_private_key(ec.SECP256R1())
    name = x509.Name([x509.NameAttribute(NameOID.COMMON_NAME, '127.0.0.1')])
    now = datetime.datetime.now(datetime.timezone.utc)
    cert = (x509.CertificateBuilder().subject_name(name).issuer_name(name).public_key(key.public_key())
            .serial_number(x509.random_serial_number()).not_valid_before(now - datetime.timedelta(days=1)).not_valid_after(now + datetime.timedelta(days=30))
            .add_extension(x509.SubjectAlternativeName([x509.IPAddress(ipaddress.ip_address('127.0.0.1'))]), False).sign(key, hashes.SHA256()))
    folder = tempfile.mkdtemp(prefix='huawei-fixture-')
    with open(os.path.join(folder, 'cert.pem'), 'wb') as f:
        f.write(cert.public_bytes(serialization.Encoding.PEM))
    with open(os.path.join(folder, 'key.pem'), 'wb') as f:
        f.write(key.private_bytes(serialization.Encoding.PEM, serialization.PrivateFormat.PKCS8, serialization.NoEncryption()))
    return folder, hashlib.sha256(cert.public_bytes(serialization.Encoding.DER)).hexdigest()


LIST_FIELDS = ['asset_search', 'asset_search_type', 'ruleid', 'vpcid', 'osid', 'encoding', 'astgroup_id', 'offset', 'limit', 'count']
NOTE_FIELDS = ['dip', 'authmode', 'astid', 'protid', 'acctid', 'protocol', 'dport', 'acctname', 'pwd', 'description', 'description_stat',
               'ruleid', 'request_id', 'servicename', 'role', 'loginattr', 'batch']
TYPED_FIELDS = ['dip', 'authmode', 'astid', 'protid', 'protocol', 'acctid', 'acctname', 'pwd', 'description', 'ruleid', 'servicename', 'role', 'loginattr', 'url_host']


class Portal(http.server.BaseHTTPRequestHandler):
    protocol_version = 'HTTP/1.1'

    def log_message(self, *args):
        pass

    def bad(self, what):
        with lock:
            stats['bad'].append(f'{self.command} {urllib.parse.urlsplit(self.path).path}: {what}')

    def send_raw(self, status, body, kind='text/html; charset=UTF-8', headers=()):
        data = body.encode('utf-8') if isinstance(body, str) else body
        self.send_response(status)
        self.send_header('Content-Type', kind)
        self.send_header('Content-Length', str(len(data)))
        for k, v in headers:
            self.send_header(k, v)
        self.end_headers()
        self.wfile.write(data)

    def reply(self, value):
        # The portal says text/html for its JSON.
        self.send_raw(200, json.dumps(value, ensure_ascii=False))

    def to(self, where, headers=()):
        self.send_raw(302, '', headers=[('Location', where), *headers])

    def cookie(self):
        found = dict(p.strip().split('=', 1) for p in self.headers.get('Cookie', '').split(';') if '=' in p)
        return found.get(COOKIE)

    def known(self):
        return session['cookie'] is not None and self.cookie() == session['cookie'] and not session['expired']

    def origin(self):
        return f'https://127.0.0.1:{self.server.server_address[1]}'

    def fields(self, raw, expected):
        """The values of a form or a query: in the page's order, each encoded twice, the ctoken last and encoded once."""
        pairs = [p.split('=', 1) for p in raw.split('&')] if raw else []
        if any(len(p) != 2 for p in pairs):
            self.bad('not a form')
            return None
        names, values = [p[0] for p in pairs], {}
        if names != [*expected, 'ctoken']:
            self.bad('fields ' + ','.join(names))
            return None
        for name, value in pairs:
            inner = urllib.parse.unquote_plus(value)
            if js_encode(inner).replace('%20', '+') != value:
                self.bad(f'{name} is not encoded as a form')
            if name == 'ctoken':
                values[name] = inner
                continue
            values[name] = urllib.parse.unquote(inner)
            if js_encode(values[name]) != inner:
                self.bad(f'{name} is not encoded twice')
        if values['ctoken'] != session['token']:
            self.bad('ctoken')
            return None
        return values

    def page(self, body, headers=()):
        self.send_raw(200, f'<!DOCTYPE html><html><head><title>合成门户</title></head><body><input type="hidden" id="ctoken" value="{session["token"]}">\n{body}</body></html>', headers=headers)

    def login_page(self):
        session.update({'cookie': secrets.token_hex(16), 'in': False, 'expired': False})
        new_captcha()
        source = {'picture-elsewhere': 'https://203.0.113.9/captcha/x.jpg'}.get(FAIL, '/captcha/' + session['file'])
        image = '' if FAIL == 'no-picture' else f'<div class="capimg"><img src="{source}" alt="" title="看不清？换一张"></div>'
        self.page('<input type="hidden" id="captcha-status" value="1"/><img src="/images/logo.png">' + image * 3,
                  headers=[('Set-Cookie', f'{COOKIE}={session["cookie"]}; path=/; secure; HttpOnly')])

    def handle_call(self):
        split = urllib.parse.urlsplit(self.path)
        path, query = split.path, split.query
        length = int(self.headers.get('Content-Length', '0'))
        body = self.rfile.read(length).decode('ascii', 'replace') if length else ''
        if FAIL == 'slow-redirect' and path == '/index.php/login/login_redirect':
            time.sleep(1.5)
        with lock:
            stats['calls'].append(f'{self.command} {path}')
            script = self.headers.get('X-Requested-With') == 'XMLHttpRequest'
            if path.startswith('/captcha/'):
                return self.handle_picture(path)
            pages = {'/index.php/login', '/index.php/login/login_redirect', '/index.php/dashboard', '/index.php/om', '/index.php/login/logout'}
            if script == (path in pages):
                self.bad('X-Requested-With')
            if path != '/index.php/login' and path != '/index.php/login/login_redirect' and not self.headers.get('Referer', '').startswith(self.origin() + '/index.php/'):
                self.bad('Referer')
            if self.command == 'POST' and self.headers.get('Origin') != self.origin():
                self.bad('Origin')
            if body and not self.headers.get('Content-Type', '').startswith('application/x-www-form-urlencoded'):
                self.bad('Content-Type')
            if path == '/index.php/login' and self.command == 'GET':
                return self.login_page()
            if path == '/index.php/login/logout':
                if self.known() and session['in']:
                    stats['logouts'] += 1
                session.update({'in': False, 'cookie': None, 'token': secrets.token_hex(20)})
                return self.to('/index.php/login', [('Set-Cookie', f'{COOKIE}=deleted; expires=Thu, 01-Jan-1970 00:00:01 GMT; path=/')])
            handler = {
                ('GET', '/index.php/login/cas_conf'): self.handle_cas,
                ('POST', '/index.php/login/get_captcha'): self.handle_refresh,
                ('POST', '/index.php/login/auth3'): self.handle_login,
            }.get((self.command, path))
            if handler:
                if not self.known():
                    return self.reply({'errcode': '-2', 'errmsg': '会话已过期'})
                return handler(query, body)
            if not (self.known() and session['in']):
                return self.reply({'errcode': '-2', 'errmsg': '会话已过期'}) if script else self.to('/index.php/login')
            handler = {
                ('GET', '/index.php/login/login_redirect'): self.handle_redirect,
                ('GET', '/index.php/dashboard'): lambda q, b: self.page('<div>首页</div>'),
                ('GET', '/index.php/om'): self.handle_machines_page,
                ('GET', '/index.php/om/get_authed_assets'): self.handle_list,
                ('POST', '/index.php/om/get_description_stat'): self.handle_note,
                ('POST', '/index.php/om/get_ad_domain'): self.handle_domain,
                ('POST', '/index.php/om/sso'): self.handle_open,
            }.get((self.command, path))
            if handler:
                return handler(query, body)
            self.bad('unknown')
            self.send_raw(404, '')

    do_GET = do_POST = handle_call

    # ---------- before the login ----------

    def stamped(self, query):
        """jQuery's "_=<ms>" at the end of a GET."""
        match = re.fullmatch(r'(.*)&_=\d{13}', query)
        if not match:
            self.bad('no time stamp')
        return match.group(1) if match else query

    def handle_picture(self, path):
        if not self.known():
            return self.send_raw(403, '')
        if path != '/captcha/' + session['file']:
            self.bad('an old picture')
            return self.send_raw(404, '')
        stats['pictures'] += 1
        if FAIL == 'picture-html':
            return self.send_raw(200, '<html>not a picture</html>')
        if FAIL == 'picture-large':
            return self.send_raw(200, picture() + bytes(300 * 1024), 'image/jpeg')
        self.send_raw(200, picture(), 'image/jpeg')

    def handle_cas(self, query, body):
        values = self.fields(self.stamped(query), ['client_platform'])
        if values and values['client_platform'] != 'web':
            self.bad('client_platform')
        self.reply({'status': '1', 'default_login': '1', 'err_msg': ''} if FAIL == 'cas' else {'err_msg': 'false'})

    def handle_refresh(self, query, body):
        if not re.fullmatch(r'0\.\d{1,20}', query) or body:
            self.bad('get_captcha takes nothing but a random number')
        new_captcha()
        stats['refreshes'] += 1
        self.send_raw(200, '' if FAIL == 'no-picture' else f'<img src="/captcha/{session["file"]}" width="100" height="30" title="看不清？换一张">')

    def handle_login(self, query, body):
        values = self.fields(body, ['username', 'pwd', 'captcha', 'method', 'thirdinfo'])
        if values is None or values['method'] != 'pwd' or values['thirdinfo'] != 'undefined':
            self.bad('auth3')
            return self.reply({'errcode': '-3', 'errmsg': '参数错误'})
        match = re.fullmatch(r'\$1\.([A-Za-z0-9]{16})([A-Za-z0-9+/]+={0,2})', values['pwd'])
        if not match or set(match.group(1)) - set(KEY_ALPHABET):
            self.bad('pwd')
            return self.reply({'errcode': '-3', 'errmsg': '参数错误'})
        password = rc4(match.group(1).encode('ascii'), base64.b64decode(match.group(2))).decode('latin-1')
        # An attempt uses the captcha up, right or wrong.
        right, session['captcha'] = session['captcha'], None
        if right is None or values['captcha'].lower() != right:
            stats['wrongCaptchas'] += 1
            return self.reply({'errcode': '-1', 'errmsg': '验证码错误', 'error': '', 'type': '1', 'ret': ''})
        if FAIL == 'ga':
            return self.reply({'errcode': 'ga-2', 'errmsg': '', 'error': '', 'type': '2', 'ret': ['SYNTHETICSECRET', 'otpauth://totp/synthetic']})
        if values['username'] != USER or password != PASSWORD:
            stats['refused'] += 1
            return self.reply({'errcode': '-1', 'errmsg': '用户名或密码错误', 'error': '', 'type': '2', 'ret': ''})
        session['in'] = True
        stats['logins'] += 1
        if FAIL == 'lost-answer':
            self.close_connection = True
            self.connection.close()
            return None
        self.reply({'errcode': '0', 'errmsg': '', 'error': '', 'type': 0, 'ret': ''})

    # ---------- logged in ----------

    def handle_redirect(self, query, body):
        self.to({
            'back-to-login': '/index.php/login',
            'elsewhere': 'https://203.0.113.9/index.php/dashboard',
            'bad-location': '//127.0.0.1:99999/index.php/dashboard',
        }.get(FAIL, '/index.php/dashboard'))

    def handle_machines_page(self, query, body):
        if FAIL == 'no-machines':
            return self.to('/index.php/user/password')
        self.page(f'<span class="user" id="cur-user"> {USER} </span>')

    def handle_list(self, query, body):
        values = self.fields(self.stamped(query), LIST_FIELDS)
        if values is None:
            return self.reply({'errcode': '-3', 'errmsg': '参数错误'})
        search, offset, limit = values['asset_search'], int(values['offset']), int(values['limit'])
        found = [m for m in MACHINES if search.lower() in (m['astname'] + ' ' + m['ip']).lower()]
        if any(values[f] for f in ('ruleid', 'vpcid', 'osid', 'encoding', 'astgroup_id')) or (search and values['asset_search_type'] != '1'):
            self.bad('filters')
        if values['count'] != (str(len(found)) if offset else ''):
            self.bad('count ' + values['count'])
        stats['lists'].append({'search': search, 'offset': offset, 'limit': limit, 'count': values['count']})
        if search:
            stats['searches'].append(search)
        self.reply([found[offset:offset + limit], len(found)])

    def machine(self, values):
        """The account that is meant, as the list gave it: (machine, account); account None where the machine has none."""
        machine = next((m for m in MACHINES if m['id'] == values['astid']), None)
        if not machine or machine['ip'] != values['dip']:
            self.bad('machine')
            return None
        if not machine['accounts']:
            if (values['authmode'], values['acctid']) != ('20', ''):
                self.bad('machine without accounts')
            return machine, None
        found = next((a for a in machine['accounts'] if a['id'] == values['acctid']), None)
        if not found or any(values[k] != found[k] for k in ('authmode', 'servicename', 'role', 'loginattr')):
            self.bad('account')
            return None
        return machine, found

    def check_whole(self, body, extra):
        values = self.fields(body, [*NOTE_FIELDS, *(['account_type'] if '&account_type=' in body else []), *extra])
        if values is None:
            return None
        meant = self.machine(values)
        if not meant:
            return None
        account = meant[1]
        if (account is None) == ('account_type' in values) or account and (values['account_type'] != account['account_type'] or values['protid'] != account['protid'] or values['protocol'] != account['prot']):
            self.bad('account fields')
        if account and values['acctname'] != ('' if account['acctname'] == '[EMPTY]' else account['acctname']) or values['batch'] != '0' or any(values[f] for f in ('dport', 'pwd', 'description', 'ruleid', 'request_id')):
            self.bad('fixed fields')
        return values, *meant

    def handle_note(self, query, body):
        checked = self.check_whole(body, [])
        if not checked:
            return self.reply({'errcode': '-3', 'errmsg': '参数错误'})
        values, machine, _ = checked
        if values['description_stat']:
            self.bad('description_stat')
        stats['notes'] += 1
        session['asked'] = (values['astid'], values['acctid'])
        self.send_raw(200, '1' if '-note-' in machine['astname'] else '0')

    def handle_domain(self, query, body):
        if body or query:
            self.bad('get_ad_domain takes nothing')
        stats['domains'] += 1
        self.send_raw(200, DOMAIN)

    def handle_open(self, query, body):
        names = [p.split('=', 1)[0] for p in body.split('&')]
        automatic = 'description_stat' in names
        if automatic:
            checked = self.check_whole(body, ['url_host'])
            if not checked:
                return self.reply({'errcode': '-3', 'errmsg': '参数错误'})
            values, machine, account = checked
            if account is None or account['authmode'] != '10' or account['protid'] == '0' or values['description_stat'] != '0':
                self.bad('automatic')
        else:
            values = self.fields(body, TYPED_FIELDS)
            meant = values and self.machine(values)
            if not meant:
                return self.reply({'errcode': '-3', 'errmsg': '参数错误'})
            machine, account = meant
            if account and account['protid'] != '0' and (values['protid'], values['protocol']) != (account['protid'], account['prot']):
                self.bad('protocol')
            if PROTOCOLS.get(values['protid']) != values['protocol'] or values['protid'] == '0':
                self.bad('protocol name')
            fixed = account and account['acctname'] not in ('', '[EMPTY]', '[SELF]')
            if fixed and values['acctname'] != account['acctname']:
                self.bad('acctname')
            own = account and account['acctname'] == '[SELF]'
            if own and values['acctname'] != (DOMAIN + '\\' if DOMAIN else '') + USER:
                self.bad('own name')
            if bool(values['description']) != ('-note-' in machine['astname']):
                self.bad('description')
            if (own or account and account['authmode'] == '10') and values['pwd']:
                self.bad('a password nobody asked for')
            if not own and not (account and account['authmode'] == '10') and values['pwd'] != TARGET_PASSWORD:
                return self.reply({'RetCode': 'SSO_PASSWORD_WRONG', 'RetMsg': '目标主机密码不正确', 'RetError': '', 'url': ''})
        if values['url_host'] != '127.0.0.1':
            self.bad('url_host')
        if session.pop('asked', None) != (values['astid'], values['acctid']):
            self.bad('get_description_stat was not asked first')
        if FAIL == 'refusal':
            return self.reply({'RetCode': 'SSO_OTHER', 'RetMsg': '节点 203.0.113.7 拒绝 sso://U1lOVEhFVElDU1lOVEhFVElDU1lOVEhFVElD 请联系管理员', 'RetError': '', 'url': ''})
        if FAIL.startswith('SSO_'):
            return self.reply({'RetCode': FAIL, 'RetError': '', 'url': ''})
        stats['opened'].append({'machine': machine['astname'], 'automatic': automatic, 'protocol': values['protocol'], 'account': values['acctname'],
                                'accountId': values['acctid'], 'note': values['description']})
        what = json.dumps({'NODE_COMMON': {'protocol': values['protocol'], 'dip': values['dip'], 'user': values['acctname'], 'once': secrets.token_hex(90)}})
        ticket = 'sso://' + base64.b64encode(what.encode('utf-8')).decode('ascii').rstrip('=')
        self.reply({'RetCode': '0', 'RetError': '', 'url': 'sso://calc.exe" & echo' if FAIL == 'bad-ticket' else ticket})


class Server(http.server.ThreadingHTTPServer):
    daemon_threads = True


def main():
    folder, fingerprint = certificate()
    try:
        server = Server(('127.0.0.1', 0), Portal)
        context = ssl.SSLContext(ssl.PROTOCOL_TLS_SERVER)
        context.load_cert_chain(os.path.join(folder, 'cert.pem'), os.path.join(folder, 'key.pem'))
        server.socket = context.wrap_socket(server.socket, server_side=True)
        threading.Thread(target=server.serve_forever, daemon=True).start()
        print(json.dumps({'port': server.server_address[1], 'fingerprint': fingerprint}), flush=True)
        for line in sys.stdin:
            command = line.strip()
            with lock:
                if command == 'stats':
                    print(json.dumps(stats, ensure_ascii=False), flush=True)
                elif command == 'captcha':
                    print(json.dumps({'text': session['captcha'] or ''}), flush=True)
                elif command == 'expire':
                    session['expired'] = True
                    print(json.dumps({'ok': True}), flush=True)
                elif command == 'stop':
                    break
        server.shutdown()
        server.server_close()
    finally:
        shutil.rmtree(folder, ignore_errors=True)


if __name__ == '__main__':
    main()
