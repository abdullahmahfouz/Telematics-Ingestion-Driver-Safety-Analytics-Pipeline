using Microsoft.EntityFrameworkCore;
using TelematicsPipeline.Api.Models;
using TelematicsPipeline.Api.Persistence;
using Xunit;

namespace TelematicsPipeline.Api.Tests.Persistence;

/// <summary>Checks the indexes the hot paths rely on exist in the EF model (and so in migrations).</summary>
public class TelematicsDbContextModelTests
{
    private static TelematicsDbContext CreateContext() =>
        new(new DbContextOptionsBuilder<TelematicsDbContext>().UseNpgsql(TestDatabase.ConnectionString).Options);

    [Fact]
    public void DeviceApiKeys_HaveAUniqueIndexOnKeyHash()
    {
        // ApiKeyAuthenticationHandler looks a key up by its hash on every ingest request.
        using var db = CreateContext();
        var entity = db.Model.FindEntityType(typeof(DeviceApiKey))!;

        var index = Assert.Single(entity.GetIndexes(), i => i.Properties.Select(p => p.Name).SequenceEqual([nameof(DeviceApiKey.KeyHash)]));
        Assert.True(index.IsUnique);
    }

    [Fact]
    public void TelematicsRecords_HaveADeviceIdTimestampIndex()
    {
        using var db = CreateContext();
        var entity = db.Model.FindEntityType(typeof(TelematicsRecord))!;

        Assert.Contains(entity.GetIndexes(), i => i.Properties.Select(p => p.Name)
            .SequenceEqual([nameof(TelematicsRecord.DeviceId), nameof(TelematicsRecord.Timestamp)]));
    }
}
