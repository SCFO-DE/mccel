using System.Globalization;

namespace RawAccel.Terminal;

public enum ChartMode { Sensitivity, Velocity, Gain }

/// <summary>
/// The curve in Unicode Braille: every text cell is a 2×4 dot grid, so a 60×20
/// area plots at 120×80 dots. Axes are fitted to the curve.
/// </summary>
public static class Chart
{
    public static (double X, double Y)[] Series((double X, double Y)[] pts, ChartMode mode)
    {
        if (mode == ChartMode.Sensitivity || pts.Length == 0) return pts;
        var vel = pts.Select(p => (p.X, p.X * p.Y)).ToArray();
        if (mode == ChartMode.Velocity) return vel;
        var gain = new (double X, double Y)[vel.Length];
        for (int i = 0; i < vel.Length; i++)
        {
            var a = vel[Math.Max(i - 1, 0)]; var b = vel[Math.Min(i + 1, vel.Length - 1)];
            double dx = b.X - a.X;
            gain[i] = (vel[i].X, dx > 0 ? (b.Item2 - a.Item2) / dx : pts[i].Y);
        }
        return gain;
    }

    private static readonly int[,] Dot = { { 0x01, 0x08 }, { 0x02, 0x10 }, { 0x04, 0x20 }, { 0x40, 0x80 } };

    private static string Fmt(double v) => Math.Abs(v) >= 100 ? v.ToString("0", CultureInfo.InvariantCulture)
                                          : Math.Abs(v) >= 10 ? v.ToString("0.#", CultureInfo.InvariantCulture)
                                          : v.ToString("0.##", CultureInfo.InvariantCulture);

    /// <summary>The nearest dot at step k of a line; cutting off instead lags behind and jumps at the end.</summary>
    internal static int Between(int from, int to, int k, int steps) => from + (int)Math.Round((to - from) * (double)k / steps);

    /// <summary>Round values inside the range: steps of 1, 2 or 5 times a power of ten, at most <paramref name="most"/>.</summary>
    internal static List<double> Ticks(double min, double max, int most)
    {
        double rough = (max - min) / most;
        double power = Math.Pow(10, Math.Floor(Math.Log10(rough)));
        double step = new[] { 1.0, 2, 5, 10 }.Select(f => f * power).First(v => v >= rough * 0.999);
        var ticks = new List<double>();
        for (double i = Math.Ceiling(min / step - 1e-9); i * step <= max + 1e-9; i++) ticks.Add(Math.Round(i * step, 10) + 0.0);   // + 0.0: never "-0"
        return ticks;
    }

    /// <summary>
    /// Draws the chart inside (x, y, w, h). <paramref name="liveSpeed"/> is the measured
    /// mouse speed (driver output); the dot sits at the input speed that produces it.
    /// </summary>
    public static void Draw(Screen s, int x, int y, int w, int h, (double X, double Y)[] raw, (double X, double Y)[]? compare, ChartMode mode, double liveSpeed)
    {
        const int labelW = 6;
        int cw = w - labelW, ch = h - 2;
        if (cw < 8 || ch < 4 || raw.Length < 2) return;

        var main = Series(raw, mode);
        var other = compare is { Length: > 1 } ? Series(compare, mode) : null;

        double xMax = main.Max(p => p.X);
        var ys = main.Concat(other ?? Array.Empty<(double, double)>()).Select(p => p.Y).ToList();
        double yMin = ys.Min(), yMax = ys.Max();
        if (mode == ChartMode.Velocity) yMin = 0;
        if (yMax - yMin < 0.2) { double mid = (yMin + yMax) / 2; yMin = mid - 0.5; yMax = mid + 0.5; }
        double pad = (yMax - yMin) * 0.08;
        yMin = mode == ChartMode.Velocity ? 0 : Math.Max(0, yMin - pad);
        yMax += pad;

        int pw = cw * 2, ph = ch * 4;
        var dots = new int[cw, ch];
        var dim = new bool[cw, ch];

        int PX(double vx) => (int)Math.Round(vx / xMax * (pw - 1));
        int PY(double vy) => (int)Math.Round((1 - (vy - yMin) / (yMax - yMin)) * (ph - 1));

        void Plot(int px, int py, bool faint)
        {
            if (px < 0 || py < 0 || px >= pw || py >= ph) return;
            int cx = px / 2, cy = py / 4;
            if (faint && dots[cx, cy] != 0 && !dim[cx, cy]) return;   // main curve wins the cell
            dots[cx, cy] |= Dot[py % 4, px % 2];
            dim[cx, cy] = faint && (dim[cx, cy] || dots[cx, cy] == Dot[py % 4, px % 2]);
        }

        void Line((double X, double Y)[] pts, bool faint)
        {
            for (int i = 1; i < pts.Length; i++)
            {
                int x0 = PX(pts[i - 1].X), y0 = PY(pts[i - 1].Y), x1 = PX(pts[i].X), y1 = PY(pts[i].Y);
                int steps = Math.Max(Math.Abs(x1 - x0), Math.Abs(y1 - y0)) + 1;
                for (int k = 0; k <= steps; k++)
                {
                    if (faint && (k % 3 == 2)) continue;   // dashed look for the comparison
                    Plot(Between(x0, x1, k, steps), Between(y0, y1, k, steps), faint);
                }
            }
        }

        // Horizontal guide rows (faint dots every few dots) at round values.
        foreach (var t in Ticks(yMin, yMax, Math.Clamp(ch / 3, 2, 6)))
        {
            int row = PY(t) / 4;
            s.Text(x, y + row, Fmt(t).PadLeft(labelW - 1), Style.Dim);
            for (int cx = 0; cx < cw; cx += 2) s.Put(x + labelW + cx, y + row, '·', Style.Faint);
        }

        if (other != null) Line(other, true);
        Line(main, false);

        for (int cx = 0; cx < cw; cx++)
            for (int cy = 0; cy < ch; cy++)
                if (dots[cx, cy] != 0)
                    s.Put(x + labelW + cx, y + cy, (char)(0x2800 + dots[cx, cy]), dim[cx, cy] ? Style.Dim : Style.Bright);

        // X axis labels.
        for (int k = 0; k <= 4; k++)
        {
            double v = xMax * k / 4;
            string label = Fmt(v);
            int col = x + labelW + (int)Math.Round((cw - 1) * k / 4.0) - (k == 4 ? label.Length - 1 : k == 0 ? 0 : label.Length / 2);
            s.Text(col, y + ch, label, Style.Dim);
        }
        s.Text(x + labelW, y + ch + 1, "INPUT SPEED (COUNTS/MS)", Style.Faint);

        // Live dot: measured speed is driver output, so map it back through the velocity curve.
        if (liveSpeed > 0)
        {
            int i = 1;
            while (i < raw.Length - 1 && raw[i].X * raw[i].Y < liveSpeed) i++;
            var (x0, s0) = raw[i - 1]; var (x1, s1) = raw[i];
            double v0 = x0 * s0, v1 = x1 * s1;
            double t = v1 > v0 ? Math.Clamp((liveSpeed - v0) / (v1 - v0), 0, 1) : 0;
            double inX = x0 + t * (x1 - x0);
            double yAt = main[i - 1].Y + t * (main[i].Y - main[i - 1].Y);
            int px = PX(inX), py = PY(yAt);
            s.Put(x + labelW + Math.Clamp(px / 2, 0, cw - 1), y + Math.Clamp(py / 4, 0, ch - 1), '●', Style.Red);
        }
    }
}
