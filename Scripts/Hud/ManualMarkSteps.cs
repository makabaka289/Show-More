namespace CardReminder.Scripts;

internal enum MarkChange { None, Advanced, Completed, Invalidated }

/// <summary>Track exact instances. Two copies of the same card or potion are distinct steps.</summary>
internal sealed class ManualMarkSteps<T>(T first, T? second = null) where T : class
{
    public T First { get; } = first;
    public T? Second { get; } = second;
    public int Completed { get; private set; }
    public T? Current => Completed switch { 0 => First, 1 => Second, _ => null };
    public bool InUse { get; private set; }

    // Re-picking the first object reduces the selection to a single mark.
    public ManualMarkSteps<T> Pick(T item) => new(First, ReferenceEquals(item, First) ? null : item);

    public void BeginUse(T item)
    {
        if (ReferenceEquals(item, Current)) InUse = true;
    }

    public MarkChange Used(T item, bool targetMatches = true)
    {
        if (Current == null) return MarkChange.None;
        if (!ReferenceEquals(item, Current))
            return ReferenceEquals(item, Second) ? MarkChange.Invalidated : MarkChange.None;

        InUse = false;
        if (!targetMatches) return MarkChange.Invalidated;
        Completed++;
        return Current == null ? MarkChange.Completed : MarkChange.Advanced;
    }

    // Playing moves the item out of its slot before resolution. Dropping or discarding
    // an item also removes it, but must never count as a completed step.
    public bool StillPossible(Func<T, bool> held)
        => Current == null || ((InUse || held(Current)) && (Completed != 0 || Second == null || held(Second)));
}
