namespace SimpleFile.Core;

/// <summary>Whether something that is done at most once per interval is due again.</summary>
public static class OncePerInterval
{
    /// <summary>
    /// True when nothing was done yet (<paramref name="last"/> is null), when more than
    /// <paramref name="interval"/> has passed since, or when the clock is before <paramref name="last"/>. The
    /// difference is never left to overflow: a difference that cannot be taken counts as due.
    /// </summary>
    public static bool IsDue(long now, long? last, long interval)
    {
        if (last is not { } then || now < then)
        {
            return true;
        }

        // now >= then, so the difference is not negative; it can only be too large for the type.
        var elapsed = unchecked((ulong)now - (ulong)then);
        return elapsed > (ulong)Math.Max(0, interval);
    }
}
