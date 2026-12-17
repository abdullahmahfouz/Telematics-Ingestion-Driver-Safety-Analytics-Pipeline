using TelematicsPipeline.Api.Models;
using TelematicsPipeline.Api.SafetyEngine;
using Xunit;

namespace TelematicsPipeline.Api.Tests.SafetyEngine;

public class HarshEventGroupingTests
{
    private static readonly DateTimeOffset Start = new(2026, 12, 17, 14, 0, 0, TimeSpan.Zero);

    private static TelematicsRecord Reading(double secondsAfterStart, double accelerationXG) => new()
    {
        DeviceId = "device-a",
        Timestamp = Start.AddSeconds(secondsAfterStart),
        AccelerationXG = accelerationXG,
    };

    [Fact]
    public void StartsNewEvent_HarshReadingWithNoPreviousReading_StartsAnEvent()
    {
        Assert.True(HarshEventGrouping.StartsNewEvent(HarshBrakingDetector.IsHarshBraking, Reading(0, -0.6), previous: null));
    }

    [Fact]
    public void StartsNewEvent_NormalReading_NeverStartsAnEvent()
    {
        Assert.False(HarshEventGrouping.StartsNewEvent(HarshBrakingDetector.IsHarshBraking, Reading(1, -0.1), Reading(0, -0.6)));
    }

    [Fact]
    public void StartsNewEvent_PreviousReadingWasTheSameHarshManoeuvre_ContinuesIt()
    {
        Assert.False(HarshEventGrouping.StartsNewEvent(HarshBrakingDetector.IsHarshBraking, Reading(1, -0.6), Reading(0, -0.6)));
    }

    [Fact]
    public void StartsNewEvent_PreviousReadingWasNormal_StartsAnEvent()
    {
        Assert.True(HarshEventGrouping.StartsNewEvent(HarshBrakingDetector.IsHarshBraking, Reading(1, -0.6), Reading(0, -0.1)));
    }

    [Fact]
    public void StartsNewEvent_PreviousHarshReadingIsBeyondTheGap_StartsAnEvent()
    {
        var gap = HarshEventGrouping.MaxGapWithinEvent.TotalSeconds;

        Assert.True(HarshEventGrouping.StartsNewEvent(HarshBrakingDetector.IsHarshBraking, Reading(gap + 1, -0.6), Reading(0, -0.6)));
    }

    [Fact]
    public void StartsNewEvent_PreviousReadingWasHarshInADifferentWay_StartsAnEvent()
    {
        // Hard acceleration straight into a hard brake is two different events.
        Assert.True(HarshEventGrouping.StartsNewEvent(HarshBrakingDetector.IsHarshBraking, Reading(1, -0.6), Reading(0, 0.5)));
    }
}
