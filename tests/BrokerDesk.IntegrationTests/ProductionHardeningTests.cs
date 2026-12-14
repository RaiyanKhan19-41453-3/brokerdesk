using System.Net;
using BrokerDesk.Application;
using BrokerDesk.Infrastructure;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace BrokerDesk.IntegrationTests;

/// <summary>
/// Round-20 production-hardening proofs: shipped-config secrets hygiene, production startup
/// fail-fast, secure cookies, forwarded-headers behind a TLS proxy, security headers, and the
/// storage health check. Uses a parametrized factory so environment/config scenarios that the
/// shared Testing factory cannot express (Production env, secure-cookie requirement, forwarded
/// headers) are exercised through the real pipeline.
/// </summary>
public class ProductionHardeningTests
{
    private sealed class ProdFactory : WebApplicationFactory<Program>, IDisposable
    {
        private readonly SqliteConnection _connection = new($"Data Source=file:brokerdesk-prod-{Guid.NewGuid():N}?mode=memory&cache=shared");
        private readonly string _environment;
        private readonly Dictionary<string, string?> _extra;
        public string DocsPath { get; } = Path.Combine(Path.GetTempPath(), "brokerdesk-prod-" + Guid.NewGuid().ToString("N"));

        public ProdFactory(string environment = "Testing", Dictionary<string, string?>? extra = null)
        {
            _connection.Open();
            _environment = environment;
            _extra = extra ?? new Dictionary<string, string?>();
            Directory.CreateDirectory(DocsPath);
        }

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseEnvironment(_environment);
            var cfg = new Dictionary<string, string?>
            {
                ["ConnectionStrings:DefaultConnection"] = "Data Source=unused.db",
                ["Seed:DemoData"] = "false",
                ["BackgroundJobs:Enabled"] = "false",
                ["DocumentStorage:RootPath"] = DocsPath,
                ["RateLimiting:AuthPermitLimit"] = "100000",
                ["Smtp:Host"] = "localhost",
                ["Smtp:Port"] = "1025"
            };
            builder.ConfigureAppConfiguration((_, c) => c.AddInMemoryCollection(cfg));
            // UseSetting has the highest config precedence (beats container env vars such as
            // Seed__DemoData / ConnectionStrings__DefaultConnection from the dev compose file).
            foreach (var (k, v) in _extra) builder.UseSetting(k, v ?? string.Empty);
            builder.ConfigureServices(services =>
            {
                var dbDescriptors = services.Where(d =>
                    d.ServiceType == typeof(DbContextOptions<AppDbContext>) ||
                    d.ServiceType == typeof(AppDbContext) ||
                    (d.ServiceType.FullName?.Contains("IDbContextOptionsConfiguration") ?? false) ||
                    (d.ImplementationType?.FullName?.Contains("Npgsql") ?? false) ||
                    (d.ServiceType.FullName?.Contains("Npgsql") ?? false)).ToList();
                foreach (var d in dbDescriptors) services.Remove(d);
                services.AddDbContext<AppDbContext>(options => options.UseSqlite(_connection));
                services.AddScoped<IApplicationDbContext>(sp => sp.GetRequiredService<AppDbContext>());
                services.AddSingleton<IEmailSender>(new FakeEmailSender());
            });
        }

        public new void Dispose()
        {
            base.Dispose();
            _connection.Dispose();
            try { if (File.Exists(DocsPath)) File.Delete(DocsPath); else Directory.Delete(DocsPath, true); } catch { /* best effort */ }
            GC.SuppressFinalize(this);
        }
    }

    private static async Task<HttpResponseMessage> LoginRawAsync(ProdFactory factory, Action<HttpRequestMessage>? decorate = null, string baseScheme = "https")
    {
        // Each test uses its own factory (fresh SQLite database), so seeding runs exactly once here.
        TestSeed.SeedAsync(factory.Services).GetAwaiter().GetResult();
        var client = factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false, HandleCookies = true });
        client.BaseAddress = new Uri($"{baseScheme}://localhost");
        var token = await HttpTestHelpers.AntiforgeryTokenAsync(client, "/Account/Login");
        var request = new HttpRequestMessage(HttpMethod.Post, "/Account/Login")
        {
            Content = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["Email"] = "platform-admin@test.local",
                ["Password"] = "Test123!",
                ["RememberMe"] = "false",
                ["__RequestVerificationToken"] = token
            })
        };
        decorate?.Invoke(request);
        return await client.SendAsync(request);
    }

    private static void AssertAuthCookieSecure(HttpResponseMessage response)
    {
        var cookies = response.Headers.TryGetValues("Set-Cookie", out var values)
            ? values.SelectMany(v => v.Split(',', StringSplitOptions.RemoveEmptyEntries)).ToList()
            : [];
        var auth = cookies.FirstOrDefault(c => c.Contains(".AspNetCore.Identity.Application", StringComparison.OrdinalIgnoreCase));
        Assert.True(auth is not null, $"Auth cookie not set. Set-Cookie: {string.Join(" | ", cookies)}");
        Assert.Contains("secure", auth!, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task SecurityHeaders_LoginPageCarriesCspAndFrameProtections()
    {
        using var factory = new ProdFactory();
        var client = factory.CreateClient();
        var response = await client.GetAsync("/Account/Login");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.True(response.Headers.TryGetValues("Content-Security-Policy", out var csp));
        var policy = string.Join(" ", csp);
        Assert.Contains("default-src 'self'", policy);
        Assert.Contains("script-src 'self'", policy);
        Assert.Contains("object-src 'none'", policy);
        Assert.Contains("frame-ancestors 'none'", policy);
        Assert.Equal("nosniff", Assert.Single(response.Headers.GetValues("X-Content-Type-Options")));
        Assert.Equal("DENY", Assert.Single(response.Headers.GetValues("X-Frame-Options")));
    }

    [Fact]
    public async Task SecureCookies_WhenRequired_AuthCookieIsSecure()
    {
        using var factory = new ProdFactory(extra: new() { ["Cookies:RequireSecure"] = "true" });
        var response = await LoginRawAsync(factory);
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        AssertAuthCookieSecure(response);
    }

    [Fact]
    public async Task ForwardedHeaders_TrustedProxyHttps_YieldsSecureAuthCookie()
    {
        using var factory = new ProdFactory(extra: new()
        {
            ["ForwardedHeaders:Enabled"] = "true",
            ["ForwardedHeaders:KnownProxies:0"] = "127.0.0.1"
        });
        var response = await LoginRawAsync(factory, req =>
        {
            req.Headers.TryAddWithoutValidation("X-Forwarded-Proto", "https");
            req.Headers.TryAddWithoutValidation("X-Forwarded-Host", "brokerdesk.example.com");
            req.Headers.TryAddWithoutValidation("X-Forwarded-For", "127.0.0.1");
        });
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        AssertAuthCookieSecure(response); // SameAsRequest sees the forwarded https scheme
    }

    [Fact]
    public async Task ProductionEnv_LoginFormRendersOverPlainHttp()
    {
        // Regression (round-20 CI): antiforgery SecurePolicy=Always throws on non-SSL requests.
        // In Production without a trusted TLS proxy the login form must still render (200), not 500.
        using var factory = new ProdFactory("Production", new() { ["Seed:DemoData"] = "false" });
        var client = factory.CreateClient();
        var response = await client.GetAsync("/Account/Login");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public async Task ForwardedHeaders_Disabled_SpoofedProtoIgnored_NoSecureCookie()
    {
        // Without ForwardedHeaders:Enabled, X-Forwarded-* headers must have no effect: a plain-http
        // login carrying a spoofed X-Forwarded-Proto: https must NOT produce a Secure auth cookie
        // via SameAsRequest (scheme stays http as seen by the app).
        using var factory = new ProdFactory();
        var response = await LoginRawAsync(factory, req =>
        {
            req.Headers.TryAddWithoutValidation("X-Forwarded-Proto", "https");
            req.Headers.TryAddWithoutValidation("X-Forwarded-Host", "spoofed.example.com");
            req.Headers.TryAddWithoutValidation("X-Forwarded-For", "203.0.113.9");
        }, baseScheme: "http");
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        var cookies = response.Headers.TryGetValues("Set-Cookie", out var values) ? values.ToList() : [];
        var auth = cookies.FirstOrDefault(c => c.Contains(".AspNetCore.Identity.Application", StringComparison.OrdinalIgnoreCase));
        Assert.True(auth is not null, "Auth cookie not set on login.");
        var attributes = auth!.Split(';').Skip(1).Select(a => a.Trim().ToLowerInvariant()).ToList();
        Assert.DoesNotContain("secure", attributes);
    }

    [Fact]
    public void Production_MissingConnectionString_FailsFast()
    {
        using var factory = new ProdFactory("Production", new() { ["ConnectionStrings:DefaultConnection"] = "" });
        var ex = Assert.ThrowsAny<Exception>(() => factory.CreateClient());
        Assert.Contains("DefaultConnection", ex.ToString());
    }

    [Fact]
    public void Production_DemoSeedEnabled_FailsFast()
    {
        using var factory = new ProdFactory("Production", new() { ["Seed:DemoData"] = "true" });
        var ex = Assert.ThrowsAny<Exception>(() => factory.CreateClient());
        Assert.Contains("DemoData", ex.ToString());
    }

    [Fact]
    public async Task Health_DatabaseAndDocumentsHealthy_Returns200()
    {
        using var factory = new ProdFactory();
        var client = factory.CreateClient();
        var response = await client.GetAsync("/health");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("Healthy", (await response.Content.ReadAsStringAsync()).Trim());
    }

    [Fact]
    public async Task Health_DocumentStorageUnavailable_Returns503()
    {
        using var factory = new ProdFactory();
        // Replace the documents directory with a plain file: creation/write probes must fail.
        Directory.Delete(factory.DocsPath, true);
        File.WriteAllText(factory.DocsPath, "not a directory");
        try
        {
            var client = factory.CreateClient();
            var response = await client.GetAsync("/health");
            Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        }
        finally
        {
            File.Delete(factory.DocsPath);
            Directory.CreateDirectory(factory.DocsPath);
        }
    }

    /// <summary>Factory that KEEPS the production DbContext registration (no Npgsql replacement),
    /// pointed at a disposable PostgreSQL database via configuration.</summary>
    private sealed class ProdRegistrationFactory : WebApplicationFactory<Program>
    {
        private readonly string _connectionString;
        private readonly string _docsPath = Path.Combine(Path.GetTempPath(), "brokerdesk-prodreg-" + Guid.NewGuid().ToString("N"));
        public ProdRegistrationFactory(string connectionString) { _connectionString = connectionString; Directory.CreateDirectory(_docsPath); }
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseEnvironment("Testing");
            builder.ConfigureAppConfiguration((_, cfg) => cfg.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:DefaultConnection"] = _connectionString,
                ["Seed:DemoData"] = "false",
                ["BackgroundJobs:Enabled"] = "false",
                ["DocumentStorage:RootPath"] = _docsPath,
                ["RateLimiting:AuthPermitLimit"] = "100000"
            }));
        }
    }

    [Fact]
    public async Task ProdRegistration_ExplicitTransactionQuery_DoesNotThrowRetryStrategy()
    {
        // Regression (Round 24): production registered EnableRetryOnFailure(5), whose retrying
        // execution strategy throws on the first query inside any user-initiated transaction —
        // breaking every transactional service in Production while tests (which register Npgsql
        // without retry) stayed green. This test uses the REAL production registration.
        var baseConn = Environment.GetEnvironmentVariable("BROKERDESK_TEST_POSTGRES_BASE");
        Assert.True(!string.IsNullOrWhiteSpace(baseConn),
            "BROKERDESK_TEST_POSTGRES_BASE is not set: this regression test requires real PostgreSQL (like the other PG suites).");
        var builder = new Npgsql.NpgsqlConnectionStringBuilder(baseConn);
        var dbName = "brokerdesk_prodreg_" + Guid.NewGuid().ToString("N")[..12];
        var serverConn = new Npgsql.NpgsqlConnectionStringBuilder(baseConn) { Database = "postgres" }.ConnectionString;
        await using (var conn = new Npgsql.NpgsqlConnection(serverConn))
        {
            await conn.OpenAsync();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = $"CREATE DATABASE \"{dbName}\"";
            await cmd.ExecuteNonQueryAsync();
        }
        try
        {
            builder.Database = dbName;
            using var factory = new ProdRegistrationFactory(builder.ConnectionString);
            using var scope = factory.Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            Assert.Contains("Npgsql", db.Database.ProviderName ?? "", StringComparison.OrdinalIgnoreCase);
            // The exact shape that threw in Production: user-initiated transaction + query inside it.
            await using var tx = await db.Database.BeginTransactionAsync();
            var userCount = await db.Users.CountAsync(); // must not throw (retry-strategy regression)
            Assert.True(userCount >= 0);
            await tx.CommitAsync();
        }
        finally
        {
            await using var conn = new Npgsql.NpgsqlConnection(serverConn);
            await conn.OpenAsync();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = $"SELECT pg_terminate_backend(pid) FROM pg_stat_activity WHERE datname = '{dbName}'";
            await cmd.ExecuteNonQueryAsync();
            cmd.CommandText = $"DROP DATABASE IF EXISTS \"{dbName}\"";
            await cmd.ExecuteNonQueryAsync();
        }
    }

    private sealed class CapturingLogProvider : Microsoft.Extensions.Logging.ILoggerProvider
    {
        public System.Collections.Concurrent.ConcurrentBag<string> Entries { get; } = new();
        public Microsoft.Extensions.Logging.ILogger CreateLogger(string categoryName) => new CapturingLogger(categoryName, Entries);
        public void Dispose() { }

        private sealed class CapturingLogger(string category, System.Collections.Concurrent.ConcurrentBag<string> entries) : Microsoft.Extensions.Logging.ILogger
        {
            private sealed record ScopeNode(string Text, ScopeNode? Parent);
            private static readonly AsyncLocal<ScopeNode?> Scope = new();
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull
            {
                var previous = Scope.Value;
                Scope.Value = new ScopeNode(Render(state), previous);
                return new Disposable(() => Scope.Value = previous);
            }
            public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel logLevel) => true;
            public void Log<TState>(Microsoft.Extensions.Logging.LogLevel logLevel, Microsoft.Extensions.Logging.EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            {
                var parts = new List<string>();
                for (var n = Scope.Value; n is not null; n = n.Parent) parts.Add(n.Text);
                parts.Reverse();
                var scopeText = string.Join(", ", parts);
                entries.Add($"{category}|{logLevel}|scope=[{scopeText}]|{formatter(state, exception)}");
            }
            private static string Render(object? state)
            {
                if (state is System.Collections.Generic.IEnumerable<System.Collections.Generic.KeyValuePair<string, object>> pairs)
                    return string.Join(", ", pairs.Select(kv => $"{kv.Key}={kv.Value}"));
                return state?.ToString() ?? "";
            }
            private sealed class Disposable(Action dispose) : IDisposable { public void Dispose() => dispose(); }
        }
    }

    [Fact]
    public async Task RequestLogScope_DownstreamLogsCarryRequestAndTenantIds()
    {
        using var factory = new ProdFactory(extra: new()
        {
            ["Logging:LogLevel:Microsoft.EntityFrameworkCore.Database.Command"] = "Information",
            ["Logging:LogLevel:Default"] = "Information"
        });
        var ids = await TestSeed.SeedAsync(factory.Services);
        var capture = new CapturingLogProvider();
        factory.Services.GetRequiredService<Microsoft.Extensions.Logging.ILoggerFactory>().AddProvider(capture);
        var client = factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false, HandleCookies = true });
        var token = await HttpTestHelpers.AntiforgeryTokenAsync(client, "/Account/Login");
        var response = await client.PostAsync("/Account/Login", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["Email"] = "owner-a@test.local", ["Password"] = "Test123!", ["RememberMe"] = "false",
            ["__RequestVerificationToken"] = token
        }));
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        // Authenticated request: tenant context is resolved from the DB, so downstream EF logs
        // must carry TenantId=<TenantA> in scope. (The anonymous login request itself correctly
        // scopes TenantId=-.)
        var index = await client.GetAsync("/Customers/Index");
        Assert.Equal(HttpStatusCode.OK, index.StatusCode);
        // EF command logs emitted inside the request must carry our scope (tenant of owner-a).
        var hasTenant = capture.Entries.Any(e => e.Contains($"TenantId={ids.TenantA}", StringComparison.Ordinal));
        Assert.True(hasTenant, "sample entries: " + string.Join(" || ", capture.Entries.Take(3)));
        Assert.Contains(capture.Entries, e => e.Contains("RequestId=", StringComparison.Ordinal));
    }
}
