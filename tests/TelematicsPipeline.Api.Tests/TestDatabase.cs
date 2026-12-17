namespace TelematicsPipeline.Api.Tests;

/// <summary>
/// Where the integration tests find Postgres. Defaults to the Docker Compose Postgres user on
/// localhost, so `docker compose up -d postgres redis` followed by `dotnet test` works on any
/// machine or CI runner. No password is written here: Npgsql reads it from the standard
/// PGPASSWORD environment variable. Set TELEMATICS_TEST_DB to point the tests at a different
/// server or role, e.g. a local Homebrew Postgres:
///   export TELEMATICS_TEST_DB="Host=127.0.0.1;Port=5432;Database=telematics_pipeline_test;Username=yourname"
/// </summary>
public static class TestDatabase
{
    public static string ConnectionString { get; } =
        Environment.GetEnvironmentVariable("TELEMATICS_TEST_DB") is { Length: > 0 } fromEnvironment
            ? fromEnvironment
            : "Host=127.0.0.1;Port=5432;Database=telematics_pipeline_test;Username=postgres";
}
