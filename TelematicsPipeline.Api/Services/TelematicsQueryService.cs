using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore;
using TelematicsPipeline.Api.Models;
using TelematicsPipeline.Api.Persistence;
using TelematicsPipeline.Api.SafetyEngine;

namespace TelematicsPipeline.Api.Services;

/// <summary>
/// Read-only queries over persisted telematics data for the API's GET endpoints.
/// Keeps EF Core query logic out of the controller so it can be unit tested independently.
/// </summary>
public sealed class TelematicsQueryService(TelematicsDbContext db)
{
    // SQL-translatable versions of the three detectors, built on the detectors' own threshold
    // constants so the ingest-time count and these query-time counts can't drift apart.
    private static readonly Expression<Func<TelematicsRecord, bool>> IsHarshBraking =
        r => r.AccelerationXG != null && r.AccelerationXG <= HarshBrakingDetector.HarshBrakingThresholdG;

    private static readonly Expression<Func<TelematicsRecord, bool>> IsHarshCornering =
        r => r.AccelerationYG != null && Math.Abs(r.AccelerationYG!.Value) >= HarshCorneringDetector.HarshCorneringThresholdG;

    private static readonly Expression<Func<TelematicsRecord, bool>> IsHarshAcceleration =
        r => r.AccelerationXG != null && r.AccelerationXG >= HarshAccelerationDetector.HarshAccelerationThresholdG;

    /// <summary>
    /// Harsh readings that start a new event, per <see cref="HarshEventGrouping"/>: the reading
    /// is harsh, and the device's previous reading within the grouping gap wasn't harsh in the
    /// same way. Runs as one SQL query (NOT EXISTS over the previous reading), backed by the
    /// (DeviceId, Timestamp) index.
    /// </summary>
    private IQueryable<TelematicsRecord> EventStarts(
        IQueryable<TelematicsRecord> readings, Expression<Func<TelematicsRecord, bool>> isHarsh)
    {
        var maxGapSeconds = HarshEventGrouping.MaxGapWithinEvent.TotalSeconds;

        return readings
            .Where(isHarsh)
            .Where(r => !db.TelematicsRecords
                .Where(p => p.DeviceId == r.DeviceId
                    && p.Timestamp < r.Timestamp
                    && p.Timestamp >= r.Timestamp.AddSeconds(-maxGapSeconds))
                .OrderByDescending(p => p.Timestamp)
                .Take(1)
                .Any(isHarsh));
    }

    private Task<int> CountEventStartsAsync(string deviceId, int sinceHours, Expression<Func<TelematicsRecord, bool>> isHarsh)
    {
        sinceHours = Math.Clamp(sinceHours, 1, 24 * 30);
        var since = DateTimeOffset.UtcNow.AddHours(-sinceHours);

        var readings = db.TelematicsRecords.Where(r => r.DeviceId == deviceId && r.Timestamp >= since);
        return EventStarts(readings, isHarsh).CountAsync();
    }

    /// <summary>
    /// Fetches the most recent readings for one device, newest first.
    /// </summary>
    /// <param name="deviceId">Device to look up readings for.</param>
    /// <param name="limit">Requested row count; clamped to [1, 100] to bound query cost.</param>
    public async Task<List<TelematicsRecord>> GetRecentRecordsAsync(string deviceId, int limit)
    {
        limit = Math.Clamp(limit, 1, 100);

        return await db.TelematicsRecords
            .Where(r => r.DeviceId == deviceId)
            .OrderByDescending(r => r.Timestamp)
            .Take(limit)
            .ToListAsync();
    }

    /// <summary>
    /// Counts harsh-braking events (per <see cref="HarshBrakingDetector"/>) for one device
    /// within a trailing lookback window.
    /// </summary>
    /// <param name="deviceId">Device to count events for.</param>
    /// <param name="sinceHours">Lookback window in hours; clamped to [1, 720] (30 days).</param>
    public Task<int> GetHarshBrakingEventCountAsync(string deviceId, int sinceHours) =>
        CountEventStartsAsync(deviceId, sinceHours, IsHarshBraking);

    /// <summary>
    /// Counts harsh-cornering events (per <see cref="HarshCorneringDetector"/>) for one device
    /// within a trailing lookback window.
    /// </summary>
    /// <param name="deviceId">Device to count events for.</param>
    /// <param name="sinceHours">Lookback window in hours; clamped to [1, 720] (30 days).</param>
    public Task<int> GetHarshCorneringEventCountAsync(string deviceId, int sinceHours) =>
        CountEventStartsAsync(deviceId, sinceHours, IsHarshCornering);

    /// <summary>
    /// Counts harsh-acceleration events (per <see cref="HarshAccelerationDetector"/>) for one device
    /// within a trailing lookback window.
    /// </summary>
    /// <param name="deviceId">Device to count events for.</param>
    /// <param name="sinceHours">Lookback window in hours; clamped to [1, 720] (30 days).</param>
    public Task<int> GetHarshAccelerationEventCountAsync(string deviceId, int sinceHours) =>
        CountEventStartsAsync(deviceId, sinceHours, IsHarshAcceleration);

    /// <summary>
    /// Distinct device IDs that have ever sent a reading, most-recently-active first -- lets
    /// the dashboard show what's actually available to look up instead of someone having to
    /// already know or guess a valid device ID.
    /// </summary>
    public async Task<List<string>> GetKnownDeviceIdsAsync()
    {
        return await db.TelematicsRecords
            .GroupBy(r => r.DeviceId)
            .Select(g => new { DeviceId = g.Key, LastSeen = g.Max(r => r.Timestamp) })
            .OrderByDescending(g => g.LastSeen)
            .Select(g => g.DeviceId)
            .ToListAsync();
    }

    /// <summary>
    /// All-time harsh-event totals per device, computed fresh from Postgres. Mirrors the
    /// accumulation done at ingest time (each new braking, cornering or acceleration event
    /// adds 1, per <see cref="HarshEventGrouping"/>), so this can resync the Redis leaderboard -- the
    /// source of truth stays Postgres, Redis is just a queryable view over it.
    /// </summary>
    public async Task<Dictionary<string, int>> GetHarshEventCountsByDeviceAsync()
    {
        var braking = await CountEventStartsByDeviceAsync(IsHarshBraking);
        var cornering = await CountEventStartsByDeviceAsync(IsHarshCornering);
        var acceleration = await CountEventStartsByDeviceAsync(IsHarshAcceleration);

        var totals = new Dictionary<string, int>();
        foreach (var group in new[] { braking, cornering, acceleration })
        {
            foreach (var entry in group)
            {
                totals[entry.DeviceId] = totals.GetValueOrDefault(entry.DeviceId) + entry.Count;
            }
        }

        return totals;
    }

    private async Task<List<(string DeviceId, int Count)>> CountEventStartsByDeviceAsync(
        Expression<Func<TelematicsRecord, bool>> isHarsh)
    {
        var rows = await EventStarts(db.TelematicsRecords, isHarsh)
            .GroupBy(r => r.DeviceId)
            .Select(g => new { DeviceId = g.Key, Count = g.Count() })
            .ToListAsync();

        return rows.Select(r => (r.DeviceId, r.Count)).ToList();
    }
}
