#!/usr/bin/env python3
"""Draws the Studio icon into src/Forterm.Studio/Assets/forterm.ico, or into the file that is named.

  make-icon.py [FILE]

B24-2 R1: a dark tile with large corners, a white F that leans 7 degrees and is cut at 45, its middle bar folded into
an emerald prompt ">", and a sky blue cursor "_". Every measure below is in a square of 1024 with y downwards.
Standard library only, and the same bytes every time: drawn once at 512 with exact coverage across and four lines per
pixel down, in premultiplied colours (no dark seams), then averaged by area into each size."""
import itertools, math, pathlib, struct, sys, zlib
OUT = pathlib.Path(sys.argv[1]) if len(sys.argv) > 1 else pathlib.Path(__file__).resolve().parents[1] / 'src/Forterm.Studio/Assets/forterm.ico'
SIZES = [16, 20, 24, 32, 40, 48, 64, 128, 256]
SPACE, SIDE, LINES = 1024, 512, 4  # the square of the measures, the side it is drawn at, sample lines per pixel
SIGMA = .43  # standard deviation of a shadow for its blur, as CoreGraphics draws the approved picture
TILE = (44, 44, 936, 276)  # x, y, side, corner
SHEAR = -.115

# Shapes: points along the outline.

def curve(a, b, c, d, steps=24):
    """A cubic Bezier curve without its first point."""
    for i in range(1, steps + 1):
        t = i / steps; u = 1 - t
        p, q, r, s = u * u * u, 3 * u * u * t, 3 * u * t * t, t * t * t
        yield (p * a[0] + q * b[0] + r * c[0] + s * d[0], p * a[1] + q * b[1] + r * c[1] + s * d[1])

def squircle(x, y, side, r):
    X, Y, c = x + side, y + side, r * (1 - .55228475 * .96)
    return [*curve((X - r, y), (X - c, y), (X, y + c), (X, y + r), 64), *curve((X, Y - r), (X, Y - c), (X - c, Y), (X - r, Y), 64),
            *curve((x + r, Y), (x + c, Y), (x, Y - c), (x, Y - r), 64), *curve((x, y + r), (x, y + c), (x + c, y), (x + r, y), 64)]

def moved(points, out):
    """The outline of a convex shape (clockwise on the screen) moved outwards."""
    line = []
    for i, (x, y) in enumerate(points):
        (ax, ay), (bx, by) = points[i - 1], points[(i + 1) % len(points)]
        dx, dy = bx - ax, by - ay; n = math.sqrt(dx * dx + dy * dy)
        line.append((x + out * dy / n, y - out * dx / n))
    return line

def rounded(*corners):
    """A polygon of (x, y, radius) with rounded corners, leaning forwards."""
    out = []
    for i, (x, y, radius) in enumerate(corners):
        (px, py, _), (nx, ny, _) = corners[i - 1], corners[(i + 1) % len(corners)]
        l1, l2 = math.sqrt((px - x) ** 2 + (py - y) ** 2), math.sqrt((nx - x) ** 2 + (ny - y) ** 2)
        ux, uy, vx, vy = (px - x) / l1, (py - y) / l1, (nx - x) / l2, (ny - y) / l2
        half = math.acos(max(-.999, min(.999, ux * vx + uy * vy))) / 2
        d = min(min(l1, l2) * .49, radius / math.tan(half)); e = d * (1 - .552)
        start = (x + ux * d, y + uy * d)
        out += [start, *curve(start, (x + ux * e, y + uy * e), (x + vx * e, y + vy * e), (x + vx * d, y + vy * d))]
    return [(x + SHEAR * y - SHEAR * SPACE / 2 + 8, y) for x, y in out]

# Coverage: rows of numbers from 0 to 1.

def coverage(points, side, dx=0, dy=0):
    scale = side / SPACE
    crossings = [[] for _ in range(side * LINES)]
    for i, (bx, by) in enumerate(points):
        ax, ay = points[i - 1]
        ax, ay, bx, by = (ax + dx) * scale, (ay + dy) * scale * LINES, (bx + dx) * scale, (by + dy) * scale * LINES
        if ay == by: continue
        if ay > by: ax, ay, bx, by = bx, by, ax, ay
        for line in range(max(0, math.ceil(ay - .5)), min(len(crossings), math.ceil(by - .5))):
            crossings[line].append(ax + (line + .5 - ay) * (bx - ax) / (by - ay))
    rows = []
    for y in range(side):
        change = [0.0] * (side + 2)
        for line in crossings[y * LINES:(y + 1) * LINES]:
            for i, x in enumerate(sorted(line)):  # in, out, in, out: what is right of a crossing is covered, or no more
                x = max(0.0, min(float(side), x)); cell = int(x); part = x - cell; sign = -1 if i % 2 else 1
                change[cell] += sign * (1 - part); change[cell + 1] += sign * part
        rows.append([min(1.0, c / LINES) if c > 1e-9 else 0.0 for c in itertools.accumulate(change[:side])] if any(change) else None)
    return rows

def blurred(rows, sigma):
    """Gaussian blur, across and then down. Beyond the edge there is nothing."""
    side, reach = len(rows), math.ceil(3 * sigma)
    weights = [math.exp(-i * i / (2 * sigma * sigma)) for i in range(reach + 1)]
    total = weights[0] + 2 * sum(weights[1:]); weights = [w / total for w in weights]
    def mixed(lines):
        out = []
        for i in range(side):
            near = [(weights[abs(i - j)], lines[j]) for j in range(max(0, i - reach), min(side, i + reach + 1)) if lines[j]]
            if not near: out.append(None); continue
            sums = [0.0] * side
            for w, line in near: sums = [s + w * v for s, v in zip(sums, line)]
            out.append(sums)
        return out
    turned = lambda lines: [list(c) for c in zip(*(line or [0.0] * side for line in lines))]
    return turned(mixed(turned(mixed(rows))))

def doubled(rows):
    """Twice the side, with the values in between."""
    def twice(line, mix): return [v for a, b, c in zip([line[0], *line[:-1]], line, [*line[1:], line[-1]]) for v in (mix(a, b), mix(c, b))]
    value = lambda near, own: .25 * near + .75 * own
    return twice([twice(line, value) for line in rows], lambda near, own: [.25 * a + .75 * b for a, b in zip(near, own)])

# Paint: rows of (r, g, b, a), premultiplied, 0 to 1.

def colour(text, alpha=1.0): return tuple(int(text[i:i + 2], 16) / 255 for i in (0, 2, 4)) + (alpha,)

def gradient(start, end, *stops):
    """The colour of a point of the square; beyond both ends it stays as it is there."""
    (sx, sy), (dx, dy) = start, (end[0] - start[0], end[1] - start[1])
    length = dx * dx + dy * dy; table = []
    for i in range(2049):
        t = i / 2048
        k = next((k for k in range(1, len(stops)) if t <= stops[k][0]), len(stops) - 1)
        (a, one), (b, two) = stops[k - 1], stops[k]
        table.append(tuple(p + (q - p) * (t - a) / (b - a) for p, q in zip(one, two)))
    return lambda x, y: table[int(max(0.0, min(1.0, ((x - sx) * dx + (y - sy) * dy) / length)) * 2048 + .5)]

canvas = [[(0.0, 0.0, 0.0, 0.0)] * SIDE for _ in range(SIDE)]

def paint(rows, look):
    """Lays a colour, or what look(x, y) gives, over the canvas where the rows cover it."""
    unit = SPACE / SIDE; fixed = None if callable(look) else look
    for y, row in enumerate(rows):
        if not row: continue
        line, v = canvas[y], (y + .5) * unit
        for x, c in enumerate(row):
            if c < 1e-5: continue
            r, g, b, a = fixed or look((x + .5) * unit, v)
            a *= c; rest = 1 - a; under = line[x]
            line[x] = (r * a + under[0] * rest, g * a + under[1] * rest, b * a + under[2] * rest, a + under[3] * rest)

def shadow(points, look, blur, dx, dy): paint(doubled(blurred(coverage(points, SIDE // 2, dx, dy), blur * SIGMA * SIDE / 2 / SPACE)), look)

def layer(points, look, *cast): shadow(points, *cast); paint(coverage(points, SIDE), look)

def tile():
    """The dark tile: from top to bottom, a teal glow above the middle, a hardly visible grid."""
    down = gradient((512, 44), (512, 980), (0, colour('0E232E')), (1, colour('060E14')))
    glow, lines = colour('2DD4BF'), (172, 308, 444, 580, 716, 852)
    grid = [sum(max(0.0, min(x + 1, (p + 1) * SIDE / SPACE) - max(x, (p - 1) * SIDE / SPACE)) for p in lines) * .025 for x in range(SIDE)]
    def look(x, y):
        r, g, b, _ = down(x, y)
        d = math.sqrt((x - 540) ** 2 + (y - 280) ** 2)
        k = .26 * (1 - max(0.0, d - 10) / 590) if d < 600 else 0.0
        w = 1 - (1 - grid[int(x * SIDE / SPACE)]) * (1 - grid[int(y * SIDE / SPACE)])
        r, g, b = (u + (o - u) * k for u, o in zip((r, g, b), glow))
        return r + (1 - r) * w, g + (1 - g) * w, b + (1 - b) * w, 1.0
    return look

plate = squircle(*TILE)
layer(plate, tile(), colour('000000', .38), 36, 0, 18)
rim = squircle(TILE[0] + 3, TILE[1] + 3, TILE[2] - 6, TILE[3] - 3)
paint([[max(0.0, o - i) for o, i in zip(outer, inner or [0.0] * SIDE)] if outer else None
       for outer, inner in zip(coverage(moved(rim, 3), SIDE), coverage(moved(rim, -3), SIDE))],
      gradient((512, 44), (512, 980), (0, colour('5EEAD4', .25)), (.5, colour('5EEAD4', .07)), (1, colour('000000', .35))))
# The lower half of the prompt, turned away from the light.
layer(rounded((548, 500, 6), (612, 564, 34.8), (468, 708, 31.9), (404, 644, 31.9)),
      gradient((580, 530), (410, 704), (0, colour('0D9488')), (1, colour('047857'))), colour('000000', .50), 24, 0, 10)
# The middle bar of the F, folded down into the upper half of the prompt.
layer(rounded((288, 426, 16), (474, 426, 34.8), (612, 564, 34.8), (548, 628, 26.1), (438, 518, 20.3), (288, 518, 16)),
      gradient((310, 426), (612, 604), (0, colour('99F6E4')), (.55, colour('34D399')), (1, colour('10B981'))), colour('000000', .48), 22, 0, 8)
# The F itself, over the end of its middle bar.
layer(rounded((238, 232, 52.2), (762, 232, 34.8), (660, 334, 37.7), (346, 334, 23.2), (346, 788, 46.4), (238, 788, 46.4)),
      gradient((280, 232), (340, 788), (0, colour('FFFFFF')), (1, colour('CBD5E1'))), colour('000000', .55), 28, 4, 10)
# The cursor, which glows.
layer(rounded((576, 702, 37.7), (774, 702, 37.7), (774, 788, 37.7), (576, 788, 37.7)),
      gradient((576, 702), (774, 788), (0, colour('7DD3FC')), (1, colour('38BDF8'))), colour('38BDF8', .48), 26, 0, 8)

# The sizes.

def averaged(sums, size):
    """Means over size equal parts of a line, also where a part ends inside a pixel; sums are its running sums from 0."""
    n = len(sums) - 1; ends = []
    for i in range(size + 1):
        whole, part = divmod(i * n, size)
        ends.append(sums[whole] + (part / size * (sums[whole + 1] - sums[whole]) if part else 0.0))
    return [(b - a) * size / n for a, b in zip(ends, ends[1:])]

running = lambda line: [0.0, *itertools.accumulate(line)]
across = [[running(channel) for channel in zip(*line)] for line in canvas]

def scaled(size):
    """Straight RGBA, 0 to 255."""
    channels = []
    for c in range(4):
        rows = [averaged(line[c], size) for line in across]
        channels.append(zip(*(averaged(running(column), size) for column in zip(*rows))))
    def straight(r, g, b, a): return (*(min(255, int(v / a * 255 + .5)) for v in (r, g, b)), min(255, int(a * 255 + .5))) if a * 255 >= .5 else (0, 0, 0, 0)
    return [[straight(*p) for p in zip(*row)] for row in zip(*channels)]

def png(rows, size):
    """Each line as the difference to the one above: it is all soft gradients."""
    raw, above = b'', bytes(4 * size)
    for row in rows:
        line = bytes(itertools.chain.from_iterable(row))
        raw += b'\2' + bytes((v - u) & 255 for v, u in zip(line, above)); above = line
    chunk = lambda kind, data: struct.pack('>I', len(data)) + kind + data + struct.pack('>I', zlib.crc32(kind + data))
    return b'\x89PNG\r\n\x1a\n' + chunk(b'IHDR', struct.pack('>IIBBBBB', size, size, 8, 6, 0, 0, 0)) + chunk(b'IDAT', zlib.compress(raw, 9)) + chunk(b'IEND', b'')

def bitmap(rows, size):
    """32-bit BMP without its file header, bottom up, followed by an empty mask: what older icon readers expect."""
    head = struct.pack('<IiiHHIIiiII', 40, size, size * 2, 1, 32, 0, 0, 0, 0, 0, 0)
    body = b''.join(bytes((p[2], p[1], p[0], p[3])) for row in reversed(rows) for p in row)
    return head + body + b'\0' * (((size + 31) // 32) * 4 * size)

images = [(size, (png if size >= 128 else bitmap)(scaled(size), size)) for size in SIZES]
offset = 6 + 16 * len(images)
head = struct.pack('<HHH', 0, 1, len(images)); body = b''
for size, data in images:
    head += struct.pack('<BBBBHHII', size % 256, size % 256, 0, 0, 1, 32, len(data), offset + len(body)); body += data
OUT.parent.mkdir(parents=True, exist_ok=True)
OUT.write_bytes(head + body)
print(OUT, len(head + body))
