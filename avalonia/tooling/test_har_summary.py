#!/usr/bin/env python3
"""Unit tests for har-summary.py using synthetic in-memory HAR fixtures in external temp directories."""
import base64, json, os, re, subprocess, sys, tempfile, unittest

TOOLING_DIR = os.path.dirname(os.path.abspath(__file__))
HAR_SUMMARY = os.path.join(TOOLING_DIR, 'har-summary.py')
REPO_ROOT = os.path.realpath(os.path.join(TOOLING_DIR, '..', '..'))


def external_tempdir():
    base = tempfile.gettempdir()
    try: in_repo = os.path.commonpath([REPO_ROOT, os.path.realpath(base)]) == REPO_ROOT
    except ValueError: in_repo = False
    if in_repo:
        base = '/tmp' if os.path.isdir('/tmp') else os.path.dirname(REPO_ROOT)
    return tempfile.TemporaryDirectory(dir=base, prefix='forterm-har-summary-test-')


def make_entry(url, status=200, method='GET', mime='text/plain', text='', encoding=None,
               started='2026-12-05T00:00:00.000Z', req_headers=None, res_headers=None,
               req_cookies=None, res_cookies=None, post_data=None):
    content = {'mimeType': mime, 'text': text}
    if encoding: content['encoding'] = encoding
    entry = {
        'startedDateTime': started,
        'request': {
            'method': method,
            'url': url,
            'headers': req_headers or [],
            'cookies': req_cookies or [],
        },
        'response': {
            'status': status,
            'headers': res_headers or [],
            'cookies': res_cookies or [],
            'content': content,
        },
    }
    if post_data is not None: entry['request']['postData'] = post_data
    return entry


class HarSummaryTests(unittest.TestCase):
    def setUp(self):
        self._tmp = external_tempdir()
        self.tmp = os.path.realpath(self._tmp.name)
        self.assertNotEqual(os.path.commonpath([REPO_ROOT, self.tmp]), REPO_ROOT)

    def tearDown(self):
        self._tmp.cleanup()

    def run_cli(self, *args):
        return subprocess.run([sys.executable, HAR_SUMMARY, *args], capture_output=True, text=True)

    def test_legacy_two_arg_summary_and_redaction(self):
        har_path = os.path.join(self.tmp, 'recording.har')
        sum_path = os.path.join(self.tmp, 'summary.txt')
        har = {'log': {'entries': [
            make_entry(
                'https://portal.example.invalid:8443/fort/login.html',
                started='2026-12-05T00:00:00.000Z',
                mime='text/html; charset=utf-8',
                text='<html><body><form action="/fort/login/do_login"><input name="username"><input name="pwd"></form>'
                     '<a href="xshell://synthetic_ticket:synthetic_pass@198.51.100.10:2222">launch</a></body></html>',
            ),
            make_entry(
                'https://portal.example.invalid:8443/fort/trust/js/app.js',
                started='2026-12-05T00:00:00.050Z',
                mime='application/javascript',
                text='var x = 1;',
            ),
            make_entry(
                'https://portal.example.invalid:8443/fort/login/do_login?tenant=mycorp',
                method='POST',
                started='2026-12-05T00:00:00.120Z',
                req_headers=[
                    {'name': 'User-Agent', 'value': 'Mozilla/5.0'},
                    {'name': 'Sec-Fetch-Mode', 'value': 'cors'},
                    {'name': ':authority', 'value': 'portal.example.invalid:8443'},
                    {'name': 'rd1', 'value': 'SYNTHETIC_RD1_SIG'},
                    {'name': 'rd2', 'value': 'SYNTHETIC_RD2_SIG'},
                    {'name': 'access_token', 'value': 'SYNTHETIC_TOKEN_ABCDEF123456'},
                ],
                req_cookies=[{'name': 'JSESSIONID_99887766', 'value': 'SYNTHETIC_COOKIE_VAL_555'}],
                post_data={
                    'mimeType': 'application/x-www-form-urlencoded',
                    'text': 'username=synthetic_admin&pwd=SYNTHETIC_PWD_987654&flag=2',
                },
                res_headers=[{'name': 'action_token', 'value': 'ROTATING_SECRET_888'}],
                res_cookies=[{'name': 'FORT_SESS_12345678', 'value': 'NEW_COOKIE_SECRET_777', 'httpOnly': True}],
                mime='application/json',
                text=json.dumps({
                    'status': 'ok',
                    'fortOperationsProtocolName': 'SSH2|SFTP',
                    'fortResourceIp': '203.0.113.20',
                    'launchUrl': 'ssh://0f8fad5b-d9cb-469f-a165-70867728950e:SYNTHETIC_LAUNCH_PASS@192.0.2.30:2222',
                }),
            ),
        ]}}
        with open(har_path, 'w', encoding='utf-8') as f: json.dump(har, f)

        res = self.run_cli(har_path, sum_path)
        self.assertEqual(res.returncode, 0, res.stderr)
        self.assertIn('已写入', res.stdout)
        self.assertIn('2 个请求', res.stdout)

        with open(sum_path, encoding='utf-8') as f: summary = f.read()
        self.assertIn('请求 2 个（另有静态文件 1 个，没有列出）', summary)
        self.assertIn('https://‹门户›/fort/', summary)
        self.assertIn('请求头（只列名字）：access_token, rd1, rd2', summary)
        self.assertNotIn('User-Agent', summary)
        self.assertIn('JSESSIONID_{数字}', summary)
        self.assertIn('FORT_SESS_{数字}（HttpOnly）', summary)
        self.assertIn('返回头（只列名字）：action_token', summary)
        self.assertIn('网址(ssh://‹票据›:‹密码›@‹地址›:‹端口›)', summary)
        self.assertIn('含启动地址 xshell', summary)
        self.assertIn('SSH2|SFTP', summary)

        for secret in (
            'portal.example.invalid', '198.51.100.10', '203.0.113.20', '192.0.2.30',
            'SYNTHETIC_PWD_987654', 'SYNTHETIC_TOKEN_ABCDEF123456', 'SYNTHETIC_COOKIE_VAL_555',
            'NEW_COOKIE_SECRET_777', 'ROTATING_SECRET_888', 'SYNTHETIC_RD1_SIG',
            '0f8fad5b-d9cb-469f-a165-70867728950e', 'SYNTHETIC_LAUNCH_PASS',
            'synthetic_admin', 'synthetic_ticket', 'synthetic_pass', 'mycorp',
        ):
            self.assertNotIn(secret, summary)
            self.assertNotIn(secret, res.stdout)

    def test_corrupt_empty_zero_and_invalid_json_diagnostics(self):
        sum_path = os.path.join(self.tmp, 'out.txt')

        # 1. Empty file (0 bytes)
        empty_har = os.path.join(self.tmp, 'empty.har')
        open(empty_har, 'wb').close()
        res = self.run_cli(empty_har, sum_path)
        self.assertEqual(res.returncode, 1)
        self.assertIn('0 字节', res.stderr)
        self.assertFalse(os.path.exists(sum_path))

        # 2. All-0x00 file (simulating broken export)
        zero_har = os.path.join(self.tmp, 'zeroes.har')
        with open(zero_har, 'wb') as f: f.write(b'\x00' * 4096)
        res = self.run_cli(zero_har, sum_path)
        self.assertEqual(res.returncode, 1)
        self.assertIn('0x00', res.stderr)
        self.assertIn('4096', res.stderr)
        self.assertIn('Preserve log', res.stderr)
        self.assertIn('Save all as HAR with content', res.stderr)
        self.assertIn('{', res.stderr)

        # 3. Leading 0x00 followed by text containing secret marker
        lead_zero_har = os.path.join(self.tmp, 'lead_zero.har')
        with open(lead_zero_har, 'wb') as f: f.write(b'\x00\x00{"secret":"NEVER_ECHO_MARKER_01"}')
        res = self.run_cli(lead_zero_har, sum_path)
        self.assertEqual(res.returncode, 1)
        self.assertIn('0x00', res.stderr)
        self.assertNotIn('NEVER_ECHO_MARKER_01', res.stderr + res.stdout)

        # 4. Invalid JSON must not echo raw content
        bad_json_har = os.path.join(self.tmp, 'bad.har')
        with open(bad_json_har, 'w', encoding='utf-8') as f:
            f.write('{"log": {"entries": ["NEVER_ECHO_MARKER_02"')
        res = self.run_cli(bad_json_har, sum_path)
        self.assertEqual(res.returncode, 1)
        self.assertIn('JSON', res.stderr)
        self.assertNotIn('NEVER_ECHO_MARKER_02', res.stderr + res.stdout)

        # 5. Broken HAR structure must not echo raw content
        bad_struct_har = os.path.join(self.tmp, 'bad_struct.har')
        with open(bad_struct_har, 'w', encoding='utf-8') as f:
            json.dump({'unexpected': 'NEVER_ECHO_MARKER_03'}, f)
        res = self.run_cli(bad_struct_har, sum_path)
        self.assertEqual(res.returncode, 1)
        self.assertIn('log.entries', res.stderr)
        self.assertNotIn('NEVER_ECHO_MARKER_03', res.stderr + res.stdout)

        # 6. UTF-8 with BOM (utf-8-sig) valid HAR succeeds
        bom_har = os.path.join(self.tmp, 'bom.har')
        with open(bom_har, 'wb') as f:
            f.write(json.dumps({'log': {'entries': []}}).encode('utf-8-sig'))
        res = self.run_cli(bom_har, sum_path)
        self.assertEqual(res.returncode, 0, res.stderr)
        self.assertTrue(os.path.exists(sum_path))

    def test_scripts_inside_repo_rejected_before_creating_anything(self):
        har_path = os.path.join(self.tmp, 'valid.har')
        sum_path = os.path.join(self.tmp, 'summary.txt')
        with open(har_path, 'w', encoding='utf-8') as f:
            json.dump({'log': {'entries': [
                make_entry('https://portal.example.invalid/js/login.js', mime='application/javascript', text='var a = 1;'),
            ]}}, f)

        in_repo_sub = os.path.join(REPO_ROOT, 'avalonia', 'tooling', '_never_created_har_scripts_test_')
        self.assertFalse(os.path.exists(in_repo_sub))

        res = self.run_cli(har_path, sum_path, '--scripts', in_repo_sub)
        self.assertEqual(res.returncode, 2)
        self.assertIn('仓库目录之外', res.stderr)
        self.assertFalse(os.path.exists(in_repo_sub))
        self.assertFalse(os.path.exists(sum_path))

        # Direct REPO_ROOT and symlink pointing into REPO_ROOT must also be rejected
        res_root = self.run_cli('--scripts', REPO_ROOT, har_path, sum_path)
        self.assertEqual(res_root.returncode, 2)
        self.assertIn('仓库目录之外', res_root.stderr)

        symlink_in_tmp = os.path.join(self.tmp, 'link_to_repo')
        os.symlink(in_repo_sub, symlink_in_tmp)
        res_link = self.run_cli('--scripts', symlink_in_tmp, har_path, sum_path)
        self.assertEqual(res_link.returncode, 2)
        self.assertFalse(os.path.exists(in_repo_sub))

        # Case-insensitive filesystem bypass check (e.g., macOS default APFS / Windows)
        swapped_repo = os.path.join(os.path.dirname(REPO_ROOT), os.path.basename(REPO_ROOT).swapcase())
        if swapped_repo != REPO_ROOT and os.path.exists(swapped_repo) and os.path.samefile(REPO_ROOT, swapped_repo):
            case_sub = os.path.join(swapped_repo, 'avalonia', 'tooling', '_never_created_case_variant_test_')
            real_case_sub = os.path.join(REPO_ROOT, 'avalonia', 'tooling', '_never_created_case_variant_test_')
            self.assertFalse(os.path.exists(real_case_sub))
            res_case = self.run_cli('--scripts', case_sub, har_path, sum_path)
            self.assertEqual(res_case.returncode, 2)
            self.assertIn('仓库目录之外', res_case.stderr)
            self.assertFalse(os.path.exists(real_case_sub))

        # macOS APFS firmlink (/System/Volumes/Data/...) bypass check
        firmlink_repo = '/System/Volumes/Data' + REPO_ROOT
        if os.path.exists(firmlink_repo) and os.path.samefile(REPO_ROOT, firmlink_repo):
            firm_sub = os.path.join(firmlink_repo, 'avalonia', 'tooling', '_never_created_firmlink_test_')
            real_firm_sub = os.path.join(REPO_ROOT, 'avalonia', 'tooling', '_never_created_firmlink_test_')
            self.assertFalse(os.path.exists(real_firm_sub))
            res_firm = self.run_cli('--scripts', firm_sub, har_path, sum_path)
            self.assertEqual(res_firm.returncode, 2)
            self.assertIn('仓库目录之外', res_firm.stderr)
            self.assertFalse(os.path.exists(real_firm_sub))

    def test_scripts_extraction_whitelist_traversal_and_manifest_redaction(self):
        har_path = os.path.join(self.tmp, 'portal.har')
        sum_plain = os.path.join(self.tmp, 'summary_plain.txt')
        sum_with_scripts = os.path.join(self.tmp, 'summary_scripts.txt')
        scripts_dir_after = os.path.join(self.tmp, 'extracted_after', 'sub')
        scripts_dir_before = os.path.join(self.tmp, 'extracted_before')

        b64_js_source = 'function openSso() { return "中文测试脚本"; }\n'
        b64_js_encoded = base64.b64encode(b64_js_source.encode('utf-8')).decode('ascii')
        long_js_name = '198.51.100.77_' + ('chunk_' * 20) + '.js'

        har = {'log': {'entries': [
            # 1. Valid 200 .js
            make_entry(
                'https://portal.example.invalid:8443/fort/trust/js/login.js',
                started='2026-12-05T00:00:01.000Z',
                mime='application/javascript',
                text='var loginFlow = 1;\n',
            ),
            # 2. Valid 200 .js with short & sensitive query params + base64 body
            make_entry(
                'https://cdn.example.invalid/fort/trust/js/sso-list.js?org=mycorp&v=42&token=SYNTHETIC_JS_QUERY_SECRET&ip=198.51.100.88',
                started='2026-12-05T00:00:02.000Z',
                mime='text/javascript; charset=utf-8',
                text=b64_js_encoded,
                encoding='base64',
            ),
            # 3. Path traversal in URL path -> flattened safely
            make_entry(
                'https://198.51.100.77:9443/static/..%2f..%2f..%2fescaped_name.js?sid=SYNTHETIC_TRAVERSAL_SID',
                started='2026-12-05T00:00:03.000Z',
                mime='application/x-javascript',
                text='var flat = true;',
            ),
            # 4. IP + overlong filename + uppercase .JS -> scrubbed, capped <= 80 chars, normalized to .js
            make_entry(
                f'https://198.51.100.77:9443/static/{long_js_name[:-3]}.JS',
                started='2026-12-05T00:00:04.000Z',
                mime='application/javascript',
                text='var bounded = 99;',
            ),
            # 5. Domain-named .js and .min.js -> domain stripped to 'host', while normal jquery-3.6.0.min.js stays intact
            make_entry(
                'https://portal.corp.invalid:8443/fort/js/portal.corp.invalid.js',
                started='2026-12-05T00:00:04.100Z',
                mime='application/javascript',
                text='var hostNamed = 1;\n',
            ),
            make_entry(
                'https://portal.corp.invalid:8443/fort/js/portal.corp.invalid.min.js',
                started='2026-12-05T00:00:04.200Z',
                mime='application/javascript',
                text='var hostMin = 2;\n',
            ),
            make_entry(
                'https://portal.corp.invalid:8443/fort/js/jquery-3.6.0.min.js',
                started='2026-12-05T00:00:04.300Z',
                mime='application/javascript',
                text='var jq = 3;\n',
            ),
            # --- Everything below MUST be skipped ---
            # 304 Not Modified .js
            make_entry(
                'https://portal.example.invalid:8443/fort/trust/js/cached.js',
                status=304,
                started='2026-12-05T00:00:05.000Z',
                mime='application/javascript',
                text='var shouldSkip304 = 1;',
            ),
            # 404 .js
            make_entry(
                'https://portal.example.invalid:8443/fort/trust/js/missing.js',
                status=404,
                started='2026-12-05T00:00:06.000Z',
                mime='application/javascript',
                text='var shouldSkip404 = 1;',
            ),
            # HTML page
            make_entry(
                'https://portal.example.invalid:8443/fort/index.html',
                started='2026-12-05T00:00:07.000Z',
                mime='text/html',
                text='<!DOCTYPE html><html><body>portal</body></html>',
            ),
            # JSON API response (even with .js in query string)
            make_entry(
                'https://portal.example.invalid:8443/fort/login/get_code?cb=hook.js',
                started='2026-12-05T00:00:08.000Z',
                mime='application/json',
                text='{"code":0,"secret":"SYNTHETIC_API_JSON_SECRET"}',
            ),
            # .js path returning JSON MIME
            make_entry(
                'https://portal.example.invalid:8443/fort/api/dynamic_data.js',
                started='2026-12-05T00:00:09.000Z',
                mime='application/json; charset=utf-8',
                text='{"secret":"SYNTHETIC_JS_JSON_SECRET"}',
            ),
            # .js path returning text/plain or empty MIME with JSON body (e.g. session expired 401 JSON)
            make_entry(
                'https://portal.example.invalid:8443/fort/trust/js/plain_json_obj.js',
                started='2026-12-05T00:00:09.100Z',
                mime='text/plain',
                text='{"code":401,"msg":"unauthorized"}',
            ),
            make_entry(
                'https://portal.example.invalid:8443/fort/trust/js/empty_mime_json_arr.js',
                started='2026-12-05T00:00:09.200Z',
                mime='',
                text='[{"secret":"SYNTHETIC_PLAIN_JSON_ARRAY"}]',
            ),
            # .js path with text/html MIME
            make_entry(
                'https://portal.example.invalid:8443/fort/trust/js/html_mime.js',
                started='2026-12-05T00:00:10.000Z',
                mime='text/html; charset=utf-8',
                text='var looksLikeJsButHtmlMime = 1;',
            ),
            # .js path with javascript MIME but HTML body (<!doctype html and <html)
            make_entry(
                'https://portal.example.invalid:8443/fort/trust/js/login_redirect_1.js',
                started='2026-12-05T00:00:11.000Z',
                mime='application/javascript',
                text='   \n<!DOCTYPE html><html><body>Session expired</body></html>',
            ),
            make_entry(
                'https://portal.example.invalid:8443/fort/trust/js/login_redirect_2.js',
                started='2026-12-05T00:00:12.000Z',
                mime='application/javascript',
                text='\ufeff  <HTML lang="zh"><body>Session expired</body></html>',
            ),
            # .js path with empty body
            make_entry(
                'https://portal.example.invalid:8443/fort/trust/js/empty.js',
                started='2026-12-05T00:00:13.000Z',
                mime='application/javascript',
                text='   \n\t  ',
            ),
        ]}}
        with open(har_path, 'w', encoding='utf-8') as f: json.dump(har, f)

        res_plain = self.run_cli(har_path, sum_plain)
        self.assertEqual(res_plain.returncode, 0, res_plain.stderr)

        # Test --scripts after positional args
        res_after = self.run_cli(har_path, sum_with_scripts, '--scripts', scripts_dir_after)
        self.assertEqual(res_after.returncode, 0, res_after.stderr)
        self.assertIn('7 个静态脚本', res_after.stdout)
        self.assertIn(os.path.realpath(scripts_dir_after), res_after.stdout)

        # Test --scripts before positional args
        res_before = self.run_cli('--scripts', scripts_dir_before, har_path, sum_with_scripts)
        self.assertEqual(res_before.returncode, 0, res_before.stderr)

        # Summary must stay identical with or without --scripts
        with open(sum_plain, encoding='utf-8') as f1, open(sum_with_scripts, encoding='utf-8') as f2:
            self.assertEqual(f1.read(), f2.read())

        # Verify extracted files in scripts_dir_after (and no escaped files outside)
        self.assertFalse(os.path.exists(os.path.join(self.tmp, 'escaped_name.js')))
        files = sorted(os.listdir(scripts_dir_after))
        js_files = [f for f in files if f != 'manifest.txt']
        self.assertEqual(len(js_files), 7, files)
        self.assertIn('manifest.txt', files)

        self.assertEqual(js_files[0], '001-login.js')
        self.assertEqual(js_files[1], '002-sso-list.js')
        self.assertEqual(js_files[2], '003-escaped_name.js')
        self.assertTrue(js_files[3].startswith('004-addr_chunk_'))
        self.assertEqual(js_files[4], '005-host.js')
        self.assertEqual(js_files[5], '006-host.min.js')
        self.assertEqual(js_files[6], '007-jquery-3.6.0.min.js')

        for jf in js_files:
            prefix, safe_part = jf.split('-', 1)
            self.assertRegex(prefix, r'^\d{3}$')
            self.assertRegex(safe_part, r'^[A-Za-z0-9._-]+$')
            self.assertTrue(safe_part.endswith('.js'))
            self.assertLessEqual(len(safe_part), 80)
            self.assertNotIn('198.51.100.77', jf)
            self.assertNotIn('portal.corp.invalid', jf)

        with open(os.path.join(scripts_dir_after, '001-login.js'), encoding='utf-8') as f:
            self.assertEqual(f.read(), 'var loginFlow = 1;\n')
        with open(os.path.join(scripts_dir_after, '002-sso-list.js'), encoding='utf-8') as f:
            self.assertEqual(f.read(), b64_js_source)

        with open(os.path.join(scripts_dir_after, 'manifest.txt'), encoding='utf-8') as f:
            manifest = f.read()

        lines = manifest.splitlines()
        self.assertEqual(len(lines), 7)
        self.assertIn(f'001-login.js\t{len("var loginFlow = 1;" + chr(10))} 字\thttps://‹门户›/fort/trust/js/', lines[0])
        self.assertIn(f'002-sso-list.js\t{len(b64_js_source)} 字\thttps://‹其他主机1›/fort/trust/js/', lines[1])
        self.assertIn('org=文本(6)', lines[1])
        self.assertIn('v=数字文本(2)', lines[1])
        self.assertIn('token=文本(25)', lines[1])
        self.assertIn('ip=文本(13)', lines[1])
        self.assertNotIn('⟦', manifest)
        self.assertNotIn('⟧', manifest)

        for secret in (
            'portal.example.invalid', 'cdn.example.invalid', 'portal.corp.invalid',
            '198.51.100.77', '198.51.100.88',
            'SYNTHETIC_JS_QUERY_SECRET', 'SYNTHETIC_TRAVERSAL_SID', 'mycorp', '42',
            'SYNTHETIC_API_JSON_SECRET', 'SYNTHETIC_JS_JSON_SECRET',
            'unauthorized', 'SYNTHETIC_PLAIN_JSON_ARRAY',
        ):
            self.assertNotIn(secret, manifest)

    def test_cli_arg_errors_and_zero_script_manifest(self):
        # Invalid CLI arguments exit with code 2 and never echo extra arguments
        res_bad = self.run_cli('only_one_arg.har')
        self.assertEqual(res_bad.returncode, 2)
        self.assertIn('命令行参数无效', res_bad.stderr)

        res_extra = self.run_cli('a.har', 'b.txt', 'ssh://NEVER_ECHO_TICKET:NEVER_ECHO_PW@198.51.100.99:22')
        self.assertEqual(res_extra.returncode, 2)
        self.assertNotIn('NEVER_ECHO_TICKET', res_extra.stderr + res_extra.stdout)
        self.assertNotIn('198.51.100.99', res_extra.stderr + res_extra.stdout)

        # HAR with no matching .js still creates empty manifest.txt cleanly
        har_path = os.path.join(self.tmp, 'no_js.har')
        sum_path = os.path.join(self.tmp, 'no_js_sum.txt')
        empty_scripts_dir = os.path.join(self.tmp, 'empty_scripts')
        with open(har_path, 'w', encoding='utf-8') as f:
            json.dump({'log': {'entries': [
                make_entry('https://portal.example.invalid/fort/index.html', mime='text/html', text='<html></html>'),
            ]}}, f)
        res_ok = self.run_cli('--scripts', empty_scripts_dir, har_path, sum_path)
        self.assertEqual(res_ok.returncode, 0, res_ok.stderr)
        self.assertEqual(os.listdir(empty_scripts_dir), ['manifest.txt'])
        with open(os.path.join(empty_scripts_dir, 'manifest.txt'), encoding='utf-8') as f:
            self.assertEqual(f.read(), '')

    def test_yab_whitelist_enum_int_rows_limit_and_ssodb_redaction(self):
        har_path = os.path.join(self.tmp, 'yab.har')
        sum_path = os.path.join(self.tmp, 'yab_sum.txt')
        scripts_dir = os.path.join(self.tmp, 'yab_scripts')

        rows = [
            {
                'id': 401 + idx,
                'name': f'SYNTHETIC_YAB_HOST_{idx}',
                'address': f'192.0.2.{10 + idx}',
                'port': 310 + idx,
                'protocol': 2 if idx < 4 else 1,
                'accounts': [
                    {'id': 501 + idx, 'name': '[Empty]', 'loginType': 2},
                    {'id': 601 + idx, 'name': 'OpsPreset', 'loginType': 2},
                    {'id': 701 + idx, 'name': 'AutoAdmin', 'loginType': 1},
                ],
            }
            for idx in range(7)
        ]

        ssodb_b64 = 'ssodb://Q2lwaGVySGVhZGVy+99/AbCdEfGhIjKlMnOpQrSt==/xYz12=='
        isomp_b64 = 'isomp://SXNvbXBCYXNlNjQr88/AbCdEfGhIjKlMnOpQrSt==/xYz12=='
        ssh_with_path = 'ssh://synthetic_ticket:synthetic_pw@192.0.2.55:22/SecretSegNoDigits/xYz12=='

        har = {'log': {'entries': [
            make_entry(
                'https://yab.example.invalid:9443/3.0/hostOpsService/hostWebOpsConfigLoadDetail',
                method='POST',
                started='2026-12-05T00:00:00.000Z',
                mime='application/json',
                text=json.dumps({
                    'code': 0,
                    'data': {
                        'ftpOrSftp': {'opsMethod': 'H5'},
                        'ssh': {'opsMethod': 'H5'},
                        'rdp': {'adminConsole': 1, 'desktopSize': 1, 'opsMethod': 2},
                        'otherUpper': 'H5',
                    },
                }),
            ),
            make_entry(
                'https://yab.example.invalid:9443/3.0/hostOpsService/hostOpsList',
                method='POST',
                started='2026-12-05T00:00:00.050Z',
                mime='application/json',
                text=json.dumps({'code': 0, 'data': {'total': 7, 'rows': rows}}),
            ),
            make_entry(
                'https://yab.example.invalid:9443/3.0/hostOpsService/loginResource',
                method='POST',
                started='2026-12-05T00:00:00.100Z',
                post_data={'mimeType': 'application/json', 'text': json.dumps({'username': 'u', 'code': 8421, 'strCode': '123456'})},
                mime='application/json',
                text=json.dumps({
                    'code': 912,
                    'msg': 'ok',
                    'data': {
                        'vcodeEcho': {'code': 8421},
                        'sixDigit': {'code': 123456},
                        'badLoginType': {'loginType': 8421},
                    },
                    'launch': ssodb_b64,
                    'isompLaunch': isomp_b64,
                    'sshLaunch': ssh_with_path,
                    'rdpClient': 'SYNTHETIC_YAB_RDP_CLIENT_CIPHER_44556677',
                }),
            ),
            make_entry(
                'https://yab.example.invalid:9443/3.0/authService/bareCode',
                method='POST',
                started='2026-12-05T00:00:00.120Z',
                post_data={'mimeType': 'application/json', 'text': json.dumps({'code': '123456'})},
                res_headers=[{'name': 'Location', 'value': ssodb_b64}],
                mime='application/json',
                text=json.dumps({'code': 8421}),
            ),
            make_entry(
                'https://yab.example.invalid:9443/launch.html',
                method='GET',
                started='2026-12-05T00:00:00.150Z',
                mime='text/html; charset=utf-8',
                text=f'<html><body><a href="{ssodb_b64}">s</a><a href="{isomp_b64}">i</a></body></html>',
            ),
            make_entry(
                f'https://yab.example.invalid:9443/static/bundle.js?launch={ssodb_b64}&sso={isomp_b64}',
                method='GET',
                started='2026-12-05T00:00:00.200Z',
                mime='application/javascript',
                text='var bundleReady = 1;\n',
            ),
        ]}}
        with open(har_path, 'w', encoding='utf-8') as f:
            json.dump(har, f)

        res = self.run_cli(har_path, sum_path, '--scripts', scripts_dir)
        self.assertEqual(res.returncode, 0, res.stderr)

        with open(sum_path, encoding='utf-8') as f:
            summary = f.read()
        with open(os.path.join(scripts_dir, 'manifest.txt'), encoding='utf-8') as f:
            manifest = f.read()

        # 1. opsMethod: "H5" kept as vendor constant, while arbitrary field with "H5" is redacted
        self.assertIn('"opsMethod": "H5"', summary)
        self.assertIn('"opsMethod": "2"', summary)
        self.assertIn('"otherUpper": "文本(2)"', summary)

        # 2. Envelope code: 912 & small loginType: 2 kept; request/nested/single-field codes 8421 & 123456 redacted
        self.assertIn('"code": "912"', summary)
        self.assertIn('"loginType": "2"', summary)
        self.assertIn('请求体：{"username": "文本(1)", "code": "数字", "strCode": "数字文本(6)"}', summary)
        self.assertIn('请求体：{"code": "数字文本(6)"}', summary)
        self.assertIn('"vcodeEcho": {"code": "数字"}', summary)
        self.assertIn('"sixDigit": {"code": "数字"}', summary)
        self.assertIn('"badLoginType": {"loginType": "数字"}', summary)
        self.assertIn('返回：{"code": "数字"}', summary)
        self.assertNotIn('8421', summary)
        self.assertNotIn('123456', summary)

        # 3. rows list shows up to first 5 item shapes (ports 310..314), hiding items 6..7 (ports 315..316)
        for kept_port in ('310', '311', '312', '313', '314'):
            self.assertIn(f'"port": "{kept_port}"', summary)
        for hidden_port in ('315', '316'):
            self.assertNotIn(f'"port": "{hidden_port}"', summary)
        self.assertIn('…共 7 项', summary)
        self.assertIn('…共 3 项', summary)

        # 4. ssodb:// & isomp:// opaque Base64 payloads with '/' never leak segments in summary or manifest.txt
        self.assertIn('含启动地址 isomp, ssodb', summary)
        self.assertIn('网址(ssodb://‹票据›)', summary)
        self.assertIn('网址(isomp://‹票据›)', summary)
        self.assertIn('跳转到：ssodb://‹票据›', summary)
        self.assertIn('网址(ssh://‹票据›:‹密码›@‹地址›:‹端口›/{路径}/{路径})', summary)
        self.assertIn('launch=网址(ssodb://‹票据›)', manifest)
        self.assertIn('sso=网址(isomp://‹票据›)', manifest)

        for secret in (
            'yab.example.invalid', '192.0.2.10', '192.0.2.55', 'SYNTHETIC_YAB_HOST_0',
            '8421', '123456',
            'Q2lwaGVySGVhZGVy', 'SXNvbXBCYXNlNjQr88',
            'AbCdEfGhIjKlMnOpQrSt', 'xYz12', 'SecretSegNoDigits',
            'SYNTHETIC_YAB_RDP_CLIENT_CIPHER_44556677',
            'synthetic_ticket', 'synthetic_pw',
        ):
            self.assertNotIn(secret, summary)
            self.assertNotIn(secret, manifest)
            self.assertNotIn(secret, res.stdout)


if __name__ == '__main__':
    unittest.main(verbosity=2)
