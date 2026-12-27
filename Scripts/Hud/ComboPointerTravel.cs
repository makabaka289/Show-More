namespace CardReminder.Scripts;

// An absolute deadline avoids creeping delays from small back-and-forth mouse movements.
internal struct ComboPointerTravel(ulong start, float distance)
{
    internal const ulong InitialMs = 750;
    private readonly ulong _limit = start + 1800;
    private ulong _deadline = start + InitialMs;
    private float _closest = distance;

    internal void Observe(ulong now, float distanceToPanel)
    {
        if (now >= _deadline || !float.IsFinite(distanceToPanel) || distanceToPanel > _closest - 8f) return;
        _closest = distanceToPanel;
        _deadline = Math.Min(_limit, Math.Max(_deadline, now + 600));
    }

    internal readonly ulong Remaining(ulong now) => _deadline > now ? _deadline - now : 0;
}
