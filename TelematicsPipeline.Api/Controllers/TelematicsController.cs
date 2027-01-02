using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using TelematicsPipeline.Api.Auth;
using TelematicsPipeline.Api.Caching;
using TelematicsPipeline.Api.Models;
using TelematicsPipeline.Api.Persistence;
using TelematicsPipeline.Api.SafetyEngine;
using TelematicsPipeline.Api.Services;

namespace TelematicsPipeline.Api.Controllers;

[ApiController]
[Route("api/[controller]")]
public sealed class TelematicsController(
    ILogger<TelematicsController> logger,
    TelematicsDbContext db,
    TelematicsQueryService queryService,
    SafetyLeaderboard leaderboard) : ControllerBase
{
    /// <summary>
    /// Accepts a single telemetry reading from a device, persists it, and evaluates safety rules.
    /// [ApiController] runs DataAnnotations validation on TelematicsRecord automatically
    /// and returns 400 with a ValidationProblemDetails body before this method runs.
    ///
    /// Safe to retry: a reading is identified by its device and timestamp, so sending the same
    /// one again returns the stored copy and counts nothing twice. A different reading for an
    /// instant that is already stored is a 409.
    /// </summary>
    [HttpPost("ingest")]
    [Authorize(AuthenticationSchemes = $"{ApiKeyAuthenticationDefaults.Scheme},{JwtBearerDefaults.AuthenticationScheme}")]
    [ProducesResponseType(StatusCodes.Status202Accepted)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> Ingest([FromBody] TelematicsRecord record)
    {
        // A device authenticates with an API key scoped to one DeviceId and can only post
        // under that id. A logged-in dashboard user (JWT, no device_id claim) is a trusted
        // human -- e.g. the UI's "send test reading" buttons -- and may post under any id.
        var authorizedDeviceId = User.FindFirst(ApiKeyAuthenticationDefaults.DeviceIdClaimType)?.Value;
        if (authorizedDeviceId is not null && !string.Equals(authorizedDeviceId, record.DeviceId, StringComparison.Ordinal))
        {
            return Forbid(ApiKeyAuthenticationDefaults.Scheme);
        }

        // Two things the device doesn't get to decide:
        //  - Id is the database's primary key. Inserting a client-sent "id" bypasses the identity
        //    sequence, so a later normal insert from any device collides with it (duplicate key, 500).
        //  - Timestamp offset. Npgsql only writes offset-0 DateTimeOffsets to timestamptz, so a
        //    device reporting local time ("-05:00") used to 500. Same instant, stored as UTC.
        // Postgres keeps microseconds and .NET keeps 100 ns ticks, so drop the extra digit here;
        // otherwise a retried reading would never equal its stored copy.
        var capturedAt = record.Timestamp.ToUniversalTime();
        capturedAt = capturedAt.AddTicks(-(capturedAt.Ticks % TimeSpan.TicksPerMicrosecond));
        var reading = record with { Id = 0, Timestamp = capturedAt };

        var isHarshBraking = HarshBrakingDetector.IsHarshBraking(reading);
        var isHarshCornering = HarshCorneringDetector.IsHarshCornering(reading);
        var isHarshAcceleration = HarshAccelerationDetector.IsHarshAcceleration(reading);

        // A single hard brake spans several 1 Hz readings. Look up this device's previous reading
        // (only when this one is harsh at all) so a continuing manoeuvre isn't counted again.
        TelematicsRecord? previous = null;
        if (isHarshBraking || isHarshCornering || isHarshAcceleration)
        {
            previous = await db.TelematicsRecords.AsNoTracking()
                .Where(p => p.DeviceId == reading.DeviceId && p.Timestamp < reading.Timestamp)
                .OrderByDescending(p => p.Timestamp)
                .FirstOrDefaultAsync();
        }

        var deviceIdForLog = SanitizeForLog(reading.DeviceId);

        db.TelematicsRecords.Add(reading);
        try
        {
            await db.SaveChangesAsync();
        }
        catch (DbUpdateException ex) when (ex.InnerException is PostgresException
        {
            SqlState: PostgresErrorCodes.UniqueViolation,
            ConstraintName: TelematicsDbContext.ReadingIdentityIndex,
        })
        {
            // Let the unique index decide rather than looking first: two copies of a request can
            // arrive together, and both would find nothing stored yet.
            db.Entry(reading).State = EntityState.Detached;
            var stored = await db.TelematicsRecords.AsNoTracking()
                .SingleAsync(r => r.DeviceId == reading.DeviceId && r.Timestamp == reading.Timestamp);

            if (stored with { Id = 0 } == reading with { Id = 0 })
            {
                logger.LogInformation(
                    "Repeated reading from {DeviceId} @ {Timestamp:O} ignored (row id {Id})",
                    deviceIdForLog, stored.Timestamp, stored.Id);
                return Accepted(stored);
            }

            return Problem(
                statusCode: StatusCodes.Status409Conflict,
                title: "A different reading is already stored for this device and timestamp.");
        }

        logger.LogInformation(
            "Ingested {DeviceId} @ {Timestamp:O}: {SpeedKmh} km/h, idling={IsIdling} (row id {Id})",
            deviceIdForLog, reading.Timestamp, reading.SpeedKmh, reading.IsIdling, reading.Id);

        var harshEvents = 0;

        if (isHarshBraking && HarshEventGrouping.StartsNewEvent(HarshBrakingDetector.IsHarshBraking, reading, previous))
        {
            harshEvents++;
            logger.LogWarning(
                "Harsh braking detected for {DeviceId} @ {Timestamp:O}: {AccelerationXG}g",
                deviceIdForLog, reading.Timestamp, reading.AccelerationXG);
        }

        if (isHarshCornering && HarshEventGrouping.StartsNewEvent(HarshCorneringDetector.IsHarshCornering, reading, previous))
        {
            harshEvents++;
            logger.LogWarning(
                "Harsh cornering detected for {DeviceId} @ {Timestamp:O}: {AccelerationYG}g",
                deviceIdForLog, reading.Timestamp, reading.AccelerationYG);
        }

        if (isHarshAcceleration && HarshEventGrouping.StartsNewEvent(HarshAccelerationDetector.IsHarshAcceleration, reading, previous))
        {
            harshEvents++;
            logger.LogWarning(
                "Harsh acceleration detected for {DeviceId} @ {Timestamp:O}: {AccelerationXG}g",
                deviceIdForLog, reading.Timestamp, reading.AccelerationXG);
        }

        // Deliberately after SaveChangesAsync: the row is already durable in Postgres, so a
        // Redis failure here costs a leaderboard increment, not the reading itself.
        await leaderboard.RecordHarshEventsAsync(reading.DeviceId, harshEvents);

        return Accepted(reading);
    }

    private static string SanitizeForLog(string value) =>
        value.Replace("\r", string.Empty, StringComparison.Ordinal)
            .Replace("\n", string.Empty, StringComparison.Ordinal);

    /// <summary>
    /// Distinct device IDs that have ever sent a reading, most-recently-active first -- lets
    /// a caller discover what's actually available to look up.
    /// </summary>
    [HttpGet("devices")]
    [Authorize]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public async Task<IActionResult> GetDevices()
    {
        var deviceIds = await queryService.GetKnownDeviceIdsAsync();
        return Ok(deviceIds);
    }

    /// <summary>Most recent readings for one device, newest first.</summary>
    [HttpGet("{deviceId}/recent")]
    [Authorize]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public async Task<IActionResult> GetRecent(string deviceId, [FromQuery] int limit = 10)
    {
        var records = await queryService.GetRecentRecordsAsync(deviceId, limit);
        return Ok(records);
    }

    /// <summary>Count of harsh-braking events for one device within a lookback window.</summary>
    [HttpGet("{deviceId}/harsh-braking-count")]
    [Authorize]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public async Task<IActionResult> GetHarshBrakingCount(string deviceId, [FromQuery] int sinceHours = 24)
    {
        var count = await queryService.GetHarshBrakingEventCountAsync(deviceId, sinceHours);
        return Ok(new { deviceId, sinceHours, harshBrakingEventCount = count });
    }

    /// <summary>Count of harsh-cornering events for one device within a lookback window.</summary>
    [HttpGet("{deviceId}/harsh-cornering-count")]
    [Authorize]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public async Task<IActionResult> GetHarshCorneringCount(string deviceId, [FromQuery] int sinceHours = 24)
    {
        var count = await queryService.GetHarshCorneringEventCountAsync(deviceId, sinceHours);
        return Ok(new { deviceId, sinceHours, harshCorneringEventCount = count });
    }

    /// <summary>Count of harsh-acceleration events for one device within a lookback window.</summary>
    [HttpGet("{deviceId}/harsh-acceleration-count")]
    [Authorize]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public async Task<IActionResult> GetHarshAccelerationCount(string deviceId, [FromQuery] int sinceHours = 24)
    {
        var count = await queryService.GetHarshAccelerationEventCountAsync(deviceId, sinceHours);
        return Ok(new { deviceId, sinceHours, harshAccelerationEventCount = count });
    }

    /// <summary>
    /// Live ranking of devices by harsh-event count, served from Redis.
    /// Returns an empty list (not an error) when Redis is unavailable.
    /// </summary>
    [HttpGet("leaderboard")]
    [Authorize]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public async Task<IActionResult> GetLeaderboard([FromQuery] int limit = 10)
    {
        var entries = await leaderboard.GetTopAsync(limit);
        return Ok(new { available = leaderboard.IsAvailable, entries });
    }
}
