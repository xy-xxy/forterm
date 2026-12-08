#!/usr/bin/env python3
"""A stand-in for a Sangfor-style "fort" bastion portal, for Studio's tests: 127.0.0.1 only, a certificate made at start,
synthetic users and resources. It answers the calls the real portal's pages make (recorded 2026-11-27, see
docs/STUDIO-ALPHA13-DELIVERY.md) and checks them as strictly as it can: the rd1/rd2 signature of every call, the SM3 of
the password, the app code, the cookies of the session, the access token after login and the rotating action token.

Prints one JSON line {"port", "fingerprint"} and then answers commands on stdin: "stats", "stop".
Environment: FORT_SSH_PORT (what get_sshd_port answers), FORT_SID (the sid it hands out), FORT_FAIL (a failure to show:
"password", "tenant", "change-password", "no-sso", "session-warn" (isWarn "msg"), "admin-ip" (fortAdminIp in the
login answer), "no-pass" (is_no_pass true for the preset accounts, whose password then has to be sent)); FORT_METHODS (the login
methods the tenant offers, "2,34" when not set: 2 user name and password, 34 with the phone app's code; "" offers none, which
the page takes as 2 alone). Every get_code is recorded in "codes", every do_login's method in "loginMethods".
As the recorded portal does, the session cookie changes with the login; calls with the old one are sent to the login page.

FORT_TENANTLESS=1 is the other version of the portal (recorded 2026-11-30), whose login page has no tenant: rd1/rd2 and the
access token go in headers (and nothing at all with login/abc, whose haref is encode64), login/getUserCode tells how the
user logs in (FORT_AUTH_CODE, "2-" when not set: user name and SM3 of the password; FORT_MODE2 its mode2Code), do_login
takes exactly loginRandom, username, pwd, flag=2, codeInclude= right after a login/abc, a refused login is followed by
setSeesionPwd, isWarn gets the login's own fields, FORT_CODE_INCLUDE puts a second step into the answer and
FORT_CODE_INCLUDE1=2 the page's password checks (FORT_POLICY: JSON of fortPasswordStrategy; the list of passwords that are
too simple is served as trust/js/common/mapUtil.js, FORT_NO_WEAK_LIST=1 leaves it out), equipment/get_super_ip answers
FORT_VIP ("127.0.0.1"), get_sso_cmd/get_sso_ftp take the fields in the page's order with the account encoded and vip, and
set_double_approval_sid comes without an action token. More FORT_FAIL values there: "cluster" (a cluster that sends the
page elsewhere), "svs" (SVSInit fail), "no-usercode" (login/getUserCode is not there), "weak" (the synthetic password is in
the list of passwords that are too simple), "empty-error" (a session handed out with an empty errorMessage), "cluster-error"
(cluster_start_and_mode fails), "usercode-redirect" (getUserCode sends to the login page), "no-error-list" (a login answer
without errorList), "code-object" (codeInclude is an object), "array-answer" (list_sso answers []). Every asset has a third account "corp/admin" there, and
fortAccounts is "id|:|name|;|id|:|name" as that version sends it. In both versions a session for an account that is not one
of the resource's is answered without fortSsoVoQuery (the page then says "协议代理异常"), recorded in "strangers".

FORT_WINDOWS=1 adds three Windows machines at the top of the list (type 1000000000024, protocols RDP and FTP, client "rdp", as recorded 2026-12-01)
with the accounts Administrator, $user, corp/admin, $aduser, $user(local) and $anonymous (the first two only with a tenant). The tenantless version then answers their
remote desktop as its page asks for it: sso/get_rdp_version (FORT_RDP_VERSION, "1"), rdp_port in get_sshd_port
(FORT_RDP_PORT, "12025"; "none" leaves it out), resource/select_resource (fortRdpCode FORT_RDP_CODE, 3; "null" or "missing"),
resource/get_saved_rdp, and sso/get_sso_graphic, which checks the calls since the machine's clients were asked in the page's
order and the fields of getSsoVncData (after a question: $user, $user(local), or is_no_pass true) or of getSsoGraphicData
(without one; its codes are those of the machine's own fortRdpCode). FORT_NO_PASS_VALUE is the JSON of is_no_pass's
isNoPass (true when FAIL is "no-pass", else false; the page asks the password where 1 == it), FORT_LOGIN_METHOD its
userLoginMethod ("0"; $aduser goes on without a question only after an AD login: "8-…", "128-8…", "128-x-8"). Recorded in
"rdpVersions", "rdpCodes" and "desktops". More FORT_FAIL values: "no-rdp" (the machine offers
no RDP), "rdp-protocol" (the session's protocol is SSH), "rdp-target" (its address has a space), "saved-rdp"
(get_saved_rdp does not succeed).

FORT_VNC=1 (tenantless) gives the Linux machines the clients and protocols recorded 2026-12-02 (Xshell, vnc, Xftp; SSH2,
TELNET, FTP, SFTP, VNC) and the accounts $user(local) and $anonymous too; without it they offer no VNC. sso/get_sso_graphic from the "vnc" client (1000000000023) then checks
the page's getSsoVncData: the calls since get_rdp_version right before the machine's clients (no is_no_pass), the fields in
order, account and password only for $user and $user(local) and each URL-encoded twice (an empty account allowed, as the
page's question allows it), "undefined" for both otherwise. Recorded in "vncs". FORT_FAIL "vnc-client" (VNC offered, its
client not), "no-clients" (an empty list of clients), "vnc-protocol" (the session is RDP), "vnc-target" (its address has a
space). The remote desktop's getSsoVncData is checked for the double encoding too.
"""
import base64, datetime, hashlib, hmac, http.server, json, os, secrets, ssl, struct, sys, tempfile, threading, time, urllib.parse
from cryptography import x509
from cryptography.hazmat.primitives import hashes, serialization
from cryptography.hazmat.primitives.asymmetric import ec
from cryptography.x509.oid import NameOID

TENANT, USER, PASSWORD = 'synthetic-tenant', 'synthetic-user', 'synthetic-password'
SEED = base64.b32decode('JBSWY3DPEHPK3PXP')  # the authenticator seed of the synthetic user
TARGET_USER, TARGET_PASSWORD = 'root', 'synthetic-target'
FAIL = os.getenv('FORT_FAIL', '')
SID = os.getenv('FORT_SID', '0f8fad5b-d9cb-469f-a165-70867728950e')
OFFERED = [m for m in os.getenv('FORT_METHODS', '2,34').split(',') if m]
TENANTLESS = os.getenv('FORT_TENANTLESS') == '1'
COOKIE_NO_PATH = os.getenv('FORT_COOKIE_NO_PATH') == '1'
ABC_EMPTY = os.getenv('FORT_ABC_EMPTY') == '1'
AUTH_CODE = os.getenv('FORT_AUTH_CODE', '2-')
VIP = os.getenv('FORT_VIP', '127.0.0.1')
CLEAN_VIP = VIP.lstrip('\ufeff').strip()
POLICY = json.loads(os.getenv('FORT_POLICY') or '{"fortPasswordLengthMin": 8, "fortPasswordLengthMax": 32, "fortDigitalLength": "1", "fortLowercaseLetterLength": "1", "fortCapitalLetterLength": "0", "fortSpecialCharactersLength": "1", "fortConsecutiveNum": "3"}')
# The page's list of passwords that are too simple, as mapUtil.js has it (FORT_FAIL=weak puts the synthetic password in).
WEAK_LIST = ('function Map(){}function getPassword(u){var t=u.replace(/;:;/g,"aaaaa").replace(/;ooo;/g,"abcde").replace(/@/g,";:;").replace(/.com/g,";ooo;"),u=new Map;return '
             + ('u.put("synthetic-password",""),' if FAIL == 'weak' else '') + 'u.put("Weak;:;2024",""),u.put("mail;ooo;",""),u.put("q\\u0041z",""),u.get(t)}\nfunction other(){u.put("outside","")}')

NAMES = {'2': '2-用户名+密码(默认方式)', '34': '34-用户名+密码+手机APP动态口令', '8': '8-LDAP'}
lock = threading.Lock()
stats = {'codes': [], 'loginMethods': [], 'calls': [], 'unsigned': [], 'badSignature': [], 'badToken': [], 'logins': 0, 'logouts': 0, 'registered': [], 'targets': [], 'userAgents': [], 'origins': [], 'referers': [], 'noPass': [], 'userCodes': [], 'credentials': [], 'strangers': [],
         'rdpVersions': 0, 'rdpCodes': [], 'desktops': [], 'vncs': []}
session = {'cookie': None, 'initial_cookie': None, 'logged': False, 'access': None, 'action': None, 'form': None}
ASSETS = [
    {'fortResourceId': 'res%021d' % i, 'fortResourceName': f'synthetic-{i:02d}', 'fortResourceIp': f'192.0.2.{i}', 'fortResourceIps': '',
     'fortResourceTypeName': 'Linux', 'fortResourceTypeId': '1000000000076', 'fortAccounts': f'acc{i:021d}:root|usr{i:021d}:$user',
     'fortProtocolClient': None, 'fortOperationsProtocol': None, 'fortResourceState': '1', 'fortTargetCode': '22'}
    for i in range(1, 24)]
if TENANTLESS:
    # This version's page splits the accounts at "|;|" and each at "|:|" (sso-list.js createContentSelect).
    for i, a in enumerate(ASSETS, 1): a['fortAccounts'] = f'acc{i:021d}|:|root|;|usr{i:021d}|:|$user|;|dom{i:021d}|:|corp/admin'
    PRESET = {'acc': 'root', 'dom': 'corp\\admin'}
WINDOWS = '1000000000024'
WINDOWS_TYPES = {
    '1000000000005', WINDOWS, '1000000000025', '1000000000026', '1000000000027',
    '1000000000028', '1000000000048', '1000000000049', '1000000000050', '1000000000075',
}
TYPED = ('$user', '$user(local)', '$anonymous')
VNC = os.getenv('FORT_VNC') == '1' and TENANTLESS
VNC_TYPED = ('$user', '$user(local)')
if VNC:
    # Every way the page's VNC branch takes an account: $user(local) asks too, $anonymous does not.
    for i, a in enumerate(ASSETS, 1): a['fortAccounts'] += f'|;|loc{i:021d}|:|$user(local)|;|ano{i:021d}|:|$anonymous'
if os.getenv('FORT_MIXED_OS') == '1' and TENANTLESS:
    ASSETS[:0] = [
        {'fortResourceId': 'kyl000000000000000000097', 'fortResourceName': 'synthetic-kylin-01', 'fortResourceIp': '192.0.2.97', 'fortResourceIps': '',
         'fortResourceTypeName': '银河麒麟', 'fortResourceTypeId': '1000000000076', 'fortResourceTypeCode': 'gch',
         'fortAccounts': 'acc970000000000000000097|:|root|;|usr970000000000000000097|:|$user|;|dom970000000000000000097|:|corp/admin',
         'fortProtocolClient': None, 'fortOperationsProtocol': None, 'fortResourceState': '1', 'fortTargetCode': '22'},
        {'fortResourceId': 'w160000000000000000098', 'fortResourceName': 'synthetic-win2016-01', 'fortResourceIp': '192.0.2.98', 'fortResourceIps': '',
         'fortResourceTypeName': 'Windows Server 2016', 'fortResourceTypeId': '1000000000028', 'fortResourceTypeCode': 'Windows',
         'fortAccounts': 'acc980000000000000000098|:|Administrator|;|dom980000000000000000098|:|corp/admin',
         'fortProtocolClient': None, 'fortOperationsProtocol': None, 'fortResourceState': '1', 'fortTargetCode': '3389'},
        {'fortResourceId': 'pre000000000000000000099', 'fortResourceName': 'acc_only', 'fortResourceIp': '192.0.2.99', 'fortResourceIps': '',
         'fortResourceTypeName': 'CentOS', 'fortResourceTypeId': '1000000000045', 'fortResourceTypeCode': 'Unix',
         'fortAccounts': 'acc990000000000000000099|:|root|;|dom990000000000000000099|:|corp/admin',
         'fortProtocolClient': None, 'fortOperationsProtocol': None, 'fortResourceState': '1', 'fortTargetCode': '22'},
    ]
if os.getenv('FORT_WINDOWS') == '1':
    for i in range(31, 34):
        names = [('acc', 'Administrator'), ('usr', '$user'), ('dom', 'corp/admin'), ('ads', '$aduser'), ('loc', '$user(local)'), ('ano', '$anonymous')]
        accounts = ('|;|'.join(f'{k}{i:021d}|:|{n}' for k, n in names) if TENANTLESS else '|'.join(f'{k}{i:021d}:{n}' for k, n in names[:2]))
        ASSETS.insert(i - 31, {'fortResourceId': 'win%021d' % i, 'fortResourceName': f'synthetic-win-{i}', 'fortResourceIp': f'192.0.2.{i}', 'fortResourceIps': '',
                       'fortResourceTypeName': 'Windows', 'fortResourceTypeId': WINDOWS, 'fortAccounts': accounts,
                       'fortProtocolClient': None, 'fortOperationsProtocol': None, 'fortResourceState': '1', 'fortTargetCode': '3389'})
RDP_CODES = {'3': ['11-剪贴板上行', '12-剪贴板下行', '13-磁盘映射'], '0': []}
NO_PASS = json.loads(os.environ['FORT_NO_PASS_VALUE']) if os.getenv('FORT_NO_PASS_VALUE') else FAIL == 'no-pass'
LOGIN_METHOD = os.getenv('FORT_LOGIN_METHOD', '0')

def machine_code():
    """The machine's fortRdpCode as the page's getRdpCode makes it (null and missing are "0")."""
    code = os.getenv('FORT_RDP_CODE', '3')
    return '0' if code in ('null', 'missing') else code

def one_equals(value):
    """JavaScript's 1 == value for what is_no_pass may answer."""
    if isinstance(value, bool): return value
    if isinstance(value, (int, float)): return value == 1
    if isinstance(value, str):
        try: return float(value.strip() or '0') == 1
        except ValueError: return False
    return False

def ad_login():
    way = LOGIN_METHOD.split('-')
    return way[0] == '8' or (way[0] == '128' and '8' in way[1:3])

def is_windows(resource):
    return resource.get('fortResourceTypeCode', '').lower() == 'windows' or resource.get('fortResourceTypeId') in WINDOWS_TYPES

def accounts_of(resource):
    text = resource['fortAccounts']
    return dict(a.split('|:|', 1) for a in text.split('|;|')) if TENANTLESS else dict(a.split(':', 1) for a in text.split('|'))

def account_ids(resource): return list(accounts_of(resource))

def page_fill(name):
    """What the page puts into its question for a preset account: first "\\" made "/", then first "/" made "\\"."""
    return name.replace('\\', '/', 1).replace('/', '\\', 1)

# The portal's own script (myajax.js): two digits → four characters, then three moves.
ROWS = ['ab', 'ef', 'cd', 'gh', 'kl', 'ij', 'mn', 'qr', 'op', 'st']
UP = [True, True, False, False, False, True, True, True, False, False]
PAIRS = {f'{t}{o}': f'{ROWS[t][0]}{9 - o}{ROWS[t][1]}{o if UP[t] else 9 - o}' for t in range(10) for o in range(10)}
KEY = '02270171'
def unsign(text):
    if len(text) != 32: return None
    r = text[0:7] + text[31] + text[8:31] + text[7]
    r = r[0:7] + r[15:18] + r[10:15] + r[7:10] + r[18:]
    r = r[28:31] + r[3:28] + r[0:3] + r[31:]
    back = {v: k for k, v in PAIRS.items()}
    digits = ''
    for i in range(8):
        pair = back.get(r[i * 4:i * 4 + 4])
        if pair is None or pair[1] != KEY[i]: return None
        digits += pair[0]
    return digits

def sm3(text):
    h = hashes.Hash(hashes.SM3()); h.update(text.encode()); return h.finalize().hex()

JS_SAFE = "-_.!~*'()"
def twice(value):
    """Whether a field is encodeURIComponent(encodeURIComponent(x)) of the x it decodes to, as the page sends account and
    password (a value encoded once, or not at all, decodes to something that does not encode back to it)."""
    x = urllib.parse.unquote(urllib.parse.unquote(value))
    return urllib.parse.quote(urllib.parse.quote(x, safe=JS_SAFE), safe=JS_SAFE) == value

def decode64(text):
    """The inverse of the portal's encode64 (reversed; every third followed by the one before; base64)."""
    e = text.replace('%2B', '+')[::-1]
    out, i = '', 0
    position = 0
    while i < len(e):
        out += e[i]
        if position % 3 == 0 and position > 0: i += 1  # skip the repeated one
        i += 1; position += 1
    return base64.b64decode(out).decode()

def totp(at):
    counter = struct.pack('>Q', int(at // 30))
    digest = hmac.new(SEED, counter, hashlib.sha1).digest()
    o = digest[-1] & 15
    return '%06d' % ((struct.unpack('>I', digest[o:o + 4])[0] & 0x7fffffff) % 1000000)

def certificate():
    key = ec.generate_private_key(ec.SECP256R1())
    name = x509.Name([x509.NameAttribute(NameOID.COMMON_NAME, 'synthetic fort portal')])
    now = datetime.datetime.now(datetime.timezone.utc)
    cert = (x509.CertificateBuilder().subject_name(name).issuer_name(name).public_key(key.public_key()).serial_number(x509.random_serial_number())
            .not_valid_before(now - datetime.timedelta(days=1)).not_valid_after(now + datetime.timedelta(days=30))
            .add_extension(x509.SubjectAlternativeName([x509.IPAddress(__import__('ipaddress').ip_address('127.0.0.1'))]), False).sign(key, hashes.SHA256()))
    folder = tempfile.mkdtemp(prefix='fort-fixture-')
    with open(os.path.join(folder, 'cert.pem'), 'wb') as f: f.write(cert.public_bytes(serialization.Encoding.PEM))
    with open(os.path.join(folder, 'key.pem'), 'wb') as f: f.write(key.private_bytes(serialization.Encoding.PEM, serialization.PrivateFormat.PKCS8, serialization.NoEncryption()))
    return folder, hashlib.sha256(cert.public_bytes(serialization.Encoding.DER)).hexdigest()

class Portal(http.server.BaseHTTPRequestHandler):
    protocol_version = 'HTTP/1.1'
    def log_message(self, *a): pass

    def send(self, status, body, kind='application/json;charset=UTF-8', headers=None):
        data = body.encode() if isinstance(body, str) else body
        self.send_response(status)
        self.send_header('Content-Type', kind); self.send_header('Content-Length', str(len(data)))
        for k, v in (headers or {}).items(): self.send_header(k, v)
        self.end_headers(); self.wfile.write(data)

    def json(self, obj, headers=None): self.send(200, json.dumps(obj, ensure_ascii=False), headers=headers)

    def cookie(self):
        jar = {}
        for part in (self.headers.get('Cookie') or '').split(';'):
            if '=' in part: k, v = part.strip().split('=', 1); jar[k] = v
        return jar.get('FORTSESSIONID')

    def cookies_named(self, name='FORTSESSIONID'):
        out = []
        for part in (self.headers.get('Cookie') or '').split(';'):
            if '=' in part:
                k, v = part.strip().split('=', 1)
                if k == name: out.append(v)
        return out

    def valid_cookie(self, full_path):
        if not COOKIE_NO_PATH:
            return self.cookie() == session['cookie'] and session['cookie'] is not None
        vals = self.cookies_named('FORTSESSIONID')
        init = session['initial_cookie']
        if init is None: return False
        if not session['logged']: return vals == [init]
        if full_path == '/fort/login' or full_path.startswith('/fort/login/'):
            return len(vals) == 2 and set(vals) == {session['cookie'], init}
        return vals == [init]

    def record_headers(self):
        origin = self.headers.get('Origin') or ''
        referer = self.headers.get('Referer') or ''
        if origin: stats['origins'].append(origin)
        if referer: stats['referers'].append(referer)

    def signed(self, query):
        """rd1/rd2 of the address (pages, and every call of the tenant portal)."""
        return self.valid(query.get('rd1', [''])[0], query.get('rd2', [''])[0])

    def valid(self, rd1, rd2):
        d1, d2 = unsign(rd1), unsign(rd2)
        if d1 is None or d2 is None: return False
        now = str(int(time.time() * 1000))[2:10]
        return abs(int(d1) - int(now)) <= 60  # digits 3..10 of the time in ms are its seconds: within a minute

    def do_GET(self):
        u = urllib.parse.urlsplit(self.path); q = urllib.parse.parse_qs(u.query, keep_blank_values=True)
        with lock:
            stats['calls'].append('GET ' + u.path); stats['userAgents'].append(self.headers.get('User-Agent', ''))
            self.record_headers()
        if u.path == '/fort/login':
            sid = secrets.token_hex(16)
            with lock: session.update(cookie=sid, initial_cookie=sid, logged=False, access=None, action=None, form=None)
            tenant = '' if TENANTLESS else '<input id="tenantName"/>'
            set_cookie = f'FORTSESSIONID={sid}; HttpOnly' if COOKIE_NO_PATH else f'FORTSESSIONID={sid}; Path=/fort; HttpOnly'
            return self.send(200, f'<html><body><form><input type="hidden" id="r" value="4711"/>{tenant}</form></body></html>', 'text/html;charset=UTF-8',
                             {'Set-Cookie': set_cookie})
        if u.path == '/fort/trust/js/common/mapUtil.js' and TENANTLESS and os.getenv('FORT_NO_WEAK_LIST') != '1':
            return self.send(200, WEAK_LIST, 'application/javascript')
        if not self.valid_cookie(u.path): return self.send(302, '', headers={'Location': '/fort/login'})
        if u.path == '/fort/': return self.send(200, '<html><frameset></frameset></html>', 'text/html;charset=UTF-8')
        if u.path == '/fort/operation/sso/sso':
            if not self.signed(q): return self.bad_signature(u.path)
            if not session['logged']: return self.send(302, '', headers={'Location': '/fort/login'})
            return self.send(200, '<html><script>var fort_ip = "127.0.0.1";</script></html>', 'text/html;charset=UTF-8')
        self.send(404, '<html>not here</html>', 'text/html')

    def bad_signature(self, path):
        with lock: stats['badSignature'].append(path)
        return self.json({'errorMessage': '请求校验失败'})

    def do_POST(self):
        u = urllib.parse.urlsplit(self.path); q = urllib.parse.parse_qs(u.query, keep_blank_values=True)
        length = int(self.headers.get('Content-Length') or 0); raw = self.rfile.read(length).decode()
        form = {k: v[0] for k, v in urllib.parse.parse_qs(raw, keep_blank_values=True).items()}
        path = u.path[len('/fort/'):] if u.path.startswith('/fort/') else u.path
        with lock:
            stats['calls'].append('POST ' + path)
            self.record_headers()
        if not self.valid_cookie(u.path): return self.send(302, '', headers={'Location': '/fort/login'})
        if path == 'login/abc':
            if TENANTLESS:
                # The page's own wrapper leaves login/abc alone: no token, no signature; its address goes through encode64.
                ok = len(form.get('abc', '')) == 8 and form.get('r') == '4711' and decode64(form.get('haref', '')).endswith('/fort/')
                if 'rd1' in q or any(h in self.headers for h in ('rd1', 'rd2', 'access_token')): ok = False
            else:
                ok = len(form.get('abc', '')) == 8 and form.get('r') == '4711' and base64.b64decode(form.get('haref', '')).decode().endswith('/fort/')
                if 'rd1' in q: ok = False
            # The page does not look at the answer; a wrong one is recorded for the tests to see.
            if not ok:
                with lock: stats['badSignature'].append(path)
            if ok and ABC_EMPTY:
                return self.send(200, b'', 'text/plain')
            return self.json({} if ok else {'errorMessage': 'abc'})
        if TENANTLESS:
            # Signed in the headers, never in the address.
            if 'rd1' in q or 'rd2' in q or not self.valid(self.headers.get('rd1', ''), self.headers.get('rd2', '')): return self.bad_signature(path)
        elif not self.signed(q): return self.bad_signature(path)
        if self.headers.get('X-Requested-With') != 'XMLHttpRequest':
            with lock: stats['unsigned'].append(path)
        if session['logged'] and path not in ('login/do_logout',) and self.headers.get('access_token') != session['access']:
            with lock: stats['badToken'].append(path)
            return self.json({'errorMessage': '令牌无效'})
        if TENANTLESS and hasattr(self, 't_' + path.replace('/', '_')): return getattr(self, 't_' + path.replace('/', '_'))(form, q, raw)
        handler = getattr(self, 'p_' + path.replace('/', '_'), None)
        if handler is None: return self.json({'errorMessage': '没有这个接口'})
        return handler(form, q, raw)

    # ---- login ----
    def p_login_login_tenant(self, form, q, raw):
        if FAIL == 'tenant' or form.get('fortTenantName') != TENANT: return self.json({'checkTenantName': '0'})
        return self.json({'checkTenantName': '1', 'fortTenantName': TENANT, 'fortTenantId': 't' * 24, 'fortTenantIdReal': 'r' * 24})
    def p_login_get_auth(self, form, q, raw):
        return self.json({'contentsAuths': [NAMES.get(m, m + '-其他方式') for m in OFFERED] if form.get('fortTenantId') == 'r' * 24 else []})
    def p_login_get_code(self, form, q, raw):
        with lock: stats['codes'].append(form.get('code'))
        return self.json({'success': 'success'})
    def p_login_do_login(self, form, q, raw):
        # Sent as the page puts it together: not encoded.
        fields = dict(p.split('=', 1) for p in raw.split('&') if '=' in p)
        with lock: stats['logins'] += 1
        method = fields.get('loginMethod')
        with lock: stats['loginMethods'].append(method)
        # The fields of the page's makeQuery() for the method, exactly: 34 with the app's code, 2 without one.
        expected = ['loginRandom', 'loginMethod', 'username', 'pwd'] + (['cellPhonePwd'] if method == '34' else []) + ['fortTenantName', 'fortTenantId', 'fortTenantIdReal']
        code_ok = method == '2' or decode64(fields.get('cellPhonePwd', '')) in (totp(time.time()), totp(time.time() - 30))
        offered = OFFERED or ['2']
        if (method not in offered or method not in ('2', '34') or list(fields) != expected or stats['codes'][-1:] != [method]
                or fields.get('username') != USER or fields.get('pwd') != sm3(PASSWORD) or not code_ok
                or fields.get('fortTenantIdReal') != 'r' * 24 or FAIL == 'password'):
            return self.json({'success': 'success', 'errorList': [{'error': '用户名或密码错误，还可以尝试4次'}]})
        rotated = secrets.token_hex(32 if COOKIE_NO_PATH else 16)
        with lock: session.update(logged=True, access='access-1', action='action-1', cookie=rotated)
        answer = {'fortPasswordStrategy': {'fortPeriod': '90'}, 'errorList': [], 'success': 'success', 'isAdmin': '0', 'actionToken': 'action-1',
                  'fortForbiddenCharacter': [], 'fortPeriod': '0', 'accessToken': 'access-1'}
        if FAIL == 'change-password': answer['fortPeriod'] = '2'
        if FAIL == 'admin-ip': answer['fortAdminIp'] = '不允许从这个地址登录'
        set_cookie = f'FORTSESSIONID={rotated}; Max-Age=1800; Secure; HttpOnly' if COOKIE_NO_PATH else f'FORTSESSIONID={rotated}; Path=/fort; HttpOnly'
        return self.json(answer, headers={'Set-Cookie': set_cookie})
    def p_login_isWarn(self, form, q, raw):
        with lock: stats['calls'].append('isWarn:' + ('answer' if '"success"' in raw and '"accessToken"' in raw else 'other'))
        return self.json({'isWarn': 'msg'} if FAIL == 'session-warn' else {'isWarn': ''})
    def p_login_setReload2(self, form, q, raw):
        return self.send(200, b'\xef\xbb\xbf\r\n', 'text/plain') if ABC_EMPTY else self.json({'success': 'success'})
    def p_login_search_login(self, form, q, raw):
        if not session['logged']: return self.json({'success': 'success', 'user': ''})
        with lock: session.update(access='access-2', action='action-2')
        return self.json({'success': 'success', 'user': 'logining', 'accessToken': 'access-2', 'actionToken': 'action-2', 'changePwdFlag': None})
    def p_login_do_logout(self, form, q, raw):
        with lock: session.update(logged=False, access=None, action=None); stats['logouts'] += 1
        return self.json({'success': 'success'})

    # ---- the tenantless portal's login ----
    def t_login_equipment_cluster_start_and_mode(self, form, q, raw):
        if FAIL == 'cluster-error': return self.send(500, '<html>error</html>', 'text/html')
        if FAIL == 'cluster': return self.json({'mode': '1', 'hostname': 'fort9', 'port': '443', 'success': 'success', 'start': 1, 'vip': '192.0.2.200'})
        return self.json({'mode': 'false', 'hostname': 'fort', 'port': '443', 'success': 'success', 'start': 'false'})
    def t_login_getUserCode(self, form, q, raw):
        if FAIL == 'no-usercode': return self.send(404, '<html>not here</html>', 'text/html')
        if FAIL == 'usercode-redirect': return self.send(302, '', headers={'Location': '/fort/login'})
        with lock: stats['userCodes'].append(form.get('username'))
        if FAIL == 'svs': return self.json({'SVSInit': 'fail'})
        known = form.get('username') != 'someone-else'  # a user the portal does not know
        return self.json({'success': 'success', 'clientIp': '127.0.0.1', 'mode2Code': os.getenv('FORT_MODE2', ''),
                          'fortUser': {'fortCertIdenty': None, 'fortAuthenticationCode': AUTH_CODE if known else None}})
    def t_login_do_login(self, form, q, raw):
        fields = dict(p.split('=', 1) for p in raw.split('&') if '=' in p)
        with lock: stats['logins'] += 1
        calls = stats['calls']
        auth_ok = AUTH_CODE in ('2-', '2') or (AUTH_CODE in ('128-2-', '128-2', '2-128-', '2-128') and os.getenv('FORT_MODE2', '') != '4')
        # The page's save(): setsctime() (login/abc) right before; the fields of its getLoginData() for "2-".
        ok = (auth_ok and list(fields) == ['loginRandom', 'username', 'pwd', 'flag', 'codeInclude'] and fields['flag'] == '2' and fields['codeInclude'] == ''
              and fields['username'] == USER and fields['pwd'] == sm3(PASSWORD) and stats['userCodes'][-1:] == [USER]
              and calls[-2:-1] == ['POST login/abc'] and FAIL != 'password')
        if not ok:
            return self.json({'fortPasswordStrategy': {'fortPeriod': '90'}, 'errorList': [{'error': '用户名或密码错误！'}], 'success': 'success', 'userAccount': fields.get('username', ''), 'fortForbiddenCharacter': []})
        rotated = secrets.token_hex(32 if COOKIE_NO_PATH else 16)
        with lock: session.update(logged=True, access='access-1', action='action-1', cookie=rotated, form=raw)
        answer = {'fortPasswordStrategy': POLICY, 'errorList': [], 'success': 'success', 'userAccount': USER, 'fortForbiddenCharacter': [{'fortForbiddenCharacterValue': ' forbidden '}],
                  'accessToken': 'access-1', 'actionToken': 'action-1'}
        if os.getenv('FORT_CODE_INCLUDE1'): answer['codeInclude1'] = os.getenv('FORT_CODE_INCLUDE1')
        if os.getenv('FORT_CODE_INCLUDE'): answer['codeInclude'] = os.getenv('FORT_CODE_INCLUDE')
        if FAIL == 'change-password': answer.update(codeInclude1='2', fortPeriod='2')
        if FAIL == 'admin-ip': answer.update(codeInclude1='2', fortAdminIp='不允许从这个地址登录')
        if FAIL == 'no-error-list': del answer['errorList']
        if FAIL == 'code-object': answer['codeInclude'] = {}
        set_cookie = f'FORTSESSIONID={rotated}; Max-Age=1800; Secure; HttpOnly' if COOKIE_NO_PATH else f'FORTSESSIONID={rotated}; Path=/fort; HttpOnly'
        return self.json(answer, headers={'Set-Cookie': set_cookie})
    def t_login_setSeesionPwd(self, form, q, raw): return self.json({'changePwdFlag': 'false'})
    def t_login_isWarn(self, form, q, raw):
        with lock: stats['calls'].append('isWarn:' + ('form' if raw == session['form'] else 'other'))
        return self.json({'isWarn': 'msg'} if FAIL == 'session-warn' else {'isWarn': ''})
    def t_equipment_get_super_ip(self, form, q, raw):
        if not self.need(): return
        return self.send(200, VIP, 'text/plain;charset=UTF-8')
    def t_sso_list_sso(self, form, q, raw):
        if FAIL == 'array-answer': return self.json([])
        if q.get('page_size', [''])[0] != form.get('pagination.pageSize'): return self.json({'errorMessage': 'page_size'})
        return self.p_sso_list_sso(form, q, raw)
    def t_sso_get_sso_cmd(self, form, q, raw): return self.sso_tenantless(raw, False)
    def t_sso_get_sso_ftp(self, form, q, raw): return self.sso_tenantless(raw, True)
    def sso_tenantless(self, raw, files):
        if not self.need(): return
        fields = dict(p.split('=', 1) for p in raw.split('&') if '=' in p)
        order = (['fortSsoVoQuery.fortResoureceId', 'fortSsoVoQuery.fortAccountId', 'fortSsoVoQuery.fortOperationsProtocolId', 'fortSsoVoQuery.fortIp', 'selectResourceIp', 'fortSsoVoQuery.fortClientToolId']
                 if files else ['fortSsoVoQuery.fortResoureceId', 'fortSsoVoQuery.fortAccountId', 'fortSsoVoQuery.fortIp', 'fortSsoVoQuery.fortOperationsProtocolId', 'selectResourceIp', 'fortSsoVoQuery.clientId'])
        if list(fields) != order + ['ssoPwd', 'ssoAccount', 'vip'] or fields['vip'] != CLEAN_VIP or stats['calls'][-2:-1] != ['POST equipment/get_super_ip']:
            return self.json({'errorMessage': '字段不对'})
        if FAIL == 'no-sso': return self.json({'errorMessage': '没有可用的授权'})
        resource = next((a for a in ASSETS if a['fortResourceId'] == fields.get('fortSsoVoQuery.fortResoureceId')), None)
        if resource is None or fields.get('fortSsoVoQuery.fortIp') != '127.0.0.1' or fields.get('selectResourceIp') != resource['fortResourceIp']:
            return self.json({'errorMessage': '资源不对'})
        account = fields['fortSsoVoQuery.fortAccountId']
        if account not in account_ids(resource):
            with lock: stats['strangers'].append(account)
            return self.json({'success': 'success'})
        if account.startswith('usr') or FAIL == 'no-pass':
            name = decode64(urllib.parse.unquote(urllib.parse.unquote(fields['ssoAccount'])))
            password = decode64(urllib.parse.unquote(urllib.parse.unquote(fields['ssoPwd'])))
            with lock: stats['credentials'].append(name)
            if name != (TARGET_USER if account.startswith('usr') else PRESET[account[:3]]) or password != TARGET_PASSWORD: return self.json({'errorMessage': '目标账号或密码错误'})
        elif fields['ssoAccount'] != 'undefined' or fields['ssoPwd'] != 'undefined':
            return self.json({'errorMessage': '代填参数不对'})
        with lock: stats['targets'].append({'resource': resource['fortResourceName'], 'account': account, 'files': files})
        answer = {'fortSsoVoQuery': {'sid': SID, 'fortAccountId': account, 'fortResourceIp': resource['fortResourceIp'], 'fortAccountPassword': ''}, 'success': 'success'}
        if FAIL == 'empty-error': answer['errorMessage'] = ''
        return self.json(answer)
    def t_sso_is_no_pass(self, form, q, raw):
        if not self.need(): return
        if form.get('fortIp') != '127.0.0.1' or form.get('accountId', '')[:3] not in ('acc', 'dom', 'ads'): return self.json({'errorMessage': 'is_no_pass'})
        with lock: stats['noPass'].append(form['accountId'])
        return self.json({'isNoPass': NO_PASS, 'userLoginMethod': None if os.getenv('FORT_LOGIN_METHOD') == 'null' else LOGIN_METHOD})
    # ---- the tenantless portal's remote desktops ----
    def t_sso_get_rdp_version(self, form, q, raw):
        if not self.need(): return
        with lock: stats['rdpVersions'] += 1
        return self.json({'fortProrocolProxyIp': '127.0.0.1', 'auditVideoStrategyConfig_video': '0', 'fortRDPSsoVideoClipFile': '0', 'fortClusterEnvironment': '0',
                          'fortRDPVersion': os.getenv('FORT_RDP_VERSION', '1'), 'fortProrocolProxyPort': '443'})
    def t_resource_select_resource(self, form, q, raw):
        if not self.need(): return
        resource = next((a for a in ASSETS if a['fortResourceId'] == form.get('fortResourceId')), None)
        if resource is None: return self.json({'errorMessage': '资源不存在'})
        details = {'fortResourceId': resource['fortResourceId'], 'fortResourceTypeId': resource['fortResourceTypeId'], 'fortResourceName': resource['fortResourceName'],
                   'fortResourceIp': resource['fortResourceIp'], 'fortFtpCode': 1, 'fortRdpCode': 3}
        code = os.getenv('FORT_RDP_CODE', '3')
        if code == 'missing': del details['fortRdpCode']
        else: details['fortRdpCode'] = None if code == 'null' else int(code)
        return self.json({'success': 'success', 'fortResource': details, 'fortResourceWhiteList': []})
    def t_resource_get_saved_rdp(self, form, q, raw):
        if not self.need(): return
        with lock: stats['rdpCodes'].append(form.get('code'))
        if FAIL == 'saved-rdp': return self.json({'success': 'fail'})
        return self.json({'rdps': RDP_CODES.get(form.get('code'), []), 'success': 'success'})
    def t_sso_get_sso_graphic(self, form, q, raw):
        if not self.need(): return
        fields = dict(p.split('=', 1) for p in raw.split('&') if '=' in p)
        if fields.get('fortSsoVoQuery.fortClientToolId') == '1000000000023': return self.vnc_graphic(fields)
        resource = next((a for a in ASSETS if a['fortResourceId'] == fields.get('fortSsoVoQuery.fortResoureceId')), None)
        if resource is None or not is_windows(resource) or fields.get('fortSsoVoQuery.fortIp') != '127.0.0.1' or fields.get('selectResourceIp') != resource['fortResourceIp']:
            return self.json({'errorMessage': '资源不对'})
        account = fields.get('fortSsoVoQuery.fortAccountId', '')
        names = accounts_of(resource)
        if account not in names:
            with lock: stats['strangers'].append(account)
            return self.json({'success': 'success'})
        name = names[account]
        typed = name in TYPED or one_equals(NO_PASS)
        # Since its clients were asked (the row opened, then the click), in the page's order.
        calls = stats['calls']
        start = len(calls) - 1 - calls[::-1].index('POST sso/get_operator_client_by_resource') if 'POST sso/get_operator_client_by_resource' in calls else 0
        expected = (['POST sso/get_operator_client_by_resource', 'POST resource/select_resource', 'POST resource/get_saved_rdp'] + ([] if name in TYPED else ['POST sso/is_no_pass'])
                    + ['POST equipment/get_super_ip', 'POST sso/get_sso_graphic'])
        if calls[start:] != expected or stats['rdpVersions'] == 0: return self.json({'errorMessage': '顺序不对'})
        if name == '$aduser' and not typed and not ad_login(): return self.json({'errorMessage': '$aduser 不该发出'})
        common = ['fortSsoVoQuery.fortResoureceId', 'fortSsoVoQuery.fortAccountId', 'fortSsoVoQuery.fortIp', 'fortSsoVoQuery.fortClientToolId', 'fortSsoVoQuery.clientId']
        if fields.get('fortSsoVoQuery.fortClientToolId') != '1000000000007' or fields.get('fortSsoVoQuery.clientId') != '1000000000007' or fields.get('vip') != CLEAN_VIP:
            return self.json({'errorMessage': '客户端不对'})
        if typed:
            # getSsoVncData, as recorded.
            if list(fields) != common + ['ssoPwd', 'ssoAccount', 'selectResourceIp', 'isConsole', 'vip', 'fortSsoVoQuery.resolution'] or fields['isConsole'] != '0':
                return self.json({'errorMessage': '字段不对'})
            width, _, height = fields['fortSsoVoQuery.resolution'].partition('*')
            if not (width.isdigit() and height.isdigit()): return self.json({'errorMessage': '分辨率不对'})
            if not (twice(fields['ssoAccount']) and twice(fields['ssoPwd'])): return self.json({'errorMessage': '编码不对'})
            user = decode64(urllib.parse.unquote(urllib.parse.unquote(fields['ssoAccount'])))
            password = decode64(urllib.parse.unquote(urllib.parse.unquote(fields['ssoPwd'])))
            with lock: stats['credentials'].append(user)
            if user != (TARGET_USER if name in TYPED else page_fill(name)) or password != TARGET_PASSWORD: return self.json({'errorMessage': '目标账号或密码错误'})
        else:
            # getSsoGraphicData with "": undefined for both, the codes of the machine, its choices as they first are.
            codes = '-'.join(c.split('-')[0] for c in RDP_CODES.get(machine_code(), [])) if FAIL != 'saved-rdp' else ''
            if (list(fields) != common + ['ssoMethod', 'selectResourceIp', 'ssoAccount', 'ssoPwd', 'codes', 'fortSsoVoQuery.fortRdpConsole', 'func', 'fortSsoVoQuery.resolution', 'vip']
                    or (fields['ssoMethod'], fields['ssoAccount'], fields['ssoPwd'], fields['codes'], fields['fortSsoVoQuery.fortRdpConsole'], fields['func'], fields['fortSsoVoQuery.resolution'])
                    != ('', 'undefined', 'undefined', codes, '0', 'undefined%252Cundefined', 'adap')):
                return self.json({'errorMessage': '字段不对'})
        with lock: stats['desktops'].append({'resource': resource['fortResourceName'], 'account': account, 'typed': typed, 'resolution': fields['fortSsoVoQuery.resolution']})
        target = resource['fortResourceIp'] + (' x' if FAIL == 'rdp-target' else '')
        return self.json({'fortSsoVoQuery': {'sid': SID, 'subSid': None, 'fortResoureceId': resource['fortResourceId'], 'fortResourceName': resource['fortResourceName'], 'fortResourceTypeId': resource['fortResourceTypeId'],
                                             'fortResourceIp': target, 'fortOperationsProtocolId': '1000000000002' if FAIL == 'rdp-protocol' else '1000000000008',
                                             'fortOperationsProtocolName': 'RDP', 'fortOperationsProtocolPort': '3389', 'fortAccountId': account, 'fortAccountName': name,
                                             'fortAccountPassword': '', 'fortIp': '127.0.0.1', 'fortRdpConsole': None}, 'success': 'success'})

    def vnc_graphic(self, fields):
        """The page's getSsoVncData from its "vnc" client, as recorded 2026-12-02 on a Linux machine."""
        resource = next((a for a in ASSETS if a['fortResourceId'] == fields.get('fortSsoVoQuery.fortResoureceId')), None)
        if (resource is None or not VNC or is_windows(resource) or fields.get('fortSsoVoQuery.fortIp') != '127.0.0.1'
                or fields.get('selectResourceIp') != resource['fortResourceIp']):
            return self.json({'errorMessage': '资源不对'})
        account = fields.get('fortSsoVoQuery.fortAccountId', '')
        names = accounts_of(resource)
        if account not in names:
            with lock: stats['strangers'].append(account)
            return self.json({'success': 'success'})
        name = names[account]
        typed = name in VNC_TYPED
        calls = stats['calls']
        start = len(calls) - 1 - calls[::-1].index('POST sso/get_operator_client_by_resource') if 'POST sso/get_operator_client_by_resource' in calls else 0
        # get_rdp_version for this open (Studio asks it each time, right before the clients).
        if calls[start - 1:] != ['POST sso/get_rdp_version', 'POST sso/get_operator_client_by_resource', 'POST equipment/get_super_ip', 'POST sso/get_sso_graphic'] or start == 0:
            return self.json({'errorMessage': '顺序不对'})
        common = ['fortSsoVoQuery.fortResoureceId', 'fortSsoVoQuery.fortAccountId', 'fortSsoVoQuery.fortIp', 'fortSsoVoQuery.fortClientToolId', 'fortSsoVoQuery.clientId']
        if (list(fields) != common + ['ssoPwd', 'ssoAccount', 'selectResourceIp', 'isConsole', 'vip', 'fortSsoVoQuery.resolution'] or fields['isConsole'] != '0'
                or fields['fortSsoVoQuery.clientId'] != '1000000000023' or fields['vip'] != CLEAN_VIP):
            return self.json({'errorMessage': '字段不对'})
        width, _, height = fields['fortSsoVoQuery.resolution'].partition('*')
        if not (width.isdigit() and height.isdigit()): return self.json({'errorMessage': '分辨率不对'})
        if typed:
            if not ((fields['ssoAccount'] == '' or twice(fields['ssoAccount'])) and twice(fields['ssoPwd'])): return self.json({'errorMessage': '编码不对'})
            user = decode64(urllib.parse.unquote(urllib.parse.unquote(fields['ssoAccount']))) if fields['ssoAccount'] else ''
            password = decode64(urllib.parse.unquote(urllib.parse.unquote(fields['ssoPwd']))) if fields['ssoPwd'] else ''
            with lock: stats['credentials'].append(user)
            if user not in (TARGET_USER, '') or password != TARGET_PASSWORD: return self.json({'errorMessage': '目标账号或密码错误'})
        elif (fields['ssoAccount'], fields['ssoPwd']) != ('undefined', 'undefined'):
            return self.json({'errorMessage': '字段不对'})
        with lock: stats['vncs'].append({'resource': resource['fortResourceName'], 'account': account, 'typed': typed, 'resolution': fields['fortSsoVoQuery.resolution']})
        target = resource['fortResourceIp'] + (' x' if FAIL == 'vnc-target' else '')
        return self.json({'fortSsoVoQuery': {'sid': SID, 'subSid': None, 'fortResoureceId': resource['fortResourceId'], 'fortResourceName': resource['fortResourceName'],
                                             'fortResourceTypeId': resource['fortResourceTypeId'], 'fortResourceTypeName': resource['fortResourceTypeName'], 'fortResourceIp': target,
                                             'fortOperationsProtocolId': '1000000000008' if FAIL == 'vnc-protocol' else '1000000000007', 'fortOperationsProtocolName': 'VNC',
                                             'fortOperationsProtocolPort': '5901', 'fortClientToolId': None, 'fortAccountId': account, 'fortAccountName': name,
                                             'fortAccountPassword': '', 'fortIp': '127.0.0.1', 'fortSftpCode': 1, 'fortFtpCode': 1}, 'success': 'success'})

    def t_process_set_double_approval_sid(self, form, q, raw):
        if not self.need(): return
        if 'action_token' in self.headers:
            with lock: stats['badToken'].append('action_token sent')
        with lock: stats['registered'].append(form.get('sid')); session['action'] = 'action-%d' % (len(stats['registered']) + 2)
        return self.json({'success': 'success'}, headers={'action_token': session['action']})

    # ---- resources ----
    def need(self):
        if not session['logged']: self.send(302, '', headers={'Location': '/fort/login'}); return False
        return True
    def p_sso_get_sshd_port(self, form, q, raw):
        if not self.need(): return
        answer = {'sshd_port': os.getenv('FORT_SSH_PORT', '2222'), 'success': 'success'}
        if TENANTLESS and os.getenv('FORT_RDP_PORT') != 'none': answer['rdp_port'] = os.getenv('FORT_RDP_PORT', '12025')
        return self.json(answer)
    def p_sso_list_department_tree(self, form, q, raw):
        if not self.need(): return
        return self.json({'fortTree': [{'id': 'd' * 24, 'name': 'synthetic'}]})
    def p_sso_list_sso(self, form, q, raw):
        if not self.need(): return
        if q.get('fortSsoQuery.fortDepartmentIds', [''])[0] != 'd' * 24: return self.json({'errorMessage': '部门'})
        needle = q.get('fortSsoQuery.fortResourceNameOrIp', [''])[0]
        rows = [a for a in ASSETS if needle in a['fortResourceName'] or needle in a['fortResourceIp']]
        index, size = int(form.get('pagination.pageIndex', '1')), int(form.get('pagination.pageSize', '10'))
        page = rows[(index - 1) * size:index * size]
        return self.json({'msg': '1', 'pagination': {'pageSize': str(size), 'pageIndex': str(index), 'recondSum': str(len(rows)),
                          'pageSum': str(max(1, -(-len(rows) // size))), 'list': page, 'hasPageUp': str(index > 1).lower(), 'hasPageDown': str(index * size < len(rows)).lower(), 'offSite': '0'}, 'success': 'success'})
    def p_sso_get_operator_client_by_resource(self, form, q, raw):
        if not self.need(): return
        resource = next((a for a in ASSETS if a['fortResourceId'] == form.get('fortSsoClientToolQuery.fortResoureceId')), None)
        if form.get('fortSsoClientToolQuery.fortResourceTypeId') in WINDOWS_TYPES or (resource is not None and is_windows(resource)):
            # As recorded for a Windows machine.
            protocols = 'protoco:1000000000004:FTP' if FAIL == 'no-rdp' else 'protoco:1000000000004:FTP|protoco:1000000000008:RDP'
            return self.json({'success': 'success', 'client': [{'fortProtocolClient': '1000000000007:rdp', 'fortOperationsProtocol': protocols}], 'ssoUrgent': None, 'ssoAuditEmergency': '0'})
        if VNC and FAIL == 'no-clients': return self.json({'success': 'success', 'client': [], 'ssoUrgent': None, 'ssoAuditEmergency': '0'})
        if VNC:
            # As recorded for a Linux machine with VNC.
            clients = '1000000000002:Xshell|1000000000032:Xftp' if FAIL == 'vnc-client' else '1000000000002:Xshell|1000000000023:vnc|1000000000032:Xftp'
            return self.json({'success': 'success', 'client': [{'fortProtocolClient': clients,
                              'fortOperationsProtocol': 'protoco:1000000000002:SSH2|protoco:1000000000003:TELNET|protoco:1000000000004:FTP|protoco:1000000000005:SFTP|protoco:1000000000007:VNC'}],
                              'ssoUrgent': None, 'ssoAuditEmergency': '0'})
        return self.json({'success': 'success', 'client': [{'fortProtocolClient': '1000000000002:Xshell|1000000000032:Xftp|1000000000005:putty',
                                                             'fortOperationsProtocol': 'protoco:1000000000002:SSH2|protoco:1000000000005:SFTP'}], 'ssoUrgent': None, 'ssoAuditEmergency': '0'})
    def sso(self, raw, files):
        if not self.need(): return
        fields = dict(p.split('=', 1) for p in raw.split('&') if '=' in p)
        if FAIL == 'no-sso': return self.json({'errorMessage': '没有可用的授权'})
        resource = next((a for a in ASSETS if a['fortResourceId'] == fields.get('fortSsoVoQuery.fortResoureceId')), None)
        if resource is None or fields.get('fortSsoVoQuery.fortIp') != '127.0.0.1' or fields.get('selectResourceIp') != resource['fortResourceIp']:
            return self.json({'errorMessage': '资源不对'})
        if files and (fields.get('fortSsoVoQuery.fortOperationsProtocolId') != '1000000000005' or fields.get('fortSsoVoQuery.fortClientToolId') != '1000000000032'):
            return self.json({'errorMessage': 'sftp'})
        if not files and (fields.get('fortSsoVoQuery.fortOperationsProtocolId') != '1000000000002' or fields.get('fortSsoVoQuery.clientId') != '1000000000002'):
            return self.json({'errorMessage': 'ssh'})
        account = fields.get('fortSsoVoQuery.fortAccountId', '')
        if account not in account_ids(resource):
            with lock: stats['strangers'].append(account)
            return self.json({'success': 'success'})
        if account.startswith('usr') or FAIL == 'no-pass':
            password = decode64(urllib.parse.unquote(urllib.parse.unquote(fields.get('ssoPwd', ''))))
            if fields.get('ssoAccount') != TARGET_USER or password != TARGET_PASSWORD: return self.json({'errorMessage': '目标账号或密码错误'})
        elif fields.get('ssoAccount') != 'undefined' or fields.get('ssoPwd') != 'undefined':
            # What the page's getSsoCmdData/getSsoFtpData send when called with "" (func[0] is undefined).
            return self.json({'errorMessage': '代填参数不对'})
        with lock: stats['targets'].append({'resource': resource['fortResourceName'], 'account': account, 'files': files})
        return self.json({'fortSsoVoQuery': {'sid': SID, 'fortAccountId': account, 'fortResourceIp': resource['fortResourceIp'], 'fortAccountPassword': ''}, 'success': 'success'})
    def p_sso_is_no_pass(self, form, q, raw):
        if not self.need(): return
        if form.get('fortIp') != '127.0.0.1' or not form.get('accountId', '').startswith('acc'): return self.json({'errorMessage': 'is_no_pass'})
        with lock: stats['noPass'].append(form['accountId'])
        return self.json({'isNoPass': FAIL == 'no-pass', 'userLoginMethod': '0'})
    def p_sso_get_sso_cmd(self, form, q, raw): return self.sso(raw, False)
    def p_sso_get_sso_ftp(self, form, q, raw): return self.sso(raw, True)
    def p_process_set_double_approval_sid(self, form, q, raw):
        if not self.need(): return
        if self.headers.get('action_token') != session['action']:
            with lock: stats['badToken'].append('action_token')
            return self.json({'errorMessage': '操作令牌无效'})
        with lock: stats['registered'].append(form.get('sid')); session['action'] = 'action-%d' % (len(stats['registered']) + 2)
        return self.json({'success': 'success'}, headers={'action_token': session['action']})

def main():
    folder, fingerprint = certificate()
    server = http.server.ThreadingHTTPServer(('127.0.0.1', 0), Portal)
    context = ssl.SSLContext(ssl.PROTOCOL_TLS_SERVER); context.load_cert_chain(os.path.join(folder, 'cert.pem'), os.path.join(folder, 'key.pem'))
    server.socket = context.wrap_socket(server.socket, server_side=True)
    threading.Thread(target=server.serve_forever, daemon=True).start()
    print(json.dumps({'port': server.server_address[1], 'fingerprint': fingerprint, 'seed': base64.b32encode(SEED).decode()}), flush=True)
    for line in sys.stdin:
        command = line.strip()
        if command == 'stats':
            with lock: print(json.dumps(stats, ensure_ascii=False), flush=True)
        elif command == 'stop': break
    server.shutdown()

if __name__ == '__main__': main()
