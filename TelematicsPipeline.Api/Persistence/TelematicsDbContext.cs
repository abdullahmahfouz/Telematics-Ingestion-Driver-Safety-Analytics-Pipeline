using Microsoft.EntityFrameworkCore;
using TelematicsPipeline.Api.Models;

namespace TelematicsPipeline.Api.Persistence;

public sealed class TelematicsDbContext(DbContextOptions<TelematicsDbContext> options) : DbContext(options)
{
    public const string ReadingIdentityIndex = "IX_TelematicsRecords_DeviceId_Timestamp";

    public DbSet<TelematicsRecord> TelematicsRecords => Set<TelematicsRecord>();
    public DbSet<User> Users => Set<User>();
    public DbSet<DeviceApiKey> DeviceApiKeys => Set<DeviceApiKey>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<User>()
            .HasIndex(u => u.Username)
            .IsUnique();

        modelBuilder.Entity<DeviceApiKey>()
            .HasIndex(d => d.DeviceId)
            .IsUnique();

        // Every ingest request authenticates by looking up the hash of its X-Api-Key, so this is
        // the column that needs the index -- without it each request scans the whole table.
        modelBuilder.Entity<DeviceApiKey>()
            .HasIndex(d => d.KeyHash)
            .IsUnique();

        // Every device-scoped read (recent readings, event counts, the previous-reading check
        // that groups a manoeuvre into one event) filters by DeviceId and orders by Timestamp.
        // Unique because a device takes one reading at one instant: it is what makes a retried
        // ingest request safe, even when both copies arrive at the same time.
        modelBuilder.Entity<TelematicsRecord>()
            .HasIndex(r => new { r.DeviceId, r.Timestamp })
            .IsUnique()
            .HasDatabaseName(ReadingIdentityIndex);
    }
}
