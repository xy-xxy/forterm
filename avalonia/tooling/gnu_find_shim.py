#!/usr/bin/env python3
"""A stand-in for the part of GNU find that Studio's root mode uses (RootRelay.ListAsync), for tests on systems whose
find has no -printf (macOS, busybox). Put on PATH as "find" only in tests. It does exactly two things:

  find / -maxdepth 0 -printf ''                                   (the check whether -printf is there: nothing, exit 0)
  find DIR -mindepth 1 -maxdepth 1 -printf '%y\\t%s\\t%T@\\t%f\\0'   (one record per entry of DIR, links not followed)

with GNU's meaning of %y (d f l p s c b), %s (size), %T@ (seconds since 1970 with ten decimals), %f (the name) and the
escapes \\t and \\0. Any other -printf is refused with exit 1, as an unknown option is. Everything else (root mode's
folder commands since alpha.25 use plain POSIX find with -print0) is the system's own find.
"""
import os, stat, sys

def kind(mode):
    for test, letter in ((stat.S_ISDIR, 'd'), (stat.S_ISREG, 'f'), (stat.S_ISLNK, 'l'), (stat.S_ISFIFO, 'p'), (stat.S_ISSOCK, 's'), (stat.S_ISCHR, 'c'), (stat.S_ISBLK, 'b')):
        if test(mode): return letter
    return 'U'

def render(fmt, path, name):
    st = os.lstat(path)
    out, i = bytearray(), 0
    while i < len(fmt):
        c = fmt[i]
        if c == '\\' and i + 1 < len(fmt):
            out += {'t': b'\t', '0': b'\0', 'n': b'\n', '\\': b'\\'}.get(fmt[i + 1], fmt[i:i + 2].encode()); i += 2; continue
        if c == '%' and i + 1 < len(fmt):
            d = fmt[i + 1]
            if d == 'y': out += kind(st.st_mode).encode(); i += 2; continue
            if d == 's': out += str(st.st_size).encode(); i += 2; continue
            if d == 'f': out += os.fsencode(name); i += 2; continue
            if d == 'T' and fmt[i + 2:i + 3] == '@': out += f'{st.st_mtime_ns // 10**9}.{st.st_mtime_ns % 10**9:09d}0'.encode(); i += 3; continue
            sys.stderr.write(f'find: unsupported directive %{d}\n'); sys.exit(1)
        out += c.encode(); i += 1
    return bytes(out)

args = sys.argv[1:]
if args == ['/', '-maxdepth', '0', '-printf', '']: sys.exit(0)
if len(args) == 7 and args[1:6] == ['-mindepth', '1', '-maxdepth', '1', '-printf']:
    directory, fmt = args[0], args[6]
    try: names = os.listdir(directory)
    except OSError as e: sys.stderr.write(f"find: '{directory}': {e.strerror}\n"); sys.exit(1)
    for name in names:
        sys.stdout.buffer.write(render(fmt, os.path.join(directory, name), name))
    sys.exit(0)
if '-printf' in args: sys.stderr.write('find: this stand-in only knows the -printf that Studio root mode sends\n'); sys.exit(1)
for real in ('/usr/bin/find', '/bin/find'):
    if os.path.exists(real): os.execv(real, [real] + args)
sys.stderr.write('find: no system find\n'); sys.exit(1)
