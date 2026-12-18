"""Turns a real mccel screen into an SVG picture for the README and the site.

It runs the built app with --render (no driver: RAWACCEL_NO_DRIVER=1, a throwaway settings
folder), reads the text plus one style digit per cell (RAWACCEL_RENDER_STYLES=1) and draws
every cell on a fixed grid. Braille dots, block letters and box lines are drawn as shapes, so
the picture looks the same whatever fonts the viewer has.

    py docs/tools/screenshot.py OUT.svg PAGE WIDTH HEIGHT "typed;input"
"""
import os, subprocess, sys, tempfile
from xml.sax.saxutils import escape

ROOT = os.path.dirname(os.path.dirname(os.path.dirname(os.path.abspath(__file__))))
EXE = os.path.join(ROOT, "terminal", "bin", "x64", "Release", "net8.0-windows", "mccel.exe")

CW, CH = 9.0, 19.0                     # cell size in px
PADX, PADY, BAR = 22.0, 18.0, 34.0     # margins and title bar
BG, FRAME, BARBG = "#0B0B0C", "#26262B", "#131316"
# Screen.cs Sgr(): Normal, Dim, Bright, Inverse, Red, Faint, Green, Yellow
FG = ["#C9C9C6", "#8A8A88", "#FFFFFF", "#0B0B0C", "#FF6B6B", "#4A4A4E", "#4ADE80", "#FACC15"]
BOLD = {2, 6, 7}
FONT = "ui-monospace, 'Cascadia Mono', SFMono-Regular, Menlo, Consolas, monospace"

BRAILLE = [(0, 0, 0x01), (0, 1, 0x02), (0, 2, 0x04), (1, 0, 0x08), (1, 1, 0x10), (1, 2, 0x20), (0, 3, 0x40), (1, 3, 0x80)]


def render(page, w, h, script):
    data = tempfile.mkdtemp(prefix="mccel-shot-")
    open(os.path.join(data, ".legacy-imported"), "w").write("docs")
    env = dict(os.environ, RAWACCEL_NO_DRIVER="1", RAWACCEL_DATA_DIR=data, RAWACCEL_INSTANCE="-docs",
               RAWACCEL_RUN_KEY=r"Software\mccelTests\docs", RAWACCEL_BACKUP_DIR=os.path.join(data, "b"),
               RAWACCEL_RENDER_STYLES="1")
    out = subprocess.run([EXE, "--render", page, str(w), str(h), script], env=env, capture_output=True,
                         check=True).stdout.decode("utf-8")
    lines = [l for l in out.split("\n") if not l.startswith("[NO-DRIVER]")]
    cut = lines.index("---")
    return lines[:cut][:h], lines[cut + 1:][:h]


def svg(text, styles, title="mccel"):
    rows, cols = len(text), max(len(t) for t in text)
    W = cols * CW + 2 * PADX
    H = rows * CH + 2 * PADY + BAR
    o = [f'<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 {W:.0f} {H:.0f}" width="{W:.0f}" height="{H:.0f}" role="img" aria-label="mccel screen">',
         f'<rect x="0.5" y="0.5" width="{W-1:.0f}" height="{H-1:.0f}" rx="12" fill="{BG}" stroke="{FRAME}"/>',
         f'<path d="M12.5 .5H{W-12.5:.1f}A12 12 0 0 1 {W-.5:.1f} 12.5V{BAR:.0f}H.5V12.5A12 12 0 0 1 12.5 .5Z" fill="{BARBG}"/>',
         f'<line x1=".5" y1="{BAR:.0f}" x2="{W-.5:.1f}" y2="{BAR:.0f}" stroke="{FRAME}"/>',
         f'<text x="{W/2:.1f}" y="{BAR/2+4.5:.1f}" text-anchor="middle" font-family="{FONT}" font-size="12.5" fill="#8A8A88">{escape(title)}</text>']
    shapes, words = [], []
    for y, (line, st) in enumerate(zip(text, styles)):
        top = BAR + PADY + y * CH
        # inverse cells first: one light bar per run, behind the characters
        x = 0
        while x < len(st):
            if st[x] == "3":
                start = x
                while x < len(st) and st[x] == "3": x += 1
                shapes.append(f'<rect x="{PADX + start*CW:.1f}" y="{top:.1f}" width="{(x-start)*CW:.1f}" height="{CH:.1f}" fill="#F2F2F0"/>')
            else:
                x += 1
        x = 0
        while x < len(line):
            ch, s = line[x], int(st[x]) if x < len(st) and st[x].isdigit() else 0
            left = PADX + x * CW
            if "\u2800" <= ch <= "\u28FF":
                bits = ord(ch) - 0x2800
                for cx, cy, b in BRAILLE:
                    if bits & b:
                        shapes.append(f'<circle cx="{left + CW*(0.3 + 0.4*cx):.2f}" cy="{top + CH*(0.14 + 0.24*cy):.2f}" r="1.55" fill="{FG[s]}"/>')
                x += 1; continue
            if ch == "\u2588":
                shapes.append(f'<rect x="{left:.1f}" y="{top:.1f}" width="{CW+.4:.1f}" height="{CH+.4:.1f}" fill="{FG[s]}"/>')
                x += 1; continue
            if ch in "─│┌┐└┘├┤":
                mx, my = left + CW / 2, top + CH / 2
                seg = {"─": [(left, my, left+CW, my)], "│": [(mx, top, mx, top+CH)],
                       "┌": [(mx, my, left+CW, my), (mx, my, mx, top+CH)], "┐": [(left, my, mx, my), (mx, my, mx, top+CH)],
                       "└": [(mx, top, mx, my), (mx, my, left+CW, my)], "┘": [(mx, top, mx, my), (left, my, mx, my)],
                       "├": [(mx, top, mx, top+CH), (mx, my, left+CW, my)], "┤": [(mx, top, mx, top+CH), (left, my, mx, my)]}[ch]
                for a, b, c, d in seg:
                    shapes.append(f'<line x1="{a:.1f}" y1="{b:.1f}" x2="{c:.1f}" y2="{d:.1f}" stroke="{FG[s]}" stroke-width="1"/>')
                x += 1; continue
            if ch == " ":
                x += 1; continue
            # a run of ordinary characters with one style
            start = x
            while x < len(line) and line[x] != " " and (int(st[x]) if st[x].isdigit() else 0) == s \
                    and not ("\u2800" <= line[x] <= "\u28FF") and line[x] not in "█─│┌┐└┘├┤":
                x += 1
            run = line[start:x]
            weight = ' font-weight="700"' if s in BOLD else ""
            words.append(f'<text x="{PADX + start*CW:.1f}" y="{top + CH*0.72:.1f}" textLength="{len(run)*CW:.1f}" lengthAdjust="spacingAndGlyphs" fill="{FG[s]}"{weight}>{escape(run)}</text>')
    o.append("".join(shapes))
    o.append(f'<g font-family="{FONT}" font-size="14.5" xml:space="preserve">' + "".join(words) + "</g>")
    o.append("</svg>")
    return "\n".join(o)


if __name__ == "__main__":
    out, page, w, h = sys.argv[1], sys.argv[2], int(sys.argv[3]), int(sys.argv[4])
    script = sys.argv[5] if len(sys.argv) > 5 else ""
    text, styles = render(page, w, h, script)
    with open(out, "w", encoding="utf-8") as f:
        f.write(svg(text, styles))
    print(out)
