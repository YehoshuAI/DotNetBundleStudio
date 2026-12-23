namespace DotNetBundleStudio;

// A monotonic, foreground-only timeline. Explicit in-app animation settings
// control playback, independently of Windows' unrelated global UI animation switch.
internal sealed class GuardianPlayback
{
    private const double CycleSeconds = 12;
    private double? lastTick;
    private double elapsed;
    public double Cycle => elapsed;
    public bool Manifesting => Cycle is >= 1.8 and < 6.7;
    public void Advance(double now)
    {
        if (!double.IsFinite(now)) return;
        if (lastTick is double previous && now >= previous)
            elapsed = (elapsed + (now - previous)) % CycleSeconds;
        lastTick = now;
    }
    public void Pause() => lastTick = null;
    public void Reset() { elapsed = 0; lastTick = null; }
    public int Frame(int count, int fps)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(count, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(fps, 1);
        int normal = (int)Math.Floor(Cycle * fps);
        if (normal < count) return normal;
        // Continue natural motion during the four-second rest interval rather
        // than holding a still frame: gently alternate the clip's final second.
        int span = Math.Min(count - 1, fps - 1);
        if (span <= 0) return count - 1;
        int step = (normal - count + 1) % (span * 2);
        int back = step <= span ? step : span * 2 - step;
        return count - 1 - back;
    }
}
