using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using TelematicsPipeline.Api.Auth;

namespace TelematicsPipeline.Api.Tests.Http;

/// <summary>
/// Boots the real API in-process (WebApplicationFactory) in the Development environment --
/// the same environment Docker Compose runs it in -- and talks to it over HTTP with real JSON.
/// Uses its own database (created and migrated by the app's own Development startup) and
/// Redis db 1, so it shares the collection with the other Postgres/Redis tests.
/// </summary>
[Collection("Shared Postgres/Redis")]
public class ApiHttpTests : IClassFixture<ApiHttpTests.ApiFactory>
{
    private const string SigningKey = "http-test-signing-key-http-test-signing-key";

    private readonly ApiFactory _factory;

    public ApiHttpTests(ApiFactory factory) => _factory = factory;

    public sealed class ApiFactory : WebApplicationFactory<Program>
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            var connectionString = new NpgsqlConnectionStringBuilder(TestDatabase.ConnectionString)
            {
                Database = "telematics_pipeline_http_test",
            }.ConnectionString;

            builder.UseEnvironment("Development");
            builder.UseSetting("ConnectionStrings:TelematicsDb", connectionString);
            builder.UseSetting("ConnectionStrings:Redis", "localhost:6379,defaultDatabase=1");
            builder.UseSetting("Jwt:SigningKey", SigningKey);

            // Adds ThrowingController (below), which lives in this test assembly.
            builder.ConfigureTestServices(services =>
                services.AddControllers().AddApplicationPart(typeof(ThrowingController).Assembly));
        }
    }

    private HttpClient CreateAuthenticatedClient()
    {
        var client = _factory.CreateClient();
        var jwt = new JwtTokenService(new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Jwt:SigningKey"] = SigningKey })
            .Build());
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", jwt.IssueToken("http-test").Token);
        return client;
    }

    [Fact]
    public async Task UnhandledException_Returns500ProblemDetails_WithoutTheStackTrace()
    {
        // Regression: in Development (how Docker Compose runs the API) a 500 used to return the
        // developer exception page -- full stack trace and exception message -- to any caller.
        var response = await _factory.CreateClient().GetAsync("/test/throw");
        var body = await response.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        Assert.DoesNotContain("must not reach the caller", body);
        Assert.DoesNotContain("InvalidOperationException", body);
        Assert.DoesNotContain(nameof(ThrowingController), body);
    }

    [Fact]
    public async Task Ingest_JsonWithIdAndLocalTimeOffset_IsAccepted()
    {
        // The two ingest bugs exactly as a device would trigger them: an "id" field in the body
        // and a timestamp in local time. Both used to return 500.
        var client = CreateAuthenticatedClient();
        var lastId = await PostReadingAsync(client, """{ "deviceId": "http-dev-1", "timestamp": "2026-12-17T14:00:00Z" }""");

        var withId = await client.PostAsync("/api/telematics/ingest", Json(
            $$"""{ "id": {{lastId + 1}}, "deviceId": "http-dev-1", "timestamp": "2026-12-17T09:00:01-05:00" }"""));
        var nextFromAnotherDevice = await client.PostAsync("/api/telematics/ingest", Json(
            """{ "deviceId": "http-dev-2", "timestamp": "2026-12-17T14:00:02Z" }"""));

        Assert.Equal(HttpStatusCode.Accepted, withId.StatusCode);
        Assert.Equal(HttpStatusCode.Accepted, nextFromAnotherDevice.StatusCode);
        var stored = await withId.Content.ReadFromJsonAsync<StoredReading>();
        Assert.Equal(DateTimeOffset.Parse("2026-12-17T14:00:01Z"), stored!.Timestamp);
    }

    private static async Task<long> PostReadingAsync(HttpClient client, string json)
    {
        var response = await client.PostAsync("/api/telematics/ingest", Json(json));
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<StoredReading>())!.Id;
    }

    private static StringContent Json(string json) => new(json, System.Text.Encoding.UTF8, "application/json");

    private sealed record StoredReading(long Id, DateTimeOffset Timestamp);
}

/// <summary>
/// Test-only endpoint that throws, to see what a caller gets back from a 500. Top-level (not
/// nested) because MVC only discovers public top-level controller classes.
/// </summary>
[ApiController]
[Route("test/throw")]
public sealed class ThrowingController : ControllerBase
{
    [HttpGet]
    public IActionResult Get() =>
        throw new InvalidOperationException("internal detail that must not reach the caller");
}
