using System.Security.Claims;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using StackExchange.Redis;
using TelematicsPipeline.Api.Auth;
using TelematicsPipeline.Api.Caching;
using TelematicsPipeline.Api.Controllers;
using TelematicsPipeline.Api.Models;
using TelematicsPipeline.Api.Persistence;
using TelematicsPipeline.Api.Services;
using Xunit;

namespace TelematicsPipeline.Api.Tests.Controllers;

/// <summary>
/// Exercises TelematicsController.Ingest directly against a real Postgres test database and
/// real Redis (db 1) -- the same infrastructure the other integration tests use. The focus is
/// the controller's own device-scoping check: a device API key may only post under its own
/// DeviceId. This does not re-test the [Authorize] attribute itself -- that pipeline-level
/// enforcement (401 for a missing/invalid credential) is ASP.NET Core's own tested behavior,
/// not application logic written here.
/// </summary>
[Collection("Shared Postgres/Redis")]
public class TelematicsControllerTests : IAsyncLifetime
{
    private static readonly string TestConnectionString = TestDatabase.ConnectionString;
    private const string TestRedisConnectionString = "localhost:6379,defaultDatabase=1,abortConnect=false";

    private TelematicsDbContext _db = null!;
    private IConnectionMultiplexer _redis = null!;
    private SafetyLeaderboard _leaderboard = null!;
    private TelematicsController _controller = null!;

    public async Task InitializeAsync()
    {
        var options = new DbContextOptionsBuilder<TelematicsDbContext>()
            .UseNpgsql(TestConnectionString)
            .Options;

        _db = new TelematicsDbContext(options);
        await _db.Database.EnsureCreatedAsync();
        await _db.Database.ExecuteSqlRawAsync("DELETE FROM \"TelematicsRecords\"");

        _redis = await ConnectionMultiplexer.ConnectAsync(TestRedisConnectionString);
        _leaderboard = new SafetyLeaderboard(_redis, NullLogger<SafetyLeaderboard>.Instance);
        await _leaderboard.ResetAsync();

        _controller = new TelematicsController(
            NullLogger<TelematicsController>.Instance,
            _db,
            new TelematicsQueryService(_db),
            _leaderboard);
    }

    public async Task DisposeAsync()
    {
        await _leaderboard.ResetAsync();
        await _redis.DisposeAsync();
        await _db.DisposeAsync();
    }

    private static TelematicsRecord MakeRecord(string deviceId, double? accelerationXG = null) => new()
    {
        DeviceId = deviceId,
        Timestamp = DateTimeOffset.UtcNow,
        AccelerationXG = accelerationXG,
    };

    /// <summary>Simulates what ApiKeyAuthenticationHandler produces for a device API key.</summary>
    private void AuthenticateAsDevice(string deviceId)
    {
        var identity = new ClaimsIdentity(
            [new Claim(ApiKeyAuthenticationDefaults.DeviceIdClaimType, deviceId)],
            ApiKeyAuthenticationDefaults.Scheme);
        _controller.ControllerContext = new ControllerContext
        {
            HttpContext = new DefaultHttpContext { User = new ClaimsPrincipal(identity) },
        };
    }

    /// <summary>A JWT-authenticated dashboard user carries no device_id claim at all.</summary>
    private void AuthenticateAsDashboardUser()
    {
        _controller.ControllerContext = new ControllerContext
        {
            HttpContext = new DefaultHttpContext { User = new ClaimsPrincipal(new ClaimsIdentity()) },
        };
    }

    [Fact]
    public async Task Ingest_DeviceApiKey_AcceptsWhenDeviceIdMatchesTheKey()
    {
        AuthenticateAsDevice("device-a");

        var result = await _controller.Ingest(MakeRecord("device-a"));

        Assert.IsType<AcceptedResult>(result);
        Assert.Single(await _db.TelematicsRecords.Where(r => r.DeviceId == "device-a").ToListAsync());
    }

    [Fact]
    public async Task Ingest_DeviceApiKey_ForbidsWhenDeviceIdDoesNotMatchTheKey()
    {
        // This is the one authorization rule stopping a device from posting data under a
        // different device's identity -- the highest-value thing in this controller to cover.
        AuthenticateAsDevice("device-a");

        var result = await _controller.Ingest(MakeRecord("device-b"));

        Assert.IsType<ForbidResult>(result);
        Assert.Empty(await _db.TelematicsRecords.Where(r => r.DeviceId == "device-b").ToListAsync());
    }

    [Fact]
    public async Task Ingest_DashboardJwt_AcceptsAnyDeviceId()
    {
        // A logged-in human has no device_id claim to restrict against -- mirrors the UI's own
        // "send test reading" style usage, posting on behalf of whichever device is selected.
        AuthenticateAsDashboardUser();

        var result = await _controller.Ingest(MakeRecord("any-device"));

        Assert.IsType<AcceptedResult>(result);
    }

    [Fact]
    public async Task Ingest_HarshBraking_RecordsOnTheLiveLeaderboard()
    {
        AuthenticateAsDashboardUser();

        await _controller.Ingest(MakeRecord("device-c", accelerationXG: -0.62));

        var entries = await _leaderboard.GetTopAsync(10);
        Assert.Contains(entries, e => e.DeviceId == "device-c" && e.HarshEventCount == 1);
    }

    [Fact]
    public async Task Ingest_NormalReading_DoesNotAppearOnTheLeaderboard()
    {
        AuthenticateAsDashboardUser();

        await _controller.Ingest(MakeRecord("device-d", accelerationXG: 0.05));

        var entries = await _leaderboard.GetTopAsync(10);
        Assert.DoesNotContain(entries, e => e.DeviceId == "device-d");
    }

    [Fact]
    public async Task Ingest_ClientSuppliedId_IsIgnored_SoLaterInsertsStillSucceed()
    {
        // Regression: the body's "id" used to be inserted as the primary key. Posting the id the
        // identity sequence will hand out next made the very next normal insert, from any device,
        // fail with a duplicate key.
        AuthenticateAsDashboardUser();
        await _controller.Ingest(MakeRecord("device-e"));
        var lastId = await _db.TelematicsRecords.MaxAsync(r => r.Id);

        var poisoned = await _controller.Ingest(MakeRecord("device-e") with { Id = lastId + 1 });
        var next = await _controller.Ingest(MakeRecord("device-f"));

        Assert.IsType<AcceptedResult>(poisoned);
        Assert.IsType<AcceptedResult>(next);
        Assert.Equal(3, await _db.TelematicsRecords.CountAsync());
    }

    [Fact]
    public async Task Ingest_NonUtcTimestamp_IsStoredAsTheSameInstantInUtc()
    {
        // Regression: Npgsql refuses to write a DateTimeOffset with a non-zero offset to a
        // timestamptz column, so a device reporting local time used to get a 500.
        AuthenticateAsDashboardUser();
        var torontoMorning = new DateTimeOffset(2026, 12, 17, 9, 0, 0, TimeSpan.FromHours(-5));

        var result = await _controller.Ingest(MakeRecord("device-g") with { Timestamp = torontoMorning });

        Assert.IsType<AcceptedResult>(result);
        var stored = await _db.TelematicsRecords.AsNoTracking().SingleAsync(r => r.DeviceId == "device-g");
        Assert.Equal(torontoMorning, stored.Timestamp); // same instant
        Assert.Equal(TimeSpan.Zero, stored.Timestamp.Offset);
    }

    [Fact]
    public async Task Ingest_OneHardBrakeAcrossConsecutiveReadings_CountsAsOneEvent()
    {
        // Regression: every reading over the threshold used to add 1, so a 3-second brake
        // sampled at 1 Hz scored as 3 harsh events.
        AuthenticateAsDashboardUser();
        var start = DateTimeOffset.UtcNow.AddMinutes(-1);

        for (var second = 0; second < 3; second++)
        {
            await _controller.Ingest(MakeRecord("device-h", accelerationXG: -0.62) with { Timestamp = start.AddSeconds(second) });
        }

        var entries = await _leaderboard.GetTopAsync(10);
        Assert.Contains(entries, e => e.DeviceId == "device-h" && e.HarshEventCount == 1);
    }

    [Fact]
    public async Task Ingest_HardBrakesSeparatedByNormalDriving_CountSeparately()
    {
        AuthenticateAsDashboardUser();
        var start = DateTimeOffset.UtcNow.AddMinutes(-1);

        await _controller.Ingest(MakeRecord("device-i", accelerationXG: -0.62) with { Timestamp = start });
        await _controller.Ingest(MakeRecord("device-i", accelerationXG: 0.02) with { Timestamp = start.AddSeconds(1) });
        await _controller.Ingest(MakeRecord("device-i", accelerationXG: -0.62) with { Timestamp = start.AddSeconds(2) });

        var entries = await _leaderboard.GetTopAsync(10);
        Assert.Contains(entries, e => e.DeviceId == "device-i" && e.HarshEventCount == 2);
    }

    [Fact]
    public async Task Ingest_RetriedReading_ReturnsTheStoredCopyAndCountsOnce()
    {
        AuthenticateAsDashboardUser();
        // 7 fractional digits: one more than Postgres stores.
        var reading = MakeRecord("device-r", accelerationXG: -0.62) with
        {
            Timestamp = DateTimeOffset.Parse("2026-12-01T12:00:00.1234567Z"),
        };

        var first = Assert.IsType<AcceptedResult>(await _controller.Ingest(reading));
        var second = Assert.IsType<AcceptedResult>(await _controller.Ingest(reading));

        Assert.Equal(first.Value, second.Value);
        Assert.Equal(1, await _db.TelematicsRecords.CountAsync(r => r.DeviceId == "device-r"));
        var entry = Assert.Single(await _leaderboard.GetTopAsync(10), e => e.DeviceId == "device-r");
        Assert.Equal(1, entry.HarshEventCount);

        // The rejected insert must not poison the next one on the same DbContext.
        Assert.IsType<AcceptedResult>(await _controller.Ingest(reading with { Timestamp = reading.Timestamp.AddSeconds(1) }));
    }

    [Fact]
    public async Task Ingest_DifferentReadingForTheSameInstant_IsAConflictAndKeepsTheFirst()
    {
        AuthenticateAsDashboardUser();
        var reading = MakeRecord("device-s", accelerationXG: 0.01);
        await _controller.Ingest(reading);

        var result = Assert.IsType<ObjectResult>(await _controller.Ingest(reading with { AccelerationXG = -0.62 }));

        Assert.Equal(StatusCodes.Status409Conflict, result.StatusCode);
        var stored = await _db.TelematicsRecords.AsNoTracking().SingleAsync(r => r.DeviceId == "device-s");
        Assert.Equal(0.01, stored.AccelerationXG);
        Assert.DoesNotContain(await _leaderboard.GetTopAsync(10), e => e.DeviceId == "device-s");
    }

    [Fact]
    public async Task Ingest_SameReadingSentAtTheSameTime_IsStoredOnce()
    {
        var reading = MakeRecord("device-t", accelerationXG: -0.62);

        // One DbContext per request, as in the real app.
        var results = await Task.WhenAll(Enumerable.Range(0, 8).Select(async _ =>
        {
            await using var db = new TelematicsDbContext(
                new DbContextOptionsBuilder<TelematicsDbContext>().UseNpgsql(TestConnectionString).Options);
            var controller = new TelematicsController(
                NullLogger<TelematicsController>.Instance, db, new TelematicsQueryService(db), _leaderboard)
            {
                ControllerContext = new ControllerContext
                {
                    HttpContext = new DefaultHttpContext { User = new ClaimsPrincipal(new ClaimsIdentity()) },
                },
            };
            return await controller.Ingest(reading);
        }));

        Assert.All(results, r => Assert.IsType<AcceptedResult>(r));
        Assert.Equal(1, await _db.TelematicsRecords.CountAsync(r => r.DeviceId == "device-t"));
        var entry = Assert.Single(await _leaderboard.GetTopAsync(10), e => e.DeviceId == "device-t");
        Assert.Equal(1, entry.HarshEventCount);
    }
}
