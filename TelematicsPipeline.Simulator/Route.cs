namespace TelematicsPipeline.Simulator;

public readonly record struct GeoPoint(double Latitude, double Longitude);

/// <summary>
/// A path made of lat/lon waypoints, with the geometry needed to place a vehicle
/// part-way along it. Distances use the haversine formula so a simulated vehicle
/// covers ground at a realistic rate rather than interpolating raw degrees
/// (a degree of longitude is much shorter than a degree of latitude at this latitude).
/// </summary>
public sealed class Route
{
    private const double EarthRadiusMetres = 6_371_000;

    private readonly IReadOnlyList<GeoPoint> _waypoints;
    private readonly double[] _cumulativeMetres;

    public Route(IReadOnlyList<GeoPoint> waypoints)
    {
        if (waypoints.Count < 2)
        {
            throw new ArgumentException("A route needs at least two waypoints.", nameof(waypoints));
        }

        _waypoints = waypoints;
        _cumulativeMetres = new double[waypoints.Count];

        for (var i = 1; i < waypoints.Count; i++)
        {
            _cumulativeMetres[i] = _cumulativeMetres[i - 1] + DistanceMetres(waypoints[i - 1], waypoints[i]);
        }
    }

    public double TotalMetres => _cumulativeMetres[^1];

    /// <summary>Look-ahead used to smooth heading through curves.</summary>
    private const double HeadingLookAheadMetres = 40;

    /// <summary>
    /// Position and compass heading at a given distance along the route.
    /// Past the end, the vehicle stays at the final waypoint.
    ///
    /// Heading is taken toward a point a little further along rather than from the
    /// current segment's bearing. Segment bearing is constant within a segment, so it
    /// would make the vehicle appear to turn instantly at each waypoint and drive
    /// perfectly straight in between -- yielding zero lateral G through the curves.
    /// </summary>
    public (GeoPoint Position, double HeadingDegrees) PositionAt(double metresTravelled)
    {
        var position = InterpolateAt(metresTravelled);
        var ahead = InterpolateAt(Math.Min(metresTravelled + HeadingLookAheadMetres, TotalMetres));

        var heading = DistanceMetres(position, ahead) < 0.5
            ? BearingDegrees(_waypoints[^2], _waypoints[^1])
            : BearingDegrees(position, ahead);

        return (position, heading);
    }

    private GeoPoint InterpolateAt(double metresTravelled)
    {
        if (metresTravelled <= 0)
        {
            return _waypoints[0];
        }

        if (metresTravelled >= TotalMetres)
        {
            return _waypoints[^1];
        }

        var segment = 1;
        while (_cumulativeMetres[segment] < metresTravelled)
        {
            segment++;
        }

        var start = _waypoints[segment - 1];
        var end = _waypoints[segment];
        var segmentLength = _cumulativeMetres[segment] - _cumulativeMetres[segment - 1];
        var fraction = segmentLength <= 0 ? 0 : (metresTravelled - _cumulativeMetres[segment - 1]) / segmentLength;

        return new GeoPoint(
            start.Latitude + (end.Latitude - start.Latitude) * fraction,
            start.Longitude + (end.Longitude - start.Longitude) * fraction);
    }

    public static double DistanceMetres(GeoPoint from, GeoPoint to)
    {
        var lat1 = DegreesToRadians(from.Latitude);
        var lat2 = DegreesToRadians(to.Latitude);
        var deltaLat = DegreesToRadians(to.Latitude - from.Latitude);
        var deltaLon = DegreesToRadians(to.Longitude - from.Longitude);

        var a = Math.Sin(deltaLat / 2) * Math.Sin(deltaLat / 2)
                + Math.Cos(lat1) * Math.Cos(lat2) * Math.Sin(deltaLon / 2) * Math.Sin(deltaLon / 2);

        return EarthRadiusMetres * 2 * Math.Atan2(Math.Sqrt(a), Math.Sqrt(1 - a));
    }

    public static double BearingDegrees(GeoPoint from, GeoPoint to)
    {
        var lat1 = DegreesToRadians(from.Latitude);
        var lat2 = DegreesToRadians(to.Latitude);
        var deltaLon = DegreesToRadians(to.Longitude - from.Longitude);

        var y = Math.Sin(deltaLon) * Math.Cos(lat2);
        var x = Math.Cos(lat1) * Math.Sin(lat2) - Math.Sin(lat1) * Math.Cos(lat2) * Math.Cos(deltaLon);

        return (RadiansToDegrees(Math.Atan2(y, x)) + 360) % 360;
    }

    private static double DegreesToRadians(double degrees) => degrees * Math.PI / 180;

    private static double RadiansToDegrees(double radians) => radians * 180 / Math.PI;

    /// <summary>
    /// Picks one of the named routes for a device, deterministically -- the same device ID
    /// always gets the same route (reproducible runs), but different devices get visibly
    /// different paths on the map instead of every simulated vehicle retracing the exact
    /// same trail. Uses a hand-rolled hash rather than string.GetHashCode(), which .NET
    /// randomizes per-process by design and would make the mapping change between runs.
    ///
    /// A hash can't promise that any two particular devices land on different routes (with
    /// four routes, some pair of five devices must collide). When a fleet needs distinct
    /// trails, pick them explicitly with <see cref="ByName"/> / the simulator's --route flag.
    /// </summary>
    public static Route ForDevice(string deviceId)
    {
        Route[] routes = [DonValleyParkway(), GardinerExpressway(), Highway427(), Highway401()];

        var hash = 0;
        foreach (var c in deviceId)
        {
            hash = hash * 31 + c;
        }

        return routes[Math.Abs(hash) % routes.Length];
    }

    /// <summary>Route names accepted by <see cref="ByName"/>, for the simulator's --route flag.</summary>
    public static readonly IReadOnlyList<string> Names = ["dvp", "gardiner", "427", "401"];

    /// <summary>The named route, or null if the name isn't one of <see cref="Names"/>.</summary>
    public static Route? ByName(string name) => name.ToLowerInvariant() switch
    {
        "dvp" => DonValleyParkway(),
        "gardiner" => GardinerExpressway(),
        "427" => Highway427(),
        "401" => Highway401(),
        _ => null,
    };

    /// <summary>
    /// Southbound along a real mainline stretch of the Don Valley Parkway in Toronto --
    /// fetched once from the Mapbox Directions API (driving profile), not a hand-picked
    /// handful of points connected by straight lines. This specific window was chosen by
    /// searching the fetched route for a stretch clear of both interchange ramps (no
    /// waypoint-to-waypoint heading jump above the smoothing tolerance) and unrealistic
    /// derived G-force (replaying this trip's speed profile through the route's real
    /// curvature never exceeds what a genuine highway curve produces at that speed).
    /// </summary>
    public static Route DonValleyParkway() => new(
    [
        new GeoPoint(43.721164, -79.329901),
        new GeoPoint(43.721100, -79.329831),
        new GeoPoint(43.720937, -79.329724),
        new GeoPoint(43.720802, -79.329655),
        new GeoPoint(43.720629, -79.329473),
        new GeoPoint(43.720402, -79.329360),
        new GeoPoint(43.719668, -79.328925),
        new GeoPoint(43.719201, -79.328602),
        new GeoPoint(43.719020, -79.328478),
        new GeoPoint(43.718975, -79.328441),
        new GeoPoint(43.718229, -79.327866),
        new GeoPoint(43.717582, -79.327362),
        new GeoPoint(43.716896, -79.326796),
        new GeoPoint(43.716188, -79.326230),
        new GeoPoint(43.715798, -79.325970),
        new GeoPoint(43.715424, -79.325776),
        new GeoPoint(43.715021, -79.325624),
        new GeoPoint(43.714610, -79.325527),
        new GeoPoint(43.714242, -79.325500),
        new GeoPoint(43.713873, -79.325514),
        new GeoPoint(43.713489, -79.325575),
        new GeoPoint(43.713086, -79.325693),
        new GeoPoint(43.712807, -79.325801),
        new GeoPoint(43.712499, -79.325967),
        new GeoPoint(43.712113, -79.326238),
        new GeoPoint(43.711721, -79.326584),
        new GeoPoint(43.711454, -79.326868),
        new GeoPoint(43.711065, -79.327345),
        new GeoPoint(43.710644, -79.327943),
        new GeoPoint(43.710181, -79.328568),
        new GeoPoint(43.709776, -79.329134),
        new GeoPoint(43.709371, -79.329670),
        new GeoPoint(43.709016, -79.330118),
        new GeoPoint(43.708744, -79.330424),
        new GeoPoint(43.708421, -79.330727),
        new GeoPoint(43.708023, -79.331009),
        new GeoPoint(43.707529, -79.331269),
        new GeoPoint(43.707075, -79.331427),
        new GeoPoint(43.706648, -79.331538),
        new GeoPoint(43.706164, -79.331630),
        new GeoPoint(43.705704, -79.331734),
        new GeoPoint(43.705585, -79.331763),
        new GeoPoint(43.704824, -79.331925),
    ]);

    /// <summary>Eastbound along a real mainline stretch of the Gardiner Expressway in
    /// Toronto, validated the same way as <see cref="DonValleyParkway"/>.</summary>
    public static Route GardinerExpressway() => new(
    [
        new GeoPoint(43.630320, -79.476899),
        new GeoPoint(43.630361, -79.476840),
        new GeoPoint(43.630513, -79.476601),
        new GeoPoint(43.630741, -79.476235),
        new GeoPoint(43.630883, -79.476001),
        new GeoPoint(43.631004, -79.475841),
        new GeoPoint(43.631202, -79.475650),
        new GeoPoint(43.631241, -79.475596),
        new GeoPoint(43.631259, -79.475558),
        new GeoPoint(43.631656, -79.475200),
        new GeoPoint(43.631893, -79.474954),
        new GeoPoint(43.632165, -79.474587),
        new GeoPoint(43.632371, -79.474273),
        new GeoPoint(43.632514, -79.474053),
        new GeoPoint(43.633234, -79.472586),
        new GeoPoint(43.633359, -79.472301),
        new GeoPoint(43.633407, -79.472191),
        new GeoPoint(43.633433, -79.472120),
        new GeoPoint(43.633500, -79.471943),
        new GeoPoint(43.633664, -79.471356),
        new GeoPoint(43.633691, -79.471236),
        new GeoPoint(43.633720, -79.471072),
        new GeoPoint(43.633786, -79.470707),
        new GeoPoint(43.633846, -79.470430),
        new GeoPoint(43.633912, -79.470152),
        new GeoPoint(43.633955, -79.470002),
        new GeoPoint(43.634005, -79.469850),
        new GeoPoint(43.634059, -79.469697),
        new GeoPoint(43.634123, -79.469540),
        new GeoPoint(43.634237, -79.469308),
        new GeoPoint(43.634488, -79.468894),
        new GeoPoint(43.634720, -79.468487),
        new GeoPoint(43.634899, -79.468153),
        new GeoPoint(43.634912, -79.468127),
        new GeoPoint(43.634975, -79.467986),
        new GeoPoint(43.635235, -79.467453),
        new GeoPoint(43.635497, -79.466854),
        new GeoPoint(43.635742, -79.466258),
        new GeoPoint(43.635832, -79.466041),
        new GeoPoint(43.635957, -79.465698),
        new GeoPoint(43.636088, -79.465324),
        new GeoPoint(43.636134, -79.465180),
        new GeoPoint(43.636356, -79.464420),
        new GeoPoint(43.636404, -79.464282),
        new GeoPoint(43.636487, -79.464041),
        new GeoPoint(43.636551, -79.463902),
        new GeoPoint(43.636630, -79.463737),
        new GeoPoint(43.636873, -79.463348),
        new GeoPoint(43.636990, -79.463140),
        new GeoPoint(43.637091, -79.462935),
        new GeoPoint(43.637218, -79.462631),
        new GeoPoint(43.637273, -79.462469),
        new GeoPoint(43.637320, -79.462303),
        new GeoPoint(43.637374, -79.462088),
        new GeoPoint(43.637420, -79.461845),
        new GeoPoint(43.637451, -79.461605),
        new GeoPoint(43.637475, -79.461346),
        new GeoPoint(43.637477, -79.461129),
        new GeoPoint(43.637470, -79.460607),
        new GeoPoint(43.637478, -79.460365),
        new GeoPoint(43.637513, -79.460054),
        new GeoPoint(43.637531, -79.459947),
        new GeoPoint(43.637554, -79.459813),
        new GeoPoint(43.637606, -79.459570),
        new GeoPoint(43.637699, -79.459091),
        new GeoPoint(43.637733, -79.458926),
        new GeoPoint(43.637830, -79.458414),
        new GeoPoint(43.637931, -79.457909),
        new GeoPoint(43.637965, -79.457673),
        new GeoPoint(43.638004, -79.457394),
        new GeoPoint(43.638038, -79.457098),
        new GeoPoint(43.638061, -79.456850),
        new GeoPoint(43.638091, -79.456524),
        new GeoPoint(43.638105, -79.456271),
        new GeoPoint(43.638118, -79.455803),
        new GeoPoint(43.638114, -79.455441),
        new GeoPoint(43.638111, -79.455226),
    ]);

    /// <summary>A sweeping stretch of Highway 427 through its interchange with Highway 401 in
    /// Etobicoke (a freeway-to-freeway connector, not straight mainline), validated the same way
    /// as <see cref="DonValleyParkway"/>. It bows roughly 590 m away from the straight line
    /// between its endpoints, so on the map it reads as a curve rather than a straight road.</summary>
    public static Route Highway427() => new(
    [
        new GeoPoint(43.672341, -79.577957),
        new GeoPoint(43.672374, -79.578216),
        new GeoPoint(43.672396, -79.578484),
        new GeoPoint(43.672406, -79.578674),
        new GeoPoint(43.672410, -79.578858),
        new GeoPoint(43.672407, -79.579076),
        new GeoPoint(43.672402, -79.579263),
        new GeoPoint(43.672390, -79.579485),
        new GeoPoint(43.672379, -79.579677),
        new GeoPoint(43.672360, -79.579879),
        new GeoPoint(43.672342, -79.580050),
        new GeoPoint(43.672308, -79.580320),
        new GeoPoint(43.672277, -79.580572),
        new GeoPoint(43.672183, -79.581353),
        new GeoPoint(43.672175, -79.581414),
        new GeoPoint(43.672131, -79.581730),
        new GeoPoint(43.671878, -79.583598),
        new GeoPoint(43.671833, -79.583927),
        new GeoPoint(43.671659, -79.585223),
        new GeoPoint(43.671619, -79.585529),
        new GeoPoint(43.671591, -79.585805),
        new GeoPoint(43.671572, -79.586097),
        new GeoPoint(43.671560, -79.586375),
        new GeoPoint(43.671563, -79.586740),
        new GeoPoint(43.671575, -79.587071),
        new GeoPoint(43.671621, -79.587530),
        new GeoPoint(43.671652, -79.587765),
        new GeoPoint(43.671693, -79.588000),
        new GeoPoint(43.671749, -79.588196),
        new GeoPoint(43.671819, -79.588387),
        new GeoPoint(43.671834, -79.588440),
        new GeoPoint(43.671888, -79.588642),
        new GeoPoint(43.671950, -79.588846),
        new GeoPoint(43.672032, -79.589067),
        new GeoPoint(43.672125, -79.589284),
        new GeoPoint(43.672192, -79.589436),
        new GeoPoint(43.672271, -79.589587),
        new GeoPoint(43.672357, -79.589748),
        new GeoPoint(43.672438, -79.589889),
        new GeoPoint(43.672613, -79.590144),
        new GeoPoint(43.672793, -79.590374),
        new GeoPoint(43.672970, -79.590580),
        new GeoPoint(43.673057, -79.590674),
        new GeoPoint(43.673157, -79.590769),
        new GeoPoint(43.673370, -79.590953),
        new GeoPoint(43.673611, -79.591153),
        new GeoPoint(43.673818, -79.591286),
        new GeoPoint(43.674016, -79.591412),
        new GeoPoint(43.674255, -79.591550),
        new GeoPoint(43.674510, -79.591675),
        new GeoPoint(43.674748, -79.591781),
        new GeoPoint(43.674948, -79.591858),
        new GeoPoint(43.675212, -79.591947),
        new GeoPoint(43.675411, -79.592001),
        new GeoPoint(43.675648, -79.592048),
        new GeoPoint(43.675954, -79.592102),
        new GeoPoint(43.676280, -79.592148),
        new GeoPoint(43.676517, -79.592187),
        new GeoPoint(43.676772, -79.592228),
        new GeoPoint(43.677653, -79.592377),
        new GeoPoint(43.678768, -79.592562),
        new GeoPoint(43.678931, -79.592594),
        new GeoPoint(43.679129, -79.592636),
        new GeoPoint(43.679340, -79.592687),
        new GeoPoint(43.679562, -79.592748),
        new GeoPoint(43.679755, -79.592810),
        new GeoPoint(43.680029, -79.592922),
        new GeoPoint(43.680282, -79.593037),
        new GeoPoint(43.680523, -79.593164),
        new GeoPoint(43.680744, -79.593291),
        new GeoPoint(43.681007, -79.593465),
        new GeoPoint(43.681263, -79.593657),
        new GeoPoint(43.681576, -79.593930),
    ]);

    /// <summary>Eastbound along a real mainline stretch of Highway 401 in Toronto's east end,
    /// validated the same way as <see cref="DonValleyParkway"/>. Bends through about 70
    /// degrees, bowing roughly 430 m away from the straight line between its endpoints.</summary>
    public static Route Highway401() => new(
    [
        new GeoPoint(43.798053, -79.162731),
        new GeoPoint(43.796974, -79.159583),
        new GeoPoint(43.796840, -79.159239),
        new GeoPoint(43.796307, -79.157665),
        new GeoPoint(43.796083, -79.157000),
        new GeoPoint(43.795764, -79.155987),
        new GeoPoint(43.795531, -79.154990),
        new GeoPoint(43.795369, -79.153804),
        new GeoPoint(43.795306, -79.153015),
        new GeoPoint(43.795289, -79.152335),
        new GeoPoint(43.795281, -79.152131),
        new GeoPoint(43.795285, -79.151525),
        new GeoPoint(43.795293, -79.151101),
        new GeoPoint(43.795376, -79.150293),
        new GeoPoint(43.795518, -79.149254),
        new GeoPoint(43.795640, -79.148646),
        new GeoPoint(43.795762, -79.148143),
        new GeoPoint(43.795926, -79.147494),
        new GeoPoint(43.796149, -79.146845),
        new GeoPoint(43.796371, -79.146243),
        new GeoPoint(43.796758, -79.145399),
        new GeoPoint(43.797089, -79.144773),
        new GeoPoint(43.797562, -79.143914),
        new GeoPoint(43.798009, -79.143244),
        new GeoPoint(43.798973, -79.141909),
        new GeoPoint(43.799338, -79.141385),
        new GeoPoint(43.799989, -79.140448),
        new GeoPoint(43.800299, -79.139969),
    ]);
}
