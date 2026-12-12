namespace Rhinoscape.Plugin.Core;

/// <summary>
/// Decides when the idle handler should flush the ChangeQueue. Flushes at most every
/// <see cref="MinIntervalMs"/> after a change notification, and at least every
/// <see cref="PollIntervalMs"/> regardless, as a safety net in case a notification is missed.
/// Time is passed in so the policy is testable.
/// </summary>
public sealed class FlushThrottle
{
    private double _last = double.NegativeInfinity;
    private bool _dirty = true; // the first flush delivers CreateWorld's content

    public FlushThrottle(double minIntervalMs = 50, double pollIntervalMs = 500)
    {
        MinIntervalMs = minIntervalMs;
        PollIntervalMs = pollIntervalMs;
    }

    public double MinIntervalMs { get; }
    public double PollIntervalMs { get; }
    public bool IsDirty => _dirty;

    public void MarkDirty() => _dirty = true;

    public bool ShouldFlush(double nowMs)
    {
        double since = nowMs - _last;
        return (_dirty && since >= MinIntervalMs) || since >= PollIntervalMs;
    }

    public void Flushed(double nowMs)
    {
        _last = nowMs;
        _dirty = false;
    }
}
