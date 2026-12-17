using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using Aegis.Api.Hosting;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using System.Data.Common;
using Aegis.Infrastructure.Persistence;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;

namespace Aegis.IntegrationTests;

/// <summary>A clock the tests control: fixed "today", can be moved forward to trigger the daily jobs.</summary>
public sealed class TestClock(DateTimeOffset start) : TimeProvider
{
    public DateTimeOffset Now { get; private set; } = start;

    public override DateTimeOffset GetUtcNow() => Now;

    public void Advance(TimeSpan by) => Now += by;
}

/// <summary>
/// The real API (all layers, real EF Core, real SQL) on an in-memory SQLite database seeded with the demo company.
/// Every test gets a fresh database. Clients sign in with the demo header.
/// </summary>
public sealed class AegisFactory : WebApplicationFactory<Program>
{
    public static readonly DateTimeOffset Start = new(2026, 11, 23, 9, 0, 0, TimeSpan.Zero);

    private readonly string? _file;
    private readonly string _connectionString;
    // an in-memory database lives as long as one connection to it is open
    private readonly SqliteConnection _keepAlive;

    public TestClock Clock { get; } = new(Start);

    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { Converters = { new JsonStringEnumConverter() } };

    /// <param name="onDisk">
    /// False (default): shared-cache in-memory database, fastest for functional tests.
    /// True: a temporary file in WAL mode, for load tests. Shared-cache SQLite locks whole tables, and Microsoft.Data.Sqlite
    /// retries a locked statement after sleeping 150 ms, so with concurrent writers the latencies measure that sleep
    /// rather than the API. WAL lets readers run alongside the single writer, as on a real database.
    /// </param>
    public AegisFactory(bool onDisk = false)
    {
        _file = onDisk ? Path.Combine(Path.GetTempPath(), $"aegis-{Guid.NewGuid():N}.db") : null;
        _connectionString = _file is null ? $"Data Source=aegis-{Guid.NewGuid():N};Mode=Memory;Cache=Shared" : $"Data Source={_file}";
        _keepAlive = new SqliteConnection(_connectionString);
        _keepAlive.Open();
        if (_file is null) return;
        using var wal = _keepAlive.CreateCommand();
        wal.CommandText = "PRAGMA journal_mode=WAL;";
        wal.ExecuteNonQuery();
    }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Testing");
        builder.UseSetting("Database:Provider", "Sqlite");
        builder.UseSetting("ConnectionStrings:Aegis", _connectionString);
        builder.UseSetting("Jobs:Enabled", "false");
        builder.UseSetting("Assistant:Provider", "builtin");
        builder.ConfigureTestServices(s =>
        {
            s.AddSingleton<TimeProvider>(Clock);
            if (_file is not null) s.ConfigureDbContext<AegisDbContext>(o => o.AddInterceptors(new BusyTimeout()));
        });
    }

    /// <summary>A client signed in as the given employee number (null = anonymous).</summary>
    public HttpClient As(string? employeeNumber)
    {
        var c = CreateClient();
        if (employeeNumber is not null) c.DefaultRequestHeaders.Add(DemoAuthenticationHandler.Header, employeeNumber);
        return c;
    }

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);
        if (!disposing) return;
        _keepAlive.Dispose();
        if (_file is null) return;
        SqliteConnection.ClearAllPools(); // pooled connections keep the file open
        foreach (var f in new[] { _file, _file + "-wal", _file + "-shm" })
            try { File.Delete(f); } catch (IOException) { /* best effort: it is a temp file */ }
    }

    /// <summary>
    /// Lets SQLite itself wait for the write lock (short, growing sleeps) instead of Microsoft.Data.Sqlite's fixed
    /// 150 ms retry. busy_timeout is per connection, so it is set every time a pooled connection is opened.
    /// </summary>
    private sealed class BusyTimeout : DbConnectionInterceptor
    {
        public override void ConnectionOpened(DbConnection connection, ConnectionEndEventData eventData) => Set(connection);

        public override Task ConnectionOpenedAsync(DbConnection connection, ConnectionEndEventData eventData, CancellationToken ct = default)
        {
            Set(connection);
            return Task.CompletedTask;
        }

        private static void Set(DbConnection connection)
        {
            using var c = connection.CreateCommand();
            c.CommandText = "PRAGMA busy_timeout=30000;";
            c.ExecuteNonQuery();
        }
    }
}

public static class HttpExtensions
{
    public static async Task<T> Read<T>(this HttpResponseMessage r)
    {
        if (!r.IsSuccessStatusCode) Assert.Fail($"{(int)r.StatusCode} {r.ReasonPhrase}: {await r.Content.ReadAsStringAsync()}");
        return (await r.Content.ReadFromJsonAsync<T>(AegisFactory.Json))!;
    }

    public static async Task<T> GetJson<T>(this HttpClient c, string url) => await (await c.GetAsync(url)).Read<T>();

    public static async Task<T> PostJson<T>(this HttpClient c, string url, object body) => await (await c.PostAsJsonAsync(url, body, AegisFactory.Json)).Read<T>();

    /// <summary>Asserts a problem response and returns it.</summary>
    public static async Task<JsonElement> Problem(this HttpResponseMessage r, int status)
    {
        var text = await r.Content.ReadAsStringAsync();
        Assert.AreEqual(status, (int)r.StatusCode, text);
        Assert.AreEqual("application/problem+json", r.Content.Headers.ContentType?.MediaType, text);
        return JsonDocument.Parse(text).RootElement;
    }
}
