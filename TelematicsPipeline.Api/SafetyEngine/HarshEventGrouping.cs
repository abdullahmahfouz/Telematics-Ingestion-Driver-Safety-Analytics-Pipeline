using TelematicsPipeline.Api.Models;

namespace TelematicsPipeline.Api.SafetyEngine;

/// <summary>
/// Turns per-reading threshold checks into per-manoeuvre events. A device reports about once a
/// second, so one hard brake that lasts 2 seconds produces 2 readings over the threshold -- that
/// is one event, not two. A harsh reading only starts a new event if the device's previous reading
/// wasn't harsh in the same way, or was too long ago to be the same manoeuvre.
/// </summary>
public static class HarshEventGrouping
{
    /// <summary>
    /// Harsh readings closer together than this belong to the same event. Covers a few dropped
    /// 1 Hz readings without merging two separate manoeuvres.
    /// </summary>
    public static readonly TimeSpan MaxGapWithinEvent = TimeSpan.FromSeconds(5);

    public static bool StartsNewEvent(
        Func<TelematicsRecord, bool> isHarsh, TelematicsRecord current, TelematicsRecord? previous)
    {
        if (!isHarsh(current))
        {
            return false;
        }

        var continuesPreviousEvent = previous is not null
            && current.Timestamp - previous.Timestamp <= MaxGapWithinEvent
            && isHarsh(previous);

        return !continuesPreviousEvent;
    }
}
