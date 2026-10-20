using TelematicsPipeline.Simulator;
using Xunit;

namespace TelematicsPipeline.Simulator.Tests;

public class RouteTests
{
    [Fact]
    public void RequiresAtLeastTwoWaypoints()
    {
        Assert.Throws<ArgumentException>(() => new Route([new GeoPoint(43.68, -79.34)]));
    }

    [Fact]
    public void MeasuresDistanceGeographically()
    {
        // One degree of latitude is roughly 111 km anywhere on Earth.
        var metres = Route.DistanceMetres(new GeoPoint(43.0, -79.0), new GeoPoint(44.0, -79.0));

        Assert.InRange(metres, 110_000, 112_000);
    }

    [Fact]
    public void DistanceAccountsForLongitudeConvergingAtHigherLatitudes()
    {
        // A degree of longitude is much shorter than a degree of latitude at Toronto's
        // latitude. Interpolating raw degrees instead of real distance would make the
        // simulated vehicle cover ground at the wrong rate.
        var latitudeDegree = Route.DistanceMetres(new GeoPoint(43.0, -79.0), new GeoPoint(44.0, -79.0));
        var longitudeDegree = Route.DistanceMetres(new GeoPoint(43.0, -79.0), new GeoPoint(43.0, -78.0));

        Assert.True(longitudeDegree < latitudeDegree * 0.8, "longitude degrees should be visibly shorter here");
    }

    [Fact]
    public void ClampsToTheEndpointsOutsideTheRoute()
    {
        var route = Route.DonValleyParkway();

        var (beforeStart, _) = route.PositionAt(-100);
        var (afterEnd, _) = route.PositionAt(route.TotalMetres + 5_000);

        Assert.Equal(route.PositionAt(0).Position, beforeStart);
        Assert.Equal(route.PositionAt(route.TotalMetres).Position, afterEnd);
    }

    [Fact]
    public void AdvancesAlongTheRouteAsDistanceIncreases()
    {
        var route = Route.DonValleyParkway();

        var start = route.PositionAt(0).Position;
        var quarter = route.PositionAt(route.TotalMetres * 0.25).Position;
        var end = route.PositionAt(route.TotalMetres).Position;

        Assert.True(Route.DistanceMetres(start, quarter) < Route.DistanceMetres(start, end));
    }

    public static IEnumerable<object[]> AllNamedRoutes()
    {
        yield return [Route.DonValleyParkway()];
        yield return [Route.GardinerExpressway()];
        yield return [Route.Highway427()];
        yield return [Route.Highway401()];
    }

    [Theory]
    [MemberData(nameof(AllNamedRoutes))]
    public void HeadingChangesGraduallyRatherThanJumpingAtWaypoints(Route route)
    {
        // Guards the look-ahead heading fix. Taking the current segment's bearing made
        // heading constant within a segment and snap at each waypoint -- the yaw rate was
        // zero almost everywhere and spiked at the seams, so curves reported no lateral G.
        // The real invariant is that no single step turns the vehicle sharply. Runs against
        // every named route, not just one -- each was fetched from a real road and could in
        // principle carry its own GPS-digitization kink.
        var previous = route.PositionAt(0).HeadingDegrees;
        var largestStep = 0.0;

        for (var metres = 5.0; metres < route.TotalMetres; metres += 5)
        {
            var heading = route.PositionAt(metres).HeadingDegrees;
            var step = Math.Abs((heading - previous + 540) % 360 - 180);
            largestStep = Math.Max(largestStep, step);
            previous = heading;
        }

        Assert.True(largestStep > 0.01, "heading never changed at all -- curves would produce no lateral force");
        Assert.True(largestStep < 5, $"heading snapped {largestStep:F1} degrees in 5 metres, which is a jump, not a curve");
    }

    [Fact]
    public void ForDevice_IsDeterministic()
    {
        // Same device ID must always resolve to the same route -- otherwise re-running the
        // simulator for one device would silently redraw a different trail each time.
        var first = Route.ForDevice("FLEET-101");
        var second = Route.ForDevice("FLEET-101");

        Assert.Equal(first.PositionAt(0).Position, second.PositionAt(0).Position);
        Assert.Equal(first.TotalMetres, second.TotalMetres);
    }

    [Fact]
    public void ForDevice_GivesDifferentDevicesVisiblyDifferentRoutes()
    {
        // The whole point: a fleet of devices shouldn't all retrace the exact same trail.
        var routes = new[] { "b2A83F1", "FLEET-101", "FLEET-102", "FLEET-103", "SIM-01", "SIM-02" }
            .Select(id => Route.ForDevice(id).PositionAt(0).Position)
            .Distinct()
            .Count();

        Assert.True(routes > 1, "every device resolved to the same route's starting point");
    }

    [Fact]
    public void ByName_ResolvesEveryAdvertisedName()
    {
        // Route.Names is what the simulator prints when --route is wrong, so every name it
        // lists must actually resolve.
        Assert.All(Route.Names, name => Assert.NotNull(Route.ByName(name)));
    }

    [Fact]
    public void ByName_IsCaseInsensitiveAndRejectsUnknownNames()
    {
        Assert.NotNull(Route.ByName("DVP"));
        Assert.Null(Route.ByName("autobahn"));
    }

    [Fact]
    public void EveryNamedRouteIsADifferentRoad()
    {
        // The reason --route exists: a fleet can be given four trails that never overlap.
        // Starting points alone are enough to tell the corridors apart.
        var starts = Route.Names.Select(name => Route.ByName(name)!.PositionAt(0).Position).Distinct().Count();

        Assert.Equal(Route.Names.Count, starts);
    }

    [Theory]
    [MemberData(nameof(AllNamedRoutes))]
    public void EveryNamedRouteVisiblyBendsAwayFromAStraightLine(Route route)
    {
        // Guards the "why is it a straight line" complaint. A freeway can be validly smooth and
        // still be dull on a map -- Allen Road bows only ~58 m from the straight line between
        // its endpoints over 2 km. Measure how far the trail strays from that chord instead.
        var start = route.PositionAt(0).Position;
        var end = route.PositionAt(route.TotalMetres).Position;

        // Local flat projection, metres east/north of the start -- accurate to well under a
        // metre over 2 km, which is plenty for a 120 m threshold.
        static (double X, double Y) Project(GeoPoint origin, GeoPoint point) => (
            (point.Longitude - origin.Longitude) * 111_320 * Math.Cos(origin.Latitude * Math.PI / 180),
            (point.Latitude - origin.Latitude) * 111_320);

        var (endX, endY) = Project(start, end);
        var chordLength = Math.Sqrt(endX * endX + endY * endY);

        var maxBow = 0.0;
        for (var metres = 0.0; metres <= route.TotalMetres; metres += 20)
        {
            var (x, y) = Project(start, route.PositionAt(metres).Position);
            maxBow = Math.Max(maxBow, Math.Abs(endX * y - endY * x) / chordLength);
        }

        Assert.True(maxBow >= 120, $"route only bows {maxBow:F0} m from a straight line -- it will look like one on the map");
    }

    [Fact]
    public void BearingPointsInTheExpectedCompassDirection()
    {
        var due_north = Route.BearingDegrees(new GeoPoint(43.0, -79.0), new GeoPoint(44.0, -79.0));
        var due_east = Route.BearingDegrees(new GeoPoint(43.0, -79.0), new GeoPoint(43.0, -78.0));

        Assert.InRange(due_north, 0, 1);
        Assert.InRange(due_east, 89, 91);
    }
}
