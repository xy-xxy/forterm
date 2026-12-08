#!/usr/bin/env python3
"""A stand-in for a YAB (/3.0/) cloud bastion portal, for Studio's tests: 127.0.0.1 only, an ECDSA P-256 certificate
made at start (CN=127.0.0.1), synthetic users and resources. Checks the IqIL AES-128-CBC envelope, session cookie,
timestamp and one-time 64-hex nonce of every call after authService/config.

Prints one JSON line {"port", "fingerprint"} and then answers commands on stdin:
  "stats", "expire-http", "expire-code", "stop".
Environment:
  YAB_ENCRYPT: "1" (default, constant.encrpt = 1) or "0" (constant.encrpt = 0, plaintext JSON bodies).
  YAB_RDP_METHOD: "2" (default, MSTSC) or "1"/"0" (H5).
  YAB_REQUIRE_CONFIG_NONCE: "0" (default) or "1" (require timestamp + nonce even on initial authService/config, returning HTTP 400 + Date).
  YAB_FAIL: "", "vcode", "need-verify", "edit-pwd", "cookie-only-edit-pwd", "post-login-config",
            "bind-token", "advise-token", "expired", "code-expired", "double-auth", "no-rdp-client",
            "login-http-400", "config-http-400-html", "config-no-timestamp",
            "login-delete-cookie-expires", "login-delete-cookie-maxage", "login-semi-before-path".
"""
import base64, datetime, hashlib, http.server, ipaddress, json, os, re, secrets, shutil, ssl, sys, tempfile, threading, time, urllib.parse
from cryptography import x509
from cryptography.hazmat.primitives import hashes, padding, serialization
from cryptography.hazmat.primitives.asymmetric import ec
from cryptography.hazmat.primitives.ciphers import Cipher, algorithms, modes
from cryptography.x509.oid import NameOID

DEFAULT_SEC_KEY = 'EkLWDIjRJlC1lB9s'
IV_ALPHABET = 'ABCDEFGHJKMNPQRSTWXYZabcdefhijkmnprstwxyz2345678'
TOKEN_ALPHABET = 'ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789'
USER, PASSWORD, TARGET_PASSWORD = 'synthetic-user', 'synthetic-password', 'synthetic-target'

YAB_ENCRYPT = os.getenv('YAB_ENCRYPT', '1')
YAB_RDP_METHOD = os.getenv('YAB_RDP_METHOD', '2')
YAB_FAIL = os.getenv('YAB_FAIL', '')
YAB_REQUIRE_CONFIG_NONCE = os.getenv('YAB_REQUIRE_CONFIG_NONCE', '0') == '1'

HEX64_RE = re.compile(r'^[0-9a-f]{64}$')
INT_RE = re.compile(r'^-?\d+$')


def encrypt_yab(plaintext: str, key: str = DEFAULT_SEC_KEY) -> str:
    key_bytes = key.encode('utf-8')
    if len(key_bytes) != 16:
        raise ValueError('key must be 16 UTF-8 bytes')
    iv = ''.join(secrets.choice(IV_ALPHABET) for _ in range(16))
    padder = padding.PKCS7(128).padder()
    padded = padder.update(plaintext.encode('utf-8')) + padder.finalize()
    enc = Cipher(algorithms.AES(key_bytes), modes.CBC(iv.encode('utf-8'))).encryptor()
    ct = base64.b64encode(enc.update(padded) + enc.finalize()).decode('ascii')
    return iv[:8] + ct[:8] + iv[8:16] + ct[8:]


def decrypt_yab(cipher: str, key: str = DEFAULT_SEC_KEY) -> str:
    if not isinstance(cipher, str) or len(cipher) < 24:
        raise ValueError('cipher too short')
    if cipher.startswith('"') or cipher.endswith('"') or cipher.lstrip().startswith('"'):
        raise ValueError('cipher must not be a JSON-quoted string')
    key_bytes = key.encode('utf-8')
    iv = cipher[:8] + cipher[16:24]
    ct = cipher[8:16] + cipher[24:]
    if not iv.isascii() or len(iv) != 16 or len(key_bytes) != 16:
        raise ValueError('invalid key or IV')
    try:
        raw = base64.b64decode(ct.encode('ascii'), validate=True)
    except Exception as exc:
        raise ValueError('invalid base64') from exc
    if not raw or len(raw) % 16 != 0:
        raise ValueError('invalid AES block length')
    try:
        dec = Cipher(algorithms.AES(key_bytes), modes.CBC(iv.encode('utf-8'))).decryptor()
        padded = dec.update(raw) + dec.finalize()
        unpadder = padding.PKCS7(128).unpadder()
        plain = unpadder.update(padded) + unpadder.finalize()
        return plain.decode('utf-8')
    except Exception as exc:
        raise ValueError('decryption failed') from exc


def make_account(acc_id: int, name: str, login_type: int) -> dict:
    return {
        'id': acc_id,
        'name': name,
        'loginType': login_type,
        'isRelateServerGroup': 0,
        'needDynamicTokenAuth': 0,
        'doubleAuth': 0,
        'adDomain': '',
    }


RESOURCES = [
    {
        'id': 400 + i,
        'name': f'synthetic-rdp-{i:02d}',
        'address': f'192.0.2.{i}',
        'port': 3389,
        'protocol': 2,
        'accounts': [
            make_account(500 + i, '[Empty]', 2),
            make_account(600 + i, 'OpsPreset', 2),
            make_account(700 + i, 'AutoAdmin', 1),
        ],
    }
    for i in range(1, 22)
] + [
    {
        'id': 400 + i,
        'name': f'synthetic-ssh-{i:02d}',
        'address': f'192.0.2.{i}',
        'port': 22,
        'protocol': 1,
        'accounts': [
            make_account(500 + i, 'root', 1),
        ],
    }
    for i in range(22, 24)
]

lock = threading.Lock()
stats = {
    'calls': [],
    'badHeaders': [],
    'badEncryption': [],
    'configNonceRejects': 0,
    'logins': 0,
    'logouts': 0,
    'searches': [],
    'opened': [],
}
session = {
    'issued_timestamp': False,
    'cookie': None,
    'token': None,
    'expired_mode': None,
}
used_nonces = set()


def is_plain_int(value) -> bool:
    return isinstance(value, int) and not isinstance(value, bool)


def heart_count() -> dict:
    return {'notification': 0, 'toast': 0, 'task': 0, 'timestamp': int(time.time() * 1000)}


def certificate():
    key = ec.generate_private_key(ec.SECP256R1())
    name = x509.Name([x509.NameAttribute(NameOID.COMMON_NAME, '127.0.0.1')])
    now = datetime.datetime.now(datetime.timezone.utc)
    cert = (
        x509.CertificateBuilder()
        .subject_name(name)
        .issuer_name(name)
        .public_key(key.public_key())
        .serial_number(x509.random_serial_number())
        .not_valid_before(now - datetime.timedelta(days=1))
        .not_valid_after(now + datetime.timedelta(days=30))
        .add_extension(x509.SubjectAlternativeName([x509.IPAddress(ipaddress.ip_address('127.0.0.1'))]), False)
        .sign(key, hashes.SHA256())
    )
    folder = tempfile.mkdtemp(prefix='yab-fixture-')
    with open(os.path.join(folder, 'cert.pem'), 'wb') as f:
        f.write(cert.public_bytes(serialization.Encoding.PEM))
    with open(os.path.join(folder, 'key.pem'), 'wb') as f:
        f.write(key.private_bytes(serialization.Encoding.PEM, serialization.PrivateFormat.PKCS8, serialization.NoEncryption()))
    return folder, hashlib.sha256(cert.public_bytes(serialization.Encoding.DER)).hexdigest()


class ReusableThreadingHTTPServer(http.server.ThreadingHTTPServer):
    daemon_threads = True


class YabPortal(http.server.BaseHTTPRequestHandler):
    protocol_version = 'HTTP/1.1'

    def log_message(self, *args):
        pass

    def send_raw(self, status, body, kind='application/json;charset=UTF-8', headers=None):
        data = body.encode('utf-8') if isinstance(body, str) else body
        self.send_response(status)
        self.send_header('Content-Type', kind)
        self.send_header('Content-Length', str(len(data)))
        for k, v in (headers or {}).items():
            self.send_header(k, v)
        self.end_headers()
        self.wfile.write(data)

    def reply(self, code, msg, data=None, status=200, headers=None):
        payload = {
            'code': code,
            'msg': msg,
            'data': {} if data is None else data,
            'heartCount': heart_count(),
        }
        self.send_raw(status, json.dumps(payload, ensure_ascii=False), headers=headers)

    def read_body(self) -> str:
        if 'chunked' in (self.headers.get('Transfer-Encoding') or '').lower():
            chunks = []
            while True:
                line = self.rfile.readline().split(b';', 1)[0].strip()
                size = int(line, 16) if line else 0
                if size == 0:
                    self.rfile.readline()
                    break
                chunks.append(self.rfile.read(size))
                self.rfile.read(2)
            return b''.join(chunks).decode('utf-8')
        length = int(self.headers.get('Content-Length') or 0)
        return self.rfile.read(length).decode('utf-8') if length > 0 else ''

    def parse_cookies(self):
        jar = {}
        has_duplicate = False
        for raw_header in (self.headers.get_all('Cookie') or []):
            for part in raw_header.split(';'):
                stripped = part.strip()
                if not stripped:
                    continue
                if '=' not in stripped:
                    has_duplicate = True
                    continue
                k, v = stripped.split('=', 1)
                k = k.strip()
                if k in jar:
                    has_duplicate = True
                jar[k] = v.strip()
        return jar, has_duplicate

    def cookies(self) -> dict:
        jar, _ = self.parse_cookies()
        return jar

    def auth_cookie(self):
        return self.cookies().get('YAB_AUTH_TOKEN')

    def check_browser_headers(self, path: str) -> bool:
        port = self.server.server_address[1]
        expected_origin = f'https://127.0.0.1:{port}'
        expected_referer = f'https://127.0.0.1:{port}/'
        accept = self.headers.get('Accept') or ''
        accept_lang = self.headers.get('Accept-Language') or ''
        content_type = self.headers.get('Content-Type') or ''
        user_agent = self.headers.get('User-Agent') or ''
        jar, has_dup_cookie = self.parse_cookies()
        ok = (
            not has_dup_cookie
            and self.headers.get('Origin') == expected_origin
            and self.headers.get('Referer') == expected_referer
            and accept == 'application/json, text/plain, */*'
            and accept_lang == 'zh-CN,zh;q=0.9'
            and content_type == 'application/json;charset=UTF-8'
            and jar.get('YAB_LANGUAGE') == '1'
            and user_agent.startswith('Mozilla/5.0')
        )
        if not ok:
            with lock:
                stats['badHeaders'].append(path)
            return False
        return True

    def check_replay_headers(self, path: str) -> str:
        ts_raw = self.headers.get('timestamp')
        nonce = self.headers.get('nonce')
        now_ms = int(time.time() * 1000)
        with lock:
            if not session['issued_timestamp'] and not YAB_REQUIRE_CONFIG_NONCE:
                if nonce and HEX64_RE.fullmatch(nonce):
                    used_nonces.add(nonce)
                return 'ok'
            if (
                YAB_REQUIRE_CONFIG_NONCE
                and not session['issued_timestamp']
                and path == '/3.0/authService/config'
                and ts_raw is None
                and nonce is None
            ):
                stats['configNonceRejects'] += 1
                return 'missing_config_nonce'
            ok = (
                ts_raw is not None
                and INT_RE.fullmatch(ts_raw.strip()) is not None
                and abs(int(ts_raw.strip()) - now_ms) <= 120_000
                and nonce is not None
                and HEX64_RE.fullmatch(nonce) is not None
                and nonce not in used_nonces
            )
            if not ok:
                stats['badHeaders'].append(path)
                return 'bad'
            used_nonces.add(nonce)
            return 'ok'

    def parse_plain_envelope(self, raw: str, path: str):
        trimmed = raw.lstrip()
        if not trimmed.startswith('{') or '\\u002b' in raw.lower():
            with lock:
                stats['badEncryption'].append(path)
            return None
        try:
            obj = json.loads(raw)
        except ValueError:
            with lock:
                stats['badEncryption'].append(path)
            return None
        if not isinstance(obj, dict) or obj.get('c') != {} or 'b' not in obj or not isinstance(obj['b'], dict):
            with lock:
                stats['badEncryption'].append(path)
            return None
        return obj['b']

    def parse_authed_envelope(self, raw: str, path: str, session_key: str):
        if YAB_ENCRYPT == '0':
            return self.parse_plain_envelope(raw, path)
        trimmed = raw.lstrip()
        if not raw or raw[:1] in ('{', '"') or trimmed[:1] in ('{', '"') or '\\u002b' in raw.lower():
            with lock:
                stats['badEncryption'].append(path)
            return None
        try:
            plain = decrypt_yab(raw, session_key)
            if '\\u002b' in plain.lower():
                raise ValueError('escaped plus in JSON')
            obj = json.loads(plain)
        except ValueError:
            with lock:
                stats['badEncryption'].append(path)
            return None
        if not isinstance(obj, dict) or obj.get('c') != {} or 'b' not in obj or not isinstance(obj['b'], dict):
            with lock:
                stats['badEncryption'].append(path)
            return None
        return obj['b']

    def do_GET(self):
        u = urllib.parse.urlsplit(self.path)
        with lock:
            stats['calls'].append('GET ' + u.path)
        if u.path.startswith('/3.0/') and self.check_replay_headers(u.path) != 'ok':
            return self.reply(51, '非法请求头')
        if u.path in ('/', '/index.html'):
            return self.send_raw(200, '<html><head><title>YAB</title></head><body><div id="app"></div></body></html>', 'text/html;charset=UTF-8')
        return self.send_raw(404, 'not found', 'text/plain;charset=UTF-8')

    def do_POST(self):
        u = urllib.parse.urlsplit(self.path)
        try:
            raw = self.read_body()
        except UnicodeDecodeError:
            with lock:
                stats['calls'].append('POST ' + u.path)
                stats['badEncryption'].append(u.path)
            return self.reply(30001, '报文编码错误')
        with lock:
            stats['calls'].append('POST ' + u.path)
        if not u.path.startswith('/3.0/'):
            return self.send_raw(404, 'not found', 'text/plain;charset=UTF-8')
        if not self.check_browser_headers(u.path):
            return self.send_raw(400, json.dumps({'code': 400, 'message': '缺少必要请求头'}, ensure_ascii=False))
        replay_state = self.check_replay_headers(u.path)
        if replay_state == 'missing_config_nonce':
            return self.send_raw(400, json.dumps({'code': 400, 'message': "Required request header 'timestamp' is not present"}, ensure_ascii=False))
        if replay_state != 'ok':
            with lock:
                issued = session['issued_timestamp']
            if YAB_REQUIRE_CONFIG_NONCE and not issued:
                return self.send_raw(400, json.dumps({'code': 400, 'message': '非法时间戳或重放头'}, ensure_ascii=False))
            return self.reply(51, '非法请求头')

        if u.path in ('/3.0/authService/config', '/3.0/authService/login'):
            b = self.parse_plain_envelope(raw, u.path)
            if b is None:
                return self.reply(30001, '报文格式错误')
            if u.path == '/3.0/authService/config':
                return self.handle_config(b)
            return self.handle_login(b, u.path)

        cookie = self.auth_cookie()
        with lock:
            expected_cookie = session['cookie']
            token = session['token']
            expired_mode = session['expired_mode']
        if not expected_cookie or cookie != expected_cookie:
            return self.reply(401, '未登录或会话已失效', status=401)

        if token is None:
            if u.path != '/3.0/profileService/logout':
                return self.reply(401, '未登录或会话已失效', status=401)
            if self.parse_plain_envelope(raw, u.path) is None:
                return self.reply(30001, '报文格式错误')
            return self.handle_logout()

        b = self.parse_authed_envelope(raw, u.path, token[8:24])
        if b is None:
            return self.reply(30001, '报文解密失败')

        if u.path == '/3.0/profileService/logout':
            return self.handle_logout()

        if YAB_FAIL == 'expired' or expired_mode == 'http':
            return self.reply(401, '会话已过期', status=401)
        if YAB_FAIL == 'code-expired' or expired_mode == 'code':
            return self.reply(1000, '会话已过期')

        if u.path == '/3.0/hostOpsService/hostOpsList':
            return self.handle_host_ops_list(b)
        if u.path == '/3.0/hostOpsService/hostWebOpsConfigLoadDetail':
            return self.handle_web_ops_config(b)
        if u.path == '/3.0/hostOpsService/loginResource':
            return self.handle_login_resource(b, u.path)
        return self.reply(404, '接口不存在', status=404)

    def handle_config(self, _b: dict):
        if YAB_FAIL == 'config-http-400-html':
            return self.send_raw(
                400,
                '<html><head><title>400 Bad Request - Gateway 198.51.100.77 https://198.51.100.77:8443/waf?k=sec_tok_1234567890abcdef</title></head><body>blocked</body></html>',
                'text/html;charset=UTF-8',
            )
        if YAB_FAIL == 'config-no-timestamp':
            return self.send_raw(
                200,
                json.dumps({
                    'code': 0,
                    'msg': '成功',
                    'data': {'constant': {'encrpt': 1, 'isNeedVCode': 0}, 'sys': {}},
                }, ensure_ascii=False),
            )
        with lock:
            session['issued_timestamp'] = True
            has_cookie = session['cookie'] is not None
        if YAB_FAIL == 'post-login-config' and has_cookie:
            return self.reply(500, '服务器内部错误', status=500)
        return self.reply(0, '成功', {
            'constant': {
                'encrpt': 0 if YAB_ENCRYPT == '0' else 1,
                'isNeedVCode': 1 if YAB_FAIL == 'vcode' else 0,
            },
            'sys': {},
        })

    def handle_login(self, b: dict, path: str):
        if YAB_FAIL == 'login-http-400':
            return self.send_raw(
                400,
                '\ufeff' + json.dumps({
                    'status': 400,
                    'error': 'Bad Request',
                    'message': 'Missing header at https://198.51.100.42:8443/3.0/authService/login from 198.51.100.99 pwd=Secret12 token=AbCdEfGh1234567890SecretTokenXYZ',
                }, ensure_ascii=False),
            )
        username = b.get('username')
        pwd_cipher = b.get('pwd')
        if not isinstance(username, str) or not isinstance(pwd_cipher, str):
            with lock:
                stats['badEncryption'].append(path)
            return self.reply(301, '用户名或密码错误')
        try:
            pwd_plain = decrypt_yab(pwd_cipher, DEFAULT_SEC_KEY)
        except ValueError:
            with lock:
                stats['badEncryption'].append(path)
            return self.reply(301, '用户名或密码错误')
        if YAB_FAIL == 'login-delete-cookie-expires':
            return self.reply(304, '请输入图形验证码', {}, headers={
                'Set-Cookie': 'YAB_AUTH_TOKEN=deleted_by_expires_token_value; Path=/; Expires=Thu, 01 Jan 1970 00:00:00 GMT; ; Secure; HttpOnly',
            })
        if YAB_FAIL == 'login-delete-cookie-maxage':
            return self.reply(304, '请输入图形验证码', {}, headers={
                'Set-Cookie': 'YAB_AUTH_TOKEN=deleted_by_maxage_token_value; Path=/; Max-Age=0; ; Secure; HttpOnly',
            })
        if YAB_FAIL == 'need-verify':
            return self.reply(304, '请输入图形验证码')
        if username != USER or pwd_plain != PASSWORD:
            return self.reply(301, '用户名或密码错误')

        cookie = ''.join(secrets.choice(TOKEN_ALPHABET) for _ in range(80))
        set_cookie_val = (
            f'YAB_AUTH_TOKEN={cookie}; ; Path=/; secure; Secure; HttpOnly'
            if YAB_FAIL == 'login-semi-before-path'
            else f'YAB_AUTH_TOKEN={cookie}; Path=/; secure; ; Secure; HttpOnly'
        )
        headers = {'Set-Cookie': set_cookie_val}
        if YAB_FAIL == 'cookie-only-edit-pwd':
            with lock:
                session['cookie'] = cookie
                session['token'] = None
                session['expired_mode'] = None
                stats['logins'] += 1
            return self.reply(324, '请修改密码', {}, headers=headers)

        token = ''.join(secrets.choice(TOKEN_ALPHABET) for _ in range(80))
        with lock:
            session['cookie'] = cookie
            session['token'] = token
            session['expired_mode'] = None
            stats['logins'] += 1
        data = {'token': token, 'profile': {'username': USER}}
        if YAB_FAIL == 'edit-pwd':
            return self.reply(324, '首次登录请修改密码', data, headers=headers)
        if YAB_FAIL == 'bind-token':
            return self.reply(345, '请先绑定手机令牌', data, headers=headers)
        if YAB_FAIL == 'advise-token':
            return self.reply(347, '建议绑定手机令牌', data, headers=headers)
        return self.reply(0, '成功', data, headers=headers)

    def handle_host_ops_list(self, b: dict):
        page = b.get('page', 1)
        page_size = b.get('pageSize', 10)
        if not is_plain_int(page) or not is_plain_int(page_size) or page < 1 or page_size < 1:
            return self.reply(30001, '分页参数错误')
        s_value = b.get('sValue')
        if s_value is not None and not isinstance(s_value, str):
            return self.reply(30001, '搜索参数错误')
        if s_value:
            if b.get('sKey') != '':
                return self.reply(30001, '搜索字段错误')
            with lock:
                stats['searches'].append(s_value)
            needle = s_value.lower()
            filtered = [r for r in RESOURCES if needle in r['name'].lower() or needle in r['address'].lower()]
        else:
            if 'sKey' in b and b['sKey'] != '':
                return self.reply(30001, '搜索字段错误')
            filtered = list(RESOURCES)
        start = (page - 1) * page_size
        page_rows = filtered[start:start + page_size]
        return self.reply(0, '成功', {'total': len(filtered), 'rows': page_rows})

    def handle_web_ops_config(self, b: dict):
        if b != {}:
            return self.reply(30001, '参数错误')
        return self.reply(0, '成功', {
            'ftpOrSftp': {'opsMethod': 'H5'},
            'ssh': {'opsMethod': 'H5'},
            'rdp': {'adminConsole': 1, 'desktopSize': 1, 'opsMethod': int(YAB_RDP_METHOD)},
        })

    def open_ticket_data(self, res_id: int) -> dict:
        if YAB_FAIL == 'no-rdp-client':
            return {'ids': [encrypt_yab('session-only', DEFAULT_SEC_KEY)]}
        rdp_client = encrypt_yab('rdp-ticket-' + str(res_id) + '-' + ('x' * 280), DEFAULT_SEC_KEY)
        return {
            'rdpClient': rdp_client,
            'ids': [encrypt_yab('sess-' + ('y' * 40), DEFAULT_SEC_KEY)],
        }

    def handle_login_resource(self, b: dict, path: str):
        ids = b.get('ids')
        rel = b.get('relAccountsInfo')
        if (
            not isinstance(ids, list)
            or len(ids) != 1
            or not is_plain_int(ids[0])
            or not isinstance(rel, list)
            or len(rel) != 1
            or not isinstance(rel[0], dict)
        ):
            return self.reply(30002, '无权限')
        info = rel[0]
        res_id = info.get('resourceId')
        account_id = info.get('accountId')
        login_type = info.get('loginType')
        if not (is_plain_int(res_id) and is_plain_int(account_id) and is_plain_int(login_type)):
            return self.reply(30002, '无权限')
        res = next((r for r in RESOURCES if r['id'] == res_id), None)
        acc = next((a for a in (res['accounts'] if res else []) if a['id'] == account_id), None)
        expected_rel = [{'resourceId': res_id, 'loginType': acc['loginType'], 'accountId': account_id}] if acc else None
        if res is None or acc is None or ids != [account_id] or rel != expected_rel:
            return self.reply(30002, '无权限')

        if YAB_FAIL == 'double-auth':
            return self.reply(911, '需要双人授权')

        if acc['loginType'] == 1:
            with lock:
                stats['opened'].append({
                    'resourceId': res_id,
                    'accountId': account_id,
                    'account': acc['name'],
                    'manual': False,
                })
            return self.reply(0, '成功', self.open_ticket_data(res_id))

        if 'account' not in b:
            return self.reply(912, '请输入目标主机账号和密码')

        release_flag = b.get('isReleaseResLogin')
        target_acc = b.get('account')
        pwd_cipher = b.get('pwd')
        if not isinstance(pwd_cipher, str):
            with lock:
                stats['badEncryption'].append(path)
            return self.reply(913, '目标主机凭据错误')
        try:
            target_pwd = decrypt_yab(pwd_cipher, DEFAULT_SEC_KEY)
        except ValueError:
            with lock:
                stats['badEncryption'].append(path)
            return self.reply(913, '目标主机凭据错误')

        acc_ok = (
            isinstance(target_acc, str)
            and (target_acc == 'OpsPreset' if acc['name'] == 'OpsPreset' else len(target_acc.strip()) > 0)
        )
        if not (is_plain_int(release_flag) and release_flag == 1 and acc_ok and target_pwd == TARGET_PASSWORD):
            return self.reply(913, '目标主机凭据错误')

        with lock:
            stats['opened'].append({
                'resourceId': res_id,
                'accountId': account_id,
                'account': target_acc,
                'manual': True,
            })
        return self.reply(0, '成功', self.open_ticket_data(res_id))

    def handle_logout(self):
        with lock:
            stats['logouts'] += 1
            session['cookie'] = None
            session['token'] = None
            session['expired_mode'] = None
            session['issued_timestamp'] = False
        return self.reply(0, '成功', headers={
            'Set-Cookie': 'YAB_AUTH_TOKEN=; Path=/; Expires=Thu, 01 Jan 1970 00:00:00 GMT; ; Max-Age=0; Secure; HttpOnly',
        })


def main():
    folder, fingerprint = certificate()
    try:
        server = ReusableThreadingHTTPServer(('127.0.0.1', 0), YabPortal)
        context = ssl.SSLContext(ssl.PROTOCOL_TLS_SERVER)
        context.load_cert_chain(os.path.join(folder, 'cert.pem'), os.path.join(folder, 'key.pem'))
        server.socket = context.wrap_socket(server.socket, server_side=True)
        threading.Thread(target=server.serve_forever, daemon=True).start()
        print(json.dumps({'port': server.server_address[1], 'fingerprint': fingerprint}), flush=True)
        for line in sys.stdin:
            command = line.strip()
            if command == 'stats':
                with lock:
                    print(json.dumps(stats, ensure_ascii=False), flush=True)
            elif command == 'expire-http':
                with lock:
                    session['expired_mode'] = 'http'
                print(json.dumps({'ok': True}), flush=True)
            elif command == 'expire-code':
                with lock:
                    session['expired_mode'] = 'code'
                print(json.dumps({'ok': True}), flush=True)
            elif command == 'stop':
                break
        server.shutdown()
        server.server_close()
    finally:
        shutil.rmtree(folder, ignore_errors=True)


if __name__ == '__main__':
    main()
