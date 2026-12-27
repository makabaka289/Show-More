namespace CardReminder.Scripts;

/// <summary>One-shot cues on the current mark. All times use the same monotonic millisecond clock.</summary>
internal struct ManualMarkMotion
{
    private ulong? _lockedAt;
    private ulong? _sweepAt;
    private ulong? _handoffAt;
    private ulong? _pickedAt;
    private int _pickedStep;

    internal void Pick(ulong now, int step)
    {
        this = default;
        _pickedStep = step;
        _pickedAt = now;
    }

    internal void LockEnemy(ulong now)
    {
        this = default;
        _lockedAt = now;
    }

    internal void Present(ulong now, bool received, int sent, bool target, bool second)
    {
        // A receiver has no local draft. A sender keeps the existing lock without replaying it.
        if (received)
        {
            Pick(now, 1);
            if (target) _lockedAt = now;
        }
        _sweepAt = (received || sent > 0) && (target || second) ? now : null;
    }

    internal void Advance(ulong now, bool mine)
    {
        this = default;
        if (!mine) return;
        Pick(now, 2);
        _handoffAt = now;
    }

    // Progress 1 means idle, including before a cue has ever started.
    private static float Progress(ulong now, ulong? start, ulong duration)
        => start is { } at && now >= at && now - at < duration ? (now - at) / (float)duration : 1f;

    internal readonly float EnemyLock(ulong now) => Progress(now, _lockedAt, 360);
    internal readonly float Sweep(ulong now) => Progress(now, _sweepAt, 460);
    internal readonly float Handoff(ulong now) => Progress(now, _handoffAt, 1100);
    internal readonly float Badge(ulong now, int step) => step == _pickedStep ? Progress(now, _pickedAt, 580) : 1;
}
