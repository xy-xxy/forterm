#!/usr/bin/env python3
"""Builds the macOS disk image of Studio from files that are already published.

  package-studio-mac.py 0.4.0-alpha.29                          from artifacts/studio-<ver>-osx-arm64
  package-studio-mac.py 0.4.0-alpha.29 --payload DIR --output FILE

The image holds "Forterm Studio.app" (the published folder as it is in Contents/MacOS, so the four entries stay next to
each other; licenses in Contents/Resources; the icon from Assets/forterm.ico), a link to /Applications and 安装说明.txt.
The app is signed ad hoc only (no Apple developer identity, not notarized): Gatekeeper asks before it is first opened.
Writes FILE and FILE.sha256; never replaces either. Runs on macOS (sips, iconutil, codesign, hdiutil)."""
import argparse, hashlib, os, pathlib, plistlib, shutil, struct, subprocess, sys, tempfile
root = pathlib.Path(__file__).resolve().parents[1]
release = root.parent / 'release'
p = argparse.ArgumentParser()
p.add_argument('version'); p.add_argument('--payload'); p.add_argument('--output')
a = p.parse_args()
payload = pathlib.Path(a.payload).resolve() if a.payload else root / 'artifacts' / f'studio-{a.version}-osx-arm64'
output = pathlib.Path(a.output).resolve() if a.output else release / f'Forterm-Studio-{a.version}-macos-arm64.dmg'
digest = output.with_name(output.name + '.sha256')
for taken in (output, digest):
    if taken.exists(): raise SystemExit(f'Refusing to overwrite {taken}')
if sys.platform != 'darwin': raise SystemExit('needs macOS (codesign, hdiutil)')
def run(*command):
    done = subprocess.run([str(x) for x in command], capture_output=True, text=True)
    if done.returncode != 0: raise SystemExit(f'{command[0]} failed ({done.returncode}): {(done.stderr or done.stdout).strip()[:600]}')
    return done.stdout

files = sorted(f.relative_to(payload).as_posix() for f in payload.rglob('*') if f.is_file())
for needed in ['Forterm', 'xshell', 'xftp', 'forterm-diagnose', 'Forterm.dll']:
    assert needed in files, f'{needed} is not in {payload}'
assert not any(f.lower().endswith('.pdb') for f in files)
version = run(payload / 'Forterm', '--runtime-check')
assert f'"{a.version}"' in version, f'the published program is not {a.version}: {version[:200]}'

def macho(path):
    with open(path, 'rb') as f: return f.read(4) in (b'\xcf\xfa\xed\xfe', b'\xce\xfa\xed\xfe', b'\xca\xfe\xba\xbe')
def minimum(path):
    out = run('otool', '-l', path).split()
    return tuple(int(x) for x in out[out.index('minos') + 1].split('.')) if 'minos' in out else (0,)
code = [f for f in files if macho(payload / f)]
# The program needs what most of it needs; the local terminal's pty library (Porta.Pty) may need more (said in the notes).
needs = {f: minimum(payload / f) for f in code}
least = max(v for f, v in needs.items() if 'porta_pty' not in f)

work = pathlib.Path(tempfile.mkdtemp(prefix='forterm-studio-dmg-'))
try:
    stage = work / 'stage'
    app = stage / 'Forterm Studio.app'
    contents = app / 'Contents'
    shutil.copytree(payload, contents / 'MacOS', symlinks=True)
    (contents / 'Resources').mkdir(parents=True)
    shutil.copytree(root / 'licenses', contents / 'Resources' / 'licenses', symlinks=True)

    # Icon: the PNG images of the Windows icon (128 and 256), scaled into an iconset.
    ico = (root / 'src/Forterm.Studio/Assets/forterm.ico').read_bytes()
    count = struct.unpack('<HHH', ico[:6])[2]
    best = None
    for i in range(count):
        w, h, _, _, _, _, size, offset = struct.unpack('<BBBBHHII', ico[6 + 16 * i:22 + 16 * i])
        data = ico[offset:offset + size]
        if data.startswith(b'\x89PNG\r\n\x1a\n') and (best is None or (w or 256) > best[0]): best = ((w or 256), data)
    assert best, 'no PNG image in forterm.ico'
    (work / 'icon.png').write_bytes(best[1])
    iconset = work / 'Forterm.iconset'
    iconset.mkdir()
    for px in (16, 32, 128, 256, 512):
        for scale, suffix in ((1, ''), (2, '@2x')):
            run('sips', '-z', px * scale, px * scale, work / 'icon.png', '--out', iconset / f'icon_{px}x{px}{suffix}.png')
    run('iconutil', '-c', 'icns', iconset, '-o', contents / 'Resources' / 'Forterm.icns')

    numeric = a.version.split('-')[0] + '.' + (a.version.rsplit('.', 1)[1] if '-' in a.version else '0')
    with open(contents / 'Info.plist', 'wb') as f:
        plistlib.dump({
            'CFBundleDevelopmentRegion': 'zh_CN', 'CFBundleName': 'Forterm Studio', 'CFBundleDisplayName': 'Forterm Studio',
            'CFBundleIdentifier': 'app.forterm.studio', 'CFBundleExecutable': 'Forterm', 'CFBundleIconFile': 'Forterm.icns',
            'CFBundlePackageType': 'APPL', 'CFBundleInfoDictionaryVersion': '6.0',
            'CFBundleShortVersionString': a.version, 'CFBundleVersion': numeric,
            'LSMinimumSystemVersion': '.'.join(map(str, least)), 'LSApplicationCategoryType': 'public.app-category.developer-tools',
            'NSHighResolutionCapable': True, 'NSSupportsAutomaticGraphicsSwitching': True,
        }, f)

    # Ad hoc, as Avalonia's guide does it: every file in Contents/MacOS (codesign counts all of them as code: the .NET
    # assemblies get their signature in extended attributes), then the bundle with its main program, which seals the rest.
    for f in files:
        if f != 'Forterm': run('codesign', '--force', '--sign', '-', '--timestamp=none', contents / 'MacOS' / f)
    run('codesign', '--force', '--sign', '-', '--timestamp=none', app)
    run('codesign', '--verify', '--deep', '--strict', app)

    (stage / 'Applications').symlink_to('/Applications')
    pty = max((v for f, v in needs.items() if 'porta_pty' in f), default=None)
    note = [
        f'Forterm Studio {a.version}（Apple 芯片，arm64）',
        '',
        '安装：把 “Forterm Studio” 拖到 “Applications”（应用程序）。',
        '',
        '第一次打开：这个程序没有 Apple 开发者签名，也没有经过公证，macOS 会拦下来。',
        '  1. 在“应用程序”里双击 Forterm Studio，看到提示后点“完成”或“取消”；',
        '  2. 打开“系统设置 → 隐私与安全性”，在下方找到 Forterm Studio，点“仍要打开”，再输入本机密码确认。',
        '  之后就可以正常打开了。',
        '',
        f'系统要求：Apple 芯片的 Mac。按程序文件的标记，最低 macOS {".".join(map(str, least))}；实际只在较新的 macOS 上运行过。'
        + (f'“本地终端”用的 pty 库（Porta.Pty）标记要求 macOS {".".join(map(str, pty))} 或更新，更早的系统上本地终端可能打不开。' if pty and pty > least else ''),
        '',
        '连接和设置保存在本机用户目录里，密码保存在系统钥匙串里。',
        '第三方许可证在 Forterm Studio.app/Contents/Resources/licenses。',
    ]
    (stage / '安装说明.txt').write_text('\n'.join(note) + '\n', encoding='utf-8')

    built = work / output.name
    run('hdiutil', 'create', '-volname', f'Forterm Studio {a.version}', '-srcfolder', stage, '-fs', 'HFS+', '-format', 'UDZO', '-imagekey', 'zlib-level=9', '-quiet', built)
    run('hdiutil', 'verify', '-quiet', built)
    output.parent.mkdir(parents=True, exist_ok=True)
    if output.exists() or digest.exists(): raise SystemExit(f'Refusing to overwrite {output}')
    shutil.move(built, output)
    sha = hashlib.sha256(output.read_bytes()).hexdigest()
    with open(digest, 'x', encoding='ascii') as f: f.write(f'{sha}  {output.name}\n')
    print(f'{output}\n{sha}\n{len(files)} files ({len(code)} Mach-O) signed ad hoc, LSMinimumSystemVersion {".".join(map(str, least))}')
finally:
    shutil.rmtree(work, ignore_errors=True)
