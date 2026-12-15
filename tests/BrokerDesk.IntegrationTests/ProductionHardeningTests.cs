using System.Net;
using BrokerDesk.Application;
using BrokerDesk.Infrastructure;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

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

        public ProdFactory(string environment = "Testing", Dictionary<string, string?>? extra = null, string? remoteIp = null)
        {
            _connection.Open();
            _environment = environment;
            _extra = extra ?? new Dictionary<string, string?>();
            RemoteIp = remoteIp;
            Directory.CreateDirectory(DocsPath);
        }
        public string? RemoteIp { get; }

        // TestServer supplies no meaningful peer IP, so forwarded-header trust cannot be
        // exercised without setting RemoteIpAddress explicitly via a startup filter.
        private sealed class RemoteIpFilter(string ip) : IStartupFilter
        {
            public Action<Microsoft.AspNetCore.Builder.IApplicationBuilder> Configure(
                Action<Microsoft.AspNetCore.Builder.IApplicationBuilder> next) => app =>
            {
                app.Use(async (context, next2) =>
                {
                    context.Connection.RemoteIpAddress = System.Net.IPAddress.Parse(ip);
                    await next2();
                });
                next(app);
            };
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
                if (RemoteIp is not null)
                    services.AddSingleton<IStartupFilter>(new RemoteIpFilter(RemoteIp));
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
        }, remoteIp: "127.0.0.1");
        // Start from plain http (LoginRawAsync baseScheme http): the auth cookie can only become
        // Secure here if the forwarded https scheme was actually applied by the middleware.
        var response = await LoginRawAsync(factory, req =>
        {
            req.Headers.TryAddWithoutValidation("X-Forwarded-Proto", "https");
            req.Headers.TryAddWithoutValidation("X-Forwarded-Host", "brokerdesk.example.com");
            req.Headers.TryAddWithoutValidation("X-Forwarded-For", "127.0.0.1");
        }, baseScheme: "http");
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        AssertAuthCookieSecure(response); // SameAsRequest sees the forwarded https scheme
    }

    [Fact]
    public void Production_WithoutForwardedHeaders_FailsFast()
    {
        // Round-27 design: Production requires trusted forwarded headers at startup — no silent
        // plain-http operation (which previously risked downgraded antiforgery cookies or 500s).
        using var factory = new ProdFactory("Production", new() { ["Seed:DemoData"] = "false" });
        var ex = Assert.ThrowsAny<Exception>(() => factory.CreateClient());
        Assert.Contains("ForwardedHeaders", ex.ToString());
    }

    [Fact]
    public void Production_ForwardedEnabledWithoutProxies_FailsFast()
    {
        using var factory = new ProdFactory("Production", new()
        {
            ["Seed:DemoData"] = "false",
            ["ForwardedHeaders:Enabled"] = "true"
        });
        var ex = Assert.ThrowsAny<Exception>(() => factory.CreateClient());
        Assert.Contains("KnownProxies", ex.ToString());
    }

    [Fact]
    public void Production_InvalidProxyIp_RejectedAtStartup()
    {
        using var factory = new ProdFactory("Production", new()
        {
            ["Seed:DemoData"] = "false",
            ["ForwardedHeaders:Enabled"] = "true",
            ["ForwardedHeaders:KnownProxies:0"] = "not-an-ip"
        });
        var ex = Assert.ThrowsAny<Exception>(() => factory.CreateClient());
        Assert.Contains("invalid IP", ex.ToString());
    }

    private static Dictionary<string, string?> ProdForwardedConfig(string proxy = "127.0.0.1") => new()
    {
        ["Seed:DemoData"] = "false",
        ["ForwardedHeaders:Enabled"] = "true",
        ["ForwardedHeaders:KnownProxies:0"] = proxy
    };

    private static void AddForwardedHeaders(HttpRequestMessage request)
    {
        request.Headers.TryAddWithoutValidation("X-Forwarded-Proto", "https");
        request.Headers.TryAddWithoutValidation("X-Forwarded-Host", "localhost");
        request.Headers.TryAddWithoutValidation("X-Forwarded-For", "127.0.0.1");
    }

    [Fact]
    public async Task Production_CorrectForwardedHttps_CookiesSecureAndLoginWorks()
    {
        // Round-28 correction: the request STARTS as plain http from the explicitly configured
        // trusted peer (127.0.0.1 via RemoteIpAddress). Only the forwarded headers may upgrade
        // the effective scheme — proven by the control leg: the identical request WITHOUT
        // X-Forwarded-Proto is rejected by Production https enforcement (400), while WITH it the
        // form renders (200), so the middleware demonstrably applied the forwarded scheme.
        using var factory = new ProdFactory("Production", ProdForwardedConfig(), remoteIp: "127.0.0.1");
        await TestSeed.SeedAsync(factory.Services);
        var client = factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false, HandleCookies = true });
        client.BaseAddress = new Uri("http://localhost");

        var control = await client.GetAsync("/Account/Login");
        Assert.Equal(HttpStatusCode.BadRequest, control.StatusCode);

        var getRequest = new HttpRequestMessage(HttpMethod.Get, "/Account/Login");
        getRequest.Headers.TryAddWithoutValidation("X-Forwarded-Proto", "https");
        getRequest.Headers.TryAddWithoutValidation("X-Forwarded-Host", "localhost");
        getRequest.Headers.TryAddWithoutValidation("X-Forwarded-For", "203.0.113.9");
        var getResponse = await client.SendAsync(getRequest);
        Assert.Equal(HttpStatusCode.OK, getResponse.StatusCode);
        var antiforgeryCookies = getResponse.Headers.GetValues("Set-Cookie")
            .SelectMany(v => v.Split(',', StringSplitOptions.RemoveEmptyEntries))
            .Where(c => c.Contains("Antiforgery", StringComparison.OrdinalIgnoreCase)).ToList();
        Assert.NotEmpty(antiforgeryCookies);
        Assert.All(antiforgeryCookies, c => Assert.Contains("secure", c.Split(';').Skip(1).Select(a => a.Trim()), StringComparer.OrdinalIgnoreCase));

        var page = await getResponse.Content.ReadAsStringAsync();
        var token = System.Text.RegularExpressions.Regex.Match(page, "<input[^>]*__RequestVerificationToken[^>]*value=\"([^\"]+)\"").Groups[1].Value;
        Assert.NotEmpty(token);
        // The antiforgery cookie is Secure; the TestServer client will not replay it over the
        // http:// base address, so send it explicitly (same value the form was issued with).
        var antiforgeryPair = antiforgeryCookies[0].Split(';')[0].Trim();
        var postRequest = new HttpRequestMessage(HttpMethod.Post, "/Account/Login")
        {
            Content = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["Email"] = "platform-admin@test.local", ["Password"] = "Test123!",
                ["RememberMe"] = "false", ["__RequestVerificationToken"] = token
            })
        };
        postRequest.Headers.TryAddWithoutValidation("X-Forwarded-Proto", "https");
        postRequest.Headers.TryAddWithoutValidation("X-Forwarded-Host", "localhost");
        postRequest.Headers.TryAddWithoutValidation("X-Forwarded-For", "203.0.113.9");
        postRequest.Headers.TryAddWithoutValidation("Cookie", antiforgeryPair);
        var postResponse = await client.SendAsync(postRequest);
        Assert.Equal(HttpStatusCode.Redirect, postResponse.StatusCode);
        AssertAuthCookieSecure(postResponse);
    }

    [Fact]
    public async Task Production_TrustedProxyForwardingHttp_Rejected()
    {
        // Even from the trusted peer, a forwarded scheme of plain http must not pass Production
        // https enforcement.
        using var factory = new ProdFactory("Production", ProdForwardedConfig(), remoteIp: "127.0.0.1");
        var client = factory.CreateClient();
        client.BaseAddress = new Uri("http://localhost");
        var request = new HttpRequestMessage(HttpMethod.Get, "/Account/Login");
        request.Headers.TryAddWithoutValidation("X-Forwarded-Proto", "http");
        request.Headers.TryAddWithoutValidation("X-Forwarded-Host", "localhost");
        request.Headers.TryAddWithoutValidation("X-Forwarded-For", "203.0.113.9");
        var response = await client.SendAsync(request);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task Production_ForwardedHostMustSatisfyAllowedHosts()
    {
        var config = ProdForwardedConfig();
        config["AllowedHosts"] = "brokerdesk.example.com";
        using var factory = new ProdFactory("Production", config, remoteIp: "127.0.0.1");
        var client = factory.CreateClient();
        // A correctly behaving proxy sets the original Host to the public hostname, which is
        // what the first (builder) host filter sees; the forwarded host is then re-validated
        // after forwarding by the explicit second pass.
        client.BaseAddress = new Uri("http://brokerdesk.example.com");

        var evil = new HttpRequestMessage(HttpMethod.Get, "/Account/Login");
        evil.Headers.TryAddWithoutValidation("X-Forwarded-Proto", "https");
        evil.Headers.TryAddWithoutValidation("X-Forwarded-Host", "evil.example.com");
        evil.Headers.TryAddWithoutValidation("X-Forwarded-For", "203.0.113.9");
        var evilResponse = await client.SendAsync(evil);
        Assert.Equal(HttpStatusCode.BadRequest, evilResponse.StatusCode);

        var good = new HttpRequestMessage(HttpMethod.Get, "/Account/Login");
        good.Headers.TryAddWithoutValidation("X-Forwarded-Proto", "https");
        good.Headers.TryAddWithoutValidation("X-Forwarded-Host", "brokerdesk.example.com");
        good.Headers.TryAddWithoutValidation("X-Forwarded-For", "203.0.113.9");
        var goodResponse = await client.SendAsync(good);
        Assert.Equal(HttpStatusCode.OK, goodResponse.StatusCode);
    }

    [Fact]
    public async Task Production_PlainHttp_RejectedWithoutInsecureCookieDowngrade()
    {
        using var factory = new ProdFactory("Production", ProdForwardedConfig());
        var client = factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false, HandleCookies = true });
        client.BaseAddress = new Uri("http://localhost");
        var response = await client.GetAsync("/Account/Login");
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        // No antiforgery cookie may be issued without Secure on this path.
        if (response.Headers.TryGetValues("Set-Cookie", out var cookies))
        {
            foreach (var cookie in cookies.SelectMany(v => v.Split(',', StringSplitOptions.RemoveEmptyEntries)))
            {
                if (cookie.Contains("Antiforgery", StringComparison.OrdinalIgnoreCase))
                    Assert.Contains("secure", cookie.Split(';').Skip(1).Select(a => a.Trim()), StringComparer.OrdinalIgnoreCase);
            }
        }
        var body = await response.Content.ReadAsStringAsync();
        Assert.Contains("HTTPS required", body);
    }

    [Fact]
    public async Task Production_WrongProxySpoofedHttps_IgnoredAndRejected()
    {
        // Trusted proxy configured as 10.255.255.1, but the actual peer (set explicitly, since
        // TestServer supplies none) is an untrusted public IP: spoofed X-Forwarded-Proto must be
        // ignored -> scheme stays http -> rejected, not upgraded.
        using var factory = new ProdFactory("Production", ProdForwardedConfig(proxy: "10.255.255.1"), remoteIp: "203.0.113.9");
        var client = factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false, HandleCookies = true });
        client.BaseAddress = new Uri("http://localhost");
        var request = new HttpRequestMessage(HttpMethod.Get, "/Account/Login");
        AddForwardedHeaders(request);
        var response = await client.SendAsync(request);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task DevelopmentEnv_PlainHttpWorks_AntiforgeryNotForcedSecure()
    {
        using var factory = new ProdFactory();
        var client = factory.CreateClient();
        var response = await client.GetAsync("/Account/Login");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var antiforgeryCookies = response.Headers.GetValues("Set-Cookie")
            .SelectMany(v => v.Split(',', StringSplitOptions.RemoveEmptyEntries))
            .Where(c => c.Contains("Antiforgery", StringComparison.OrdinalIgnoreCase)).ToList();
        Assert.NotEmpty(antiforgeryCookies);
        Assert.All(antiforgeryCookies, c => Assert.DoesNotContain("secure", c.Split(';').Skip(1).Select(a => a.Trim()), StringComparer.OrdinalIgnoreCase));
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
        using var json = System.Text.Json.JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal("Healthy", json.RootElement.GetProperty("status").GetString());
        var checks = json.RootElement.GetProperty("checks").EnumerateArray()
            .ToDictionary(c => c.GetProperty("name").GetString()!, c => c.GetProperty("status").GetString());
        Assert.Equal("Healthy", checks["database"]);
        Assert.Equal("Healthy", checks["documents"]);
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
            using var json = System.Text.Json.JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            Assert.Equal("Unhealthy", json.RootElement.GetProperty("status").GetString());
            var checks = json.RootElement.GetProperty("checks").EnumerateArray()
                .ToDictionary(c => c.GetProperty("name").GetString()!, c => c.GetProperty("status").GetString());
            Assert.Equal("Unhealthy", checks["documents"]);
            Assert.Equal("Healthy", checks["database"]);
            // No exception text in the response body (diagnostics belong in logs, not HTTP).
            var body = await response.Content.ReadAsStringAsync();
            Assert.DoesNotContain(factory.DocsPath, body);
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

    [Fact]
    public void DataProtectionKeysPath_IsFile_FailsFastWithActionableMessage()
    {
        var filePath = Path.Combine(Path.GetTempPath(), "brokerdesk-dpfile-" + Guid.NewGuid().ToString("N"));
        File.WriteAllText(filePath, "not a directory");
        try
        {
            using var factory = new ProdFactory(extra: new() { ["DataProtection:KeysPath"] = filePath });
            var ex = Assert.ThrowsAny<Exception>(() => factory.CreateClient());
            Assert.Contains("DataProtection keys path", ex.ToString());
        }
        finally { File.Delete(filePath); }
    }

    // ---- Round-30 DatabaseHealthCheck lifecycle tests (deterministic gates, no sleeps) ----

    private sealed class TrackingScopeFactory(IServiceScopeFactory inner) : IServiceScopeFactory
    {
        private int _created;
        private int _disposed;
        public int Created => Volatile.Read(ref _created);
        public int Disposed => Volatile.Read(ref _disposed);
        public IServiceScope CreateScope()
        {
            Interlocked.Increment(ref _created);
            return new TrackingScope(inner.CreateScope(), () => Interlocked.Increment(ref _disposed));
        }
        private sealed class TrackingScope(IServiceScope inner, Action onDispose) : IServiceScope
        {
            private int _alreadyDisposed;
            public IServiceProvider ServiceProvider => inner.ServiceProvider;
            public void Dispose()
            {
                if (Interlocked.Exchange(ref _alreadyDisposed, 1) == 0)
                {
                    try { inner.Dispose(); } finally { onDispose(); }
                }
            }
        }
    }

    private sealed class FakeLifetime : IHostApplicationLifetime
    {
        private readonly CancellationTokenSource _stopping = new();
        public CancellationToken ApplicationStarted => CancellationToken.None;
        public CancellationToken ApplicationStopping => _stopping.Token;
        public CancellationToken ApplicationStopped => _stopping.Token;
        public void StopApplication() => _stopping.Cancel();
    }

    private static BrokerDesk.Web.Health.DatabaseHealthCheck NewCheck(
        IServiceScopeFactory scopes, FakeLifetime? lifetime = null) =>
        new(scopes, Microsoft.Extensions.Logging.Abstractions.NullLogger<BrokerDesk.Web.Health.DatabaseHealthCheck>.Instance,
            lifetime ?? new FakeLifetime());

    private static async Task WithTimeout(Task task, string what)
    {
        var done = await Task.WhenAny(task, Task.Delay(TimeSpan.FromSeconds(10)));
        Assert.True(done == task, $"{what} did not complete within 10s");
        await task;
    }

    private static async Task<T> WithTimeout<T>(Task<T> task, string what)
    {
        var done = await Task.WhenAny(task, Task.Delay(TimeSpan.FromSeconds(10)));
        Assert.True(done == task, $"{what} did not complete within 10s");
        return await task;
    }

    [Fact]
    public async Task DbHealth_RealProbeHealthy_ScopeDisposedExactlyOnce()
    {
        using var factory = new ProdFactory();
        var tracking = new TrackingScopeFactory(factory.Services.GetRequiredService<IServiceScopeFactory>());
        var check = NewCheck(tracking);
        var result = await WithTimeout(check.CheckHealthAsync(new HealthCheckContext()), "healthy probe");
        Assert.Equal(HealthStatus.Healthy, result.Status);
        Assert.Equal(1, tracking.Created);
        Assert.Equal(tracking.Created, tracking.Disposed);
        // Immediate second call is served from the 1s cache: no new scope/probe.
        var cached = await check.CheckHealthAsync(new HealthCheckContext());
        Assert.Equal(HealthStatus.Healthy, cached.Status);
        Assert.Equal(1, tracking.Created);
    }

    [Fact]
    public async Task DbHealth_CancelledBeforeStart_NoProbeNoScope()
    {
        using var factory = new ProdFactory();
        var tracking = new TrackingScopeFactory(factory.Services.GetRequiredService<IServiceScopeFactory>());
        var check = NewCheck(tracking);
        var probeCalls = 0;
        check.ProbeOverride = _ => { Interlocked.Increment(ref probeCalls); return Task.FromResult(true); };
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var result = await check.CheckHealthAsync(new HealthCheckContext(), cts.Token);
        Assert.Equal(HealthStatus.Unhealthy, result.Status);
        Assert.Equal(0, probeCalls);
        Assert.Equal(0, tracking.Created);
    }

    [Fact]
    public async Task DbHealth_SlowProbe_ConcurrentCallersSingleFlightAndBoundedWait()
    {
        using var factory = new ProdFactory();
        var tracking = new TrackingScopeFactory(factory.Services.GetRequiredService<IServiceScopeFactory>());
        var check = NewCheck(tracking);
        check.ProbeTimeout = TimeSpan.FromMilliseconds(150);
        check.CacheTtl = TimeSpan.Zero;
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var settled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        check.ProbeOverride = async _ =>
        {
            Interlocked.Increment(ref calls);
            await gate.Task;
            settled.TrySetResult();
            return true;
        };
        var callers = Enumerable.Range(0, 5)
            .Select(_ => check.CheckHealthAsync(new HealthCheckContext())).ToList();
        // Deterministic barrier: wait until the single underlying probe has started.
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (Volatile.Read(ref calls) == 0 && DateTime.UtcNow < deadline) await Task.Yield();
        Assert.Equal(1, Volatile.Read(ref calls));
        var results = await WithTimeout(Task.WhenAll(callers), "concurrent callers");
        Assert.All(results, r => Assert.Equal(HealthStatus.Unhealthy, r.Status)); // timed out at 150ms budget
        Assert.Equal(1, Volatile.Read(ref calls)); // single-flight: still exactly one underlying probe
        gate.SetResult();
        await WithTimeout(settled.Task, "abandoned probe settling");
        // The settled probe must not poison subsequent calls: next probe runs and succeeds.
        var after = await WithTimeout(check.CheckHealthAsync(new HealthCheckContext()), "post-stall probe");
        Assert.Equal(HealthStatus.Healthy, after.Status);
        Assert.True(tracking.Created >= 1);
        Assert.Equal(tracking.Created, tracking.Disposed); // every scope disposed exactly once (balanced)
    }

    [Fact]
    public async Task DbHealth_ShutdownCancelsInFlightProbe()
    {
        using var factory = new ProdFactory();
        var lifetime = new FakeLifetime();
        var check = NewCheck(factory.Services.GetRequiredService<IServiceScopeFactory>(), lifetime);
        check.ProbeTimeout = TimeSpan.FromSeconds(30);
        check.CacheTtl = TimeSpan.Zero;
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var observedCancellation = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        check.ProbeOverride = async ct =>
        {
            started.TrySetResult();
            try { await Task.Delay(Timeout.InfiniteTimeSpan, ct); return true; }
            catch (OperationCanceledException) { observedCancellation.TrySetResult(); throw; }
        };
        var call = check.CheckHealthAsync(new HealthCheckContext());
        await WithTimeout(started.Task, "probe start");
        lifetime.StopApplication();
        var result = await WithTimeout(call, "shutdown-cancelled probe");
        Assert.Equal(HealthStatus.Unhealthy, result.Status);
        Assert.True(observedCancellation.Task.IsCompleted);
    }

    [Fact]
    public async Task DbHealth_RealPostgres_HealthyReachable_UnhealthyWhenUnreachable()
    {
        var baseConn = Environment.GetEnvironmentVariable("BROKERDESK_TEST_POSTGRES_BASE");
        Assert.True(!string.IsNullOrWhiteSpace(baseConn),
            "BROKERDESK_TEST_POSTGRES_BASE is not set: real-PostgreSQL health probe test requires it (like the other PG suites).");
        // Reachable leg: production registration factory against the dev database host.
        using (var factory = new ProdFactory())
        {
            // Build a check over a real Npgsql context via a minimal service provider.
            var services = new ServiceCollection()
                .AddDbContext<AppDbContext>(o => o.UseNpgsql(baseConn))
                .AddScoped<ITenantContext, TenantContext>()
                .BuildServiceProvider();
            var check = NewCheck(services.GetRequiredService<IServiceScopeFactory>());
            var healthy = await WithTimeout(check.CheckHealthAsync(new HealthCheckContext()), "PG reachable probe");
            Assert.Equal(HealthStatus.Healthy, healthy.Status);
            services.Dispose();
        }
        // Unreachable leg: connection refused to a port with no listener -> Unhealthy (fast).
        {
            var services = new ServiceCollection()
                .AddDbContext<AppDbContext>(o => o.UseNpgsql("Host=127.0.0.1;Port=59999;Database=brokerdesk_e2e;Username=brokerdesk;Password=unused;Timeout=2;Command Timeout=2"))
                .AddScoped<ITenantContext, TenantContext>()
                .BuildServiceProvider();
            var check = NewCheck(services.GetRequiredService<IServiceScopeFactory>());
            check.ProbeTimeout = TimeSpan.FromSeconds(10);
            var result = await WithTimeout(check.CheckHealthAsync(new HealthCheckContext()), "PG unreachable probe");
            Assert.Equal(HealthStatus.Unhealthy, result.Status);
            services.Dispose();
        }
    }

    // ---- Round-31 publication/lifecycle regression tests ----

    private sealed class FlakyScopeFactory(TrackingScopeFactory tracking) : IServiceScopeFactory
    {
        public int FailCreateTimes;
        public int FailResolveTimes;
        public IServiceScope CreateScope()
        {
            if (Interlocked.Decrement(ref FailCreateTimes) >= 0 && FailCreateTimes >= 0)
                throw new InvalidOperationException("scope creation boom (test)");
            var scope = tracking.CreateScope();
            if (Interlocked.Decrement(ref FailResolveTimes) >= 0 && FailResolveTimes >= 0)
                return new ThrowingResolveScope(scope);
            return scope;
        }
        private sealed class ThrowingResolveScope(IServiceScope inner) : IServiceScope
        {
            public IServiceProvider ServiceProvider => new ThrowingProvider(inner.ServiceProvider);
            public void Dispose() => inner.Dispose();
        }
        private sealed class ThrowingProvider(IServiceProvider inner) : IServiceProvider
        {
            public object? GetService(Type serviceType) =>
                serviceType == typeof(AppDbContext)
                    ? throw new InvalidOperationException("DbContext resolution boom (test)")
                    : inner.GetService(serviceType);
        }
    }

    [Fact]
    public async Task DbHealth_SyncSuccess_NoStaleTask_CacheExpiryStartsNewProbe()
    {
        using var factory = new ProdFactory();
        var check = NewCheck(factory.Services.GetRequiredService<IServiceScopeFactory>());
        check.CacheTtl = TimeSpan.Zero;
        var calls = 0;
        check.ProbeOverride = _ => { Interlocked.Increment(ref calls); return Task.FromResult(true); }; // completes synchronously
        Assert.Equal(HealthStatus.Healthy, (await check.CheckHealthAsync(new HealthCheckContext())).Status);
        Assert.Equal(HealthStatus.Healthy, (await check.CheckHealthAsync(new HealthCheckContext())).Status);
        Assert.Equal(HealthStatus.Healthy, (await check.CheckHealthAsync(new HealthCheckContext())).Status);
        Assert.Equal(3, Volatile.Read(ref calls)); // stale-task bug would pin this at 1
    }

    [Fact]
    public async Task DbHealth_SyncFailure_ThenRecovery_NotPoisoned()
    {
        using var factory = new ProdFactory();
        var check = NewCheck(factory.Services.GetRequiredService<IServiceScopeFactory>());
        check.CacheTtl = TimeSpan.Zero;
        var available = false;
        var calls = 0;
        check.ProbeOverride = _ => { Interlocked.Increment(ref calls); return Task.FromResult(available); };
        Assert.Equal(HealthStatus.Unhealthy, (await check.CheckHealthAsync(new HealthCheckContext())).Status);
        available = true;
        Assert.Equal(HealthStatus.Healthy, (await check.CheckHealthAsync(new HealthCheckContext())).Status);
        Assert.Equal(2, Volatile.Read(ref calls));
    }

    [Fact]
    public async Task DbHealth_SyncThrow_ThenRecovery_NotPoisoned()
    {
        using var factory = new ProdFactory();
        var check = NewCheck(factory.Services.GetRequiredService<IServiceScopeFactory>());
        check.CacheTtl = TimeSpan.Zero;
        var shouldThrow = true;
        check.ProbeOverride = _ => shouldThrow
            ? throw new InvalidOperationException("sync probe boom (test)")
            : Task.FromResult(true);
        var first = await check.CheckHealthAsync(new HealthCheckContext());
        Assert.Equal(HealthStatus.Unhealthy, first.Status);
        shouldThrow = false;
        Assert.Equal(HealthStatus.Healthy, (await check.CheckHealthAsync(new HealthCheckContext())).Status);
    }

    [Fact]
    public async Task DbHealth_ScopeCreationThrows_ThenRecovers_NoScopeLeak()
    {
        using var factory = new ProdFactory();
        var tracking = new TrackingScopeFactory(factory.Services.GetRequiredService<IServiceScopeFactory>());
        var flaky = new FlakyScopeFactory(tracking) { FailCreateTimes = 1, FailResolveTimes = -1 };
        var check = NewCheck(flaky);
        check.CacheTtl = TimeSpan.Zero;
        var first = await check.CheckHealthAsync(new HealthCheckContext());
        Assert.Equal(HealthStatus.Unhealthy, first.Status);
        Assert.Equal(0, tracking.Created);
        Assert.Equal(0, tracking.Disposed);
        var second = await check.CheckHealthAsync(new HealthCheckContext());
        Assert.Equal(HealthStatus.Healthy, second.Status);
        Assert.Equal(1, tracking.Created);
        Assert.Equal(1, tracking.Disposed);
    }

    [Fact]
    public async Task DbHealth_DbContextResolutionThrows_ScopeDisposedOnceThenRecovers()
    {
        using var factory = new ProdFactory();
        var tracking = new TrackingScopeFactory(factory.Services.GetRequiredService<IServiceScopeFactory>());
        var flaky = new FlakyScopeFactory(tracking) { FailCreateTimes = -1, FailResolveTimes = 1 };
        var check = NewCheck(flaky);
        check.CacheTtl = TimeSpan.Zero;
        var first = await check.CheckHealthAsync(new HealthCheckContext());
        Assert.Equal(HealthStatus.Unhealthy, first.Status);
        Assert.Equal(1, tracking.Created);
        Assert.Equal(1, tracking.Disposed); // created scope disposed even though resolution threw
        var second = await check.CheckHealthAsync(new HealthCheckContext());
        Assert.Equal(HealthStatus.Healthy, second.Status);
        Assert.Equal(2, tracking.Created);
        Assert.Equal(2, tracking.Disposed);
    }

    // NOTE (Round 32): the previous "concurrent callers share scope-creation failure" test was
    // misleading — scope creation fails synchronously, so later callers were served from the
    // completed cache, not from a shared in-flight probe. Scope-creation failure/recovery is
    // covered sequentially by DbHealth_ScopeCreationThrows_ThenRecovers_NoScopeLeak. Genuine
    // in-flight sharing is proven below with gated probes: all callers are invoked while the
    // single underlying probe is provably still running (started-signal + closed gate), which
    // excludes cache hits by construction.

    [Fact]
    public async Task DbHealth_ConcurrentCallersShareInFlightSuccessfulProbe_ExactlyOneRuns()
    {
        using var factory = new ProdFactory();
        var check = NewCheck(factory.Services.GetRequiredService<IServiceScopeFactory>());
        check.ProbeTimeout = TimeSpan.FromSeconds(30); // budget must not fire before the gate opens
        check.CacheTtl = TimeSpan.Zero;
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        check.ProbeOverride = async _ =>
        {
            Interlocked.Increment(ref calls);
            started.TrySetResult();
            await gate.Task;
            return true;
        };
        // Invoke five callers WITHOUT awaiting: each runs synchronously until it attaches to the
        // published in-flight task. The probe is gated, so none can complete yet.
        var callers = Enumerable.Range(0, 5).Select(_ => check.CheckHealthAsync(new HealthCheckContext())).ToList();
        await WithTimeout(started.Task, "gated probe start");
        Assert.Equal(1, Volatile.Read(ref calls)); // overlapping callers, exactly one underlying probe
        Assert.All(callers, c => Assert.False(c.IsCompleted)); // genuinely still in flight
        gate.SetResult();
        var results = await WithTimeout(Task.WhenAll(callers), "shared successful probe");
        Assert.All(results, r => Assert.Equal(HealthStatus.Healthy, r.Status));
        Assert.Equal(1, Volatile.Read(ref calls));
    }

    [Fact]
    public async Task DbHealth_ConcurrentCallersShareInFlightFailedProbe_ThenRecover()
    {
        using var factory = new ProdFactory();
        var check = NewCheck(factory.Services.GetRequiredService<IServiceScopeFactory>());
        check.ProbeTimeout = TimeSpan.FromSeconds(30);
        check.CacheTtl = TimeSpan.Zero;
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        var fail = true;
        check.ProbeOverride = async _ =>
        {
            Interlocked.Increment(ref calls);
            started.TrySetResult();
            await gate.Task;
            if (fail) throw new InvalidOperationException("gated probe failure (test)");
            return true;
        };
        var callers = Enumerable.Range(0, 4).Select(_ => check.CheckHealthAsync(new HealthCheckContext())).ToList();
        await WithTimeout(started.Task, "gated failing probe start");
        Assert.Equal(1, Volatile.Read(ref calls));
        Assert.All(callers, c => Assert.False(c.IsCompleted));
        gate.SetResult();
        var results = await WithTimeout(Task.WhenAll(callers), "shared failed probe");
        Assert.All(results, r => Assert.Equal(HealthStatus.Unhealthy, r.Status));
        Assert.Equal(1, Volatile.Read(ref calls));
        // Recovery: the failure must not poison later checks.
        fail = false;
        var recovered = await check.CheckHealthAsync(new HealthCheckContext());
        Assert.Equal(HealthStatus.Healthy, recovered.Status);
        Assert.Equal(2, Volatile.Read(ref calls));
    }

    [Fact]
    public async Task DbHealth_ShutdownDuringProbe_ScopeDisposedOnceAfterSettle()
    {
        using var factory = new ProdFactory();
        var tracking = new TrackingScopeFactory(factory.Services.GetRequiredService<IServiceScopeFactory>());
        var lifetime = new FakeLifetime();
        var check = NewCheck(tracking, lifetime);
        check.ProbeTimeout = TimeSpan.FromSeconds(30);
        check.CacheTtl = TimeSpan.Zero;
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        check.ProbeOverride = async ct =>
        {
            started.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, ct); // observes linked probe token
            return true;
        };
        var call = check.CheckHealthAsync(new HealthCheckContext());
        await WithTimeout(started.Task, "probe start");
        lifetime.StopApplication();
        var result = await WithTimeout(call, "shutdown-cancelled probe");
        Assert.Equal(HealthStatus.Unhealthy, result.Status);
        Assert.Equal(1, tracking.Created);
        Assert.Equal(1, tracking.Disposed);
    }

    [Fact]
    public async Task FailedLogin_IsLoggedWithoutPassword()
    {
        using var factory = new ProdFactory();
        await TestSeed.SeedAsync(factory.Services);
        var capture = new CapturingLogProvider();
        factory.Services.GetRequiredService<Microsoft.Extensions.Logging.ILoggerFactory>().AddProvider(capture);
        var client = factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false, HandleCookies = true });
        var token = await HttpTestHelpers.AntiforgeryTokenAsync(client, "/Account/Login");
        var response = await client.PostAsync("/Account/Login", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["Email"] = "owner-a@test.local", ["Password"] = "WrongPass123!",
            ["RememberMe"] = "false", ["__RequestVerificationToken"] = token
        }));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode); // back to form with error
        Assert.Contains(capture.Entries, e => e.Contains("Failed login", StringComparison.Ordinal));
        Assert.DoesNotContain(capture.Entries, e => e.Contains("WrongPass123!", StringComparison.Ordinal));
    }

    [Fact]
    public void ScannerEnabled_NoCommand_FailsFastAtStartup()
    {
        using var factory = new ProdFactory(extra: new() { ["DocumentScanner:Enabled"] = "true" });
        var ex = Assert.ThrowsAny<Exception>(() => factory.CreateClient());
        Assert.Contains("DocumentScanner:Command", ex.ToString());
    }

    [Fact]
    public void ScannerEnabled_MissingExecutable_FailsFastAtStartup()
    {
        using var factory = new ProdFactory(extra: new()
        {
            ["DocumentScanner:Enabled"] = "true",
            ["DocumentScanner:Command"] = "/nonexistent/scanner-xyz"
        });
        var ex = Assert.ThrowsAny<Exception>(() => factory.CreateClient());
        Assert.Contains("not found", ex.ToString());
    }

    [Fact]
    public void ScannerEnabled_InvalidTimeout_FailsFastAtStartup()
    {
        using var factory = new ProdFactory(extra: new()
        {
            ["DocumentScanner:Enabled"] = "true",
            ["DocumentScanner:Command"] = "/bin/true",
            ["DocumentScanner:TimeoutSeconds"] = "0"
        });
        var ex = Assert.ThrowsAny<Exception>(() => factory.CreateClient());
        Assert.Contains("TimeoutSeconds", ex.ToString());
    }

    [Fact]
    public void ScannerEnabled_NonExecutableFile_FailsFastAtStartup()
    {
        var filePath = Path.Combine(Path.GetTempPath(), "bd-noscan-" + Guid.NewGuid().ToString("N"));
        File.WriteAllText(filePath, "#!/bin/sh\nexit 0\n");
        try
        {
            using var factory = new ProdFactory(extra: new()
            {
                ["DocumentScanner:Enabled"] = "true",
                ["DocumentScanner:Command"] = filePath
            });
            var ex = Assert.ThrowsAny<Exception>(() => factory.CreateClient());
            Assert.Contains("not executable", ex.ToString());
        }
        finally { File.Delete(filePath); }
    }

    [Fact]
    public void ScannerEnabled_DirectoryAsCommand_FailsFastAtStartup()
    {
        var dirPath = Path.Combine(Path.GetTempPath(), "bd-scandir-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dirPath);
        try
        {
            using var factory = new ProdFactory(extra: new()
            {
                ["DocumentScanner:Enabled"] = "true",
                ["DocumentScanner:Command"] = dirPath
            });
            var ex = Assert.ThrowsAny<Exception>(() => factory.CreateClient());
            Assert.Contains("directory", ex.ToString());
        }
        finally { Directory.Delete(dirPath, true); }
    }

    [Fact]
    public void ScannerEnabled_InvalidFormat_FailsFastAtStartup()
    {
        var filePath = Path.Combine(Path.GetTempPath(), "bd-badfmt-" + Guid.NewGuid().ToString("N"));
        File.WriteAllText(filePath, "this is not an executable format");
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(filePath, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        try
        {
            using var factory = new ProdFactory(extra: new()
            {
                ["DocumentScanner:Enabled"] = "true",
                ["DocumentScanner:Command"] = filePath
            });
            var ex = Assert.ThrowsAny<Exception>(() => factory.CreateClient());
            Assert.Contains("not a recognized executable format", ex.ToString());
        }
        finally { File.Delete(filePath); }
    }
}
