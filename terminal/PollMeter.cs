namespace RawAccel.Terminal;

/// <summary>
/// Report rate of a mouse from report arrival times. Counts reports in 100 ms
/// windows of continuous movement (a pause over 50 ms starts again) and keeps the
/// highest window of the last 3 s, because a slow hand makes the mouse report less
/// often than it can.
/// </summary>
public sealed class PollMeter
{
    private const double WindowMs = 100, PauseMs = 50, HoldMs = 3000;
    private static readonly int[] Standard = { 125, 250, 500, 1000, 2000, 4000, 8000 };

    private readonly Queue<double> times = new();
    private double lastMs = double.NegativeInfinity, movingSinceMs, setMs = double.NegativeInfinity;

    /// <summary>Measured reports per second; 0 until there was enough movement.</summary>
    public int Hz { get; private set; }

    public void Report(double nowMs)
    {
        if (nowMs - lastMs > PauseMs) { times.Clear(); movingSinceMs = nowMs; }
        lastMs = nowMs;
        times.Enqueue(nowMs);
        while (nowMs - times.Peek() > WindowMs) times.Dequeue();

        if (nowMs - movingSinceMs < WindowMs || times.Count < 8) return;
        double span = nowMs - times.Peek();
        if (span <= 0) return;
        int hz = (int)Math.Round((times.Count - 1) * 1000.0 / span);
        if (hz > Hz || nowMs - setMs > HoldMs) { Hz = hz; setMs = nowMs; }
    }

    /// <summary>The standard rate within 12 %, else the value itself; 0 stays 0.</summary>
    public static int Snap(int hz)
    {
        if (hz <= 0) return 0;
        int near = Standard.OrderBy(s => Math.Abs(s - hz)).First();
        return Math.Abs(near - hz) <= near * 0.12 ? near : hz;
    }

    /// <summary>"1000 HZ" when within 12 % of a standard rate, else "~873 HZ".</summary>
    public static string Label(int hz)
    {
        if (hz <= 0) return "";
        int snapped = Snap(hz);
        return snapped != hz || Standard.Contains(hz) ? $"{snapped} HZ" : $"~{hz} HZ";
    }
}
