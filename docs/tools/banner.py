"""README banner and social preview: the app's own block-letter wordmark (read from a real
render, so it always matches the app) next to the mark, on the app's background.

    py docs/tools/banner.py
"""
import math, os, sys
sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
from screenshot import render  # noqa: E402

ROOT = os.path.dirname(os.path.dirname(os.path.dirname(os.path.abspath(__file__))))
ASSETS = os.path.join(ROOT, "docs", "assets")
BG, INK, DIM, GREEN, FAINT = "#0B0B0C", "#F2F2F0", "#8A8A88", "#4ADE80", "#26262B"
SANS = "'IBM Plex Sans', 'Segoe UI', system-ui, sans-serif"
MONO = "'IBM Plex Mono', ui-monospace, Consolas, monospace"


def wordmark():
    text, _ = render("curve", 100, 30, "")
    rows = [r[:40] for r in text[1:6]]          # the letters sit at the left; the chart is further right
    cols = [i for r in rows for i, c in enumerate(r) if c == "\u2588"]
    lo, hi = min(cols), max(cols) + 1
    return [r[lo:hi].ljust(hi - lo) for r in rows]


def shape(x):
    a = 28.0
    t = math.log1p(math.exp(a * (x - 0.30))) / a
    return 0.22 + 0.58 * (1 - math.exp(-4.6 * t))


def mark(x0, y0, size):
    pad = 0.18
    s = size * (1 - 2 * pad)
    pts = " ".join(f"{x0 + size*pad + (i/80)*s:.1f},{y0 + size*(1-pad) - shape(i/80)*s:.1f}" for i in range(81))
    dx, dy = x0 + size*pad + 0.5*s, y0 + size*(1-pad) - shape(0.5)*s
    return (f'<rect x="{x0}" y="{y0}" width="{size}" height="{size}" rx="{size*0.22:.1f}" fill="#141417" stroke="{FAINT}"/>'
            f'<polyline points="{pts}" fill="none" stroke="{GREEN}" stroke-width="{size*0.075:.1f}" stroke-linecap="round" stroke-linejoin="round"/>'
            f'<circle cx="{dx:.1f}" cy="{dy:.1f}" r="{size*0.075:.1f}" fill="{INK}"/>')


def letters(rows, x0, y0, cell):
    out = []
    for y, row in enumerate(rows):
        x = 0
        while x < len(row):
            if row[x] == "\u2588":
                start = x
                while x < len(row) and row[x] == "\u2588": x += 1
                out.append(f'<rect x="{x0 + start*cell:.1f}" y="{y0 + y*cell*1.25:.1f}" width="{(x-start)*cell + .4:.1f}" height="{cell*1.25 + .4:.1f}" fill="{INK}"/>')
            else:
                x += 1
    return "".join(out)


def banner(W, H, rows, tagline=True):
    size = H * 0.36
    cell = H * 0.034 if W / H > 2.5 else H * 0.03
    word_w = len(rows[0]) * cell
    word_h = 5 * cell * 1.25
    gap = size * 0.35
    total = size + gap + word_w
    x0 = (W - total) / 2
    y_mid = H * (0.44 if tagline else 0.5)
    body = [f'<rect width="{W}" height="{H}" fill="{BG}"/>',
            # the chart's faint guide rows, as in the app
            "".join(f'<line x1="0" y1="{y:.0f}" x2="{W}" y2="{y:.0f}" stroke="#151518" stroke-dasharray="2 10"/>' for y in range(int(H*0.12), H, int(H*0.12))),
            mark(x0, y_mid - size / 2, size),
            '<g shape-rendering="crispEdges">' + letters(rows, x0 + size + gap, y_mid - word_h / 2, cell) + "</g>"]
    if tagline:
        body.append(f'<text x="{W/2:.0f}" y="{H*0.82:.0f}" text-anchor="middle" font-family="{SANS}" font-size="{H*0.062:.0f}" fill="{DIM}">Raw Accel in your terminal. Opens running, quits raw.</text>')
    return (f'<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 {W} {H}" width="{W}" height="{H}" role="img" aria-label="mccel: Raw Accel in your terminal">'
            + "".join(body) + "</svg>\n")


if __name__ == "__main__":
    rows = wordmark()
    for name, (w, h) in {"banner.svg": (1280, 360), "social.svg": (1280, 640)}.items():
        with open(os.path.join(ASSETS, name), "w", encoding="utf-8") as f:
            f.write(banner(w, h, rows))
    print("ok", len(rows[0]), "columns")
