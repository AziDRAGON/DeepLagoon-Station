namespace Content.Server.Body.Systems;

internal static class BodyUpdateSchedule
{
    // Bodies created together otherwise run every synchronized 1/2/3-second cycle in one tick.
    // Mix the high bits because the organs and inventory of identical mobs give IDs a regular stride.
    // Apply the same offset to the body and its organs once, never to the recurring interval.
    public static TimeSpan InitialOffset(EntityUid body, TimeSpan tickPeriod)
    {
        var hash = unchecked((uint) body.Id * 2654435761u);
        var phase = (hash >> 16) % 3;
        return TimeSpan.FromTicks(phase * Math.Min(tickPeriod.Ticks, TimeSpan.TicksPerSecond / 30));
    }
}
