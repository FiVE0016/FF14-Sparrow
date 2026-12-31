// Match a JUMP action to the same binding's two independent down observations.
// Only slot masks and short-lived timestamps survive a sample.
internal struct JumpEvidence
{
    internal enum Result { None, Confirmed, GameOnly }
    internal const int WindowMs = 120;
    private long last, pendingUntil;
    private int held, observed;
    private bool reported, blocked;
    private Slot primary, alternate, padPrimary, padAlternate;

    private struct Slot
    {
        private long deviceUntil, bindingUntil;

        internal bool Read(long now, int mask, int deviceEdge, int bindingEdge)
        {
            if ((deviceEdge & mask) != 0) deviceUntil = now + WindowMs;
            if ((bindingEdge & mask) != 0) bindingUntil = now + WindowMs;
            return now < deviceUntil && now < bindingUntil;
        }
    }

    internal void Block()
    {
        this = default;
        blocked = true;
    }

    internal Result Read(long now, bool action, int bindings, int devices)
    {
        if (last != 0 && (now < last || now - last > 500)) Block();
        last = now;
        var released = !action && (bindings | devices) == 0;
        if (blocked)
        {
            if (released) blocked = false;
            return Result.None;
        }
        if (reported)
        {
            if (released) this = default;
            return Result.None;
        }
        if (pendingUntil != 0 && now >= pendingUntil) return Finish(false, released);
        if (action && pendingUntil == 0) pendingUntil = now + WindowMs;

        int hardware = devices & ~held, game = bindings & ~observed;
        held = devices;
        observed = bindings;
        bool match = primary.Read(now, 1, hardware, game) | alternate.Read(now, 2, hardware, game) |
            padPrimary.Read(now, 4, hardware, game) | padAlternate.Read(now, 8, hardware, game);
        return pendingUntil != 0 && match ? Finish(true, released) : Result.None;
    }

    // A recorder can close on the very frame control was relinquished.
    internal Result Flush() => pendingUntil == 0 ? Result.None : Finish(false, false);

    private Result Finish(bool confirmed, bool released)
    {
        this = default;
        reported = !released;
        return confirmed ? Result.Confirmed : Result.GameOnly;
    }
}
