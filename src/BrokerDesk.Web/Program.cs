using System.Net;
using System.Threading.RateLimiting;
using BrokerDesk.Application;
using BrokerDesk.Domain;
using BrokerDesk.Infrastructure;
using BrokerDesk.Web.Middleware;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;

var builder = WebApplication.CreateBuilder(args);

// ---- Data protection keys on a Docker volume in container deployments ----
var keysPath = builder.Configuration["DataProtection:KeysPath"];
if (!string.IsNullOrWhiteSpace(keysPath))
{
    // Fail fast with an actionable message (Round 29): a bare IOException here ("file already
    // exists" / unauthorized) left operators guessing. Probe writability now, not at first use.
    try
    {
        Directory.CreateDirectory(keysPath);
        var probe = Path.Combine(keysPath, ".startup-probe-" + Guid.NewGuid().ToString("N"));
        File.WriteAllText(probe, "ok");
        File.Delete(probe);
    }
    catch (Exception ex)
    {
        throw new InvalidOperationException(
            $"DataProtection keys path '{keysPath}' is not usable ({ex.Message}). " +
            "Check the volume mount exists and is writable by the application user (UID 1000).", ex);
    }
    builder.Services.AddDataProtection().PersistKeysToFileSystem(new DirectoryInfo(keysPath));
}

// ---- EF Core / PostgreSQL (Sqlite only when tests replace the registration) ----
var connectionString = builder.Configuration.GetConnectionString("DefaultConnection");
// Production must never fall back to a shipped default secret or demo data:
if (builder.Environment.IsProduction() && string.IsNullOrWhiteSpace(connectionString))
    throw new InvalidOperationException("ConnectionStrings:DefaultConnection must be provided (secret store / environment) in Production; no default is shipped.");
if (builder.Environment.IsProduction() && builder.Configuration.GetValue<bool>("Seed:DemoData"))
    throw new InvalidOperationException("Seed:DemoData must be false in Production; demo seeding is development-only.");
// PostgreSQL in all deployed environments. Integration tests replace this registration
// with SQLite via WebApplicationFactory (see tests/BrokerDesk.IntegrationTests).
// NOTE (Round-24 production defect): do NOT EnableRetryOnFailure here. EF Core's retrying
// execution strategy refuses user-initiated transactions, and the service layer deliberately
// uses explicit transactions (tenant-row lock -> actor revalidation -> mutation) throughout.
// With retry enabled, the first query inside any such transaction throws
// InvalidOperationException in Production (found by the real-image E2E recovery test; the test
// factories register Npgsql without retry, which masked it). Transient-failure retry would
// require wrapping every unit of work in Database.CreateExecutionStrategy().ExecuteAsync(...)
// -- a deliberate future refactor, not a registration flag.
builder.Services.AddDbContext<AppDbContext>(options => options.UseNpgsql(connectionString));


// ---- Identity ----
builder.Services.AddIdentity<ApplicationUser, IdentityRole<Guid>>(options =>
{
    options.Password.RequiredLength = 8;
    options.Password.RequireDigit = true;
    options.Password.RequireUppercase = true;
    options.Password.RequireLowercase = true;
    options.Password.RequireNonAlphanumeric = false;
    options.User.RequireUniqueEmail = true;
    options.Lockout.MaxFailedAccessAttempts = 5;
    options.Lockout.DefaultLockoutTimeSpan = TimeSpan.FromMinutes(15);
    // Email confirmation is required to sign in. Administrator-created staff accounts and the
    // one-time provisioning flow set EmailConfirmed=true at creation (operator-verified channel);
    // self-registered customers remain unconfirmed until they prove email ownership, and are
    // additionally gated by agency activation (IsActive) in AccountController/middleware.
    options.SignIn.RequireConfirmedAccount = true;
})
.AddEntityFrameworkStores<AppDbContext>()
.AddDefaultTokenProviders();

// Revalidate the security stamp on every request so role changes/deactivation
// (which bump the stamp) take effect on the very next request, not up to 30 minutes later.
builder.Services.Configure<SecurityStampValidatorOptions>(options =>
{
    options.ValidationInterval = TimeSpan.Zero;
});

builder.Services.ConfigureApplicationCookie(options =>
{
    options.LoginPath = "/Account/Login";
    options.LogoutPath = "/Account/Logout";
    options.AccessDeniedPath = "/Account/AccessDenied";
    options.ExpireTimeSpan = TimeSpan.FromHours(8);
    options.SlidingExpiration = true;
    options.Cookie.HttpOnly = true;
    options.Cookie.SameSite = SameSiteMode.Lax;
    // Secure in Production (or when explicitly required): the auth cookie must never ride plain HTTP.
    if (builder.Environment.IsProduction() || builder.Configuration.GetValue<bool>("Cookies:RequireSecure"))
        options.Cookie.SecurePolicy = CookieSecurePolicy.Always;
});
// Antiforgery note: SecurePolicy=Always THROWS on non-SSL requests (framework-enforced).
// Round-26 showed the trap (wrong proxy IP -> every form 500); Round-27 closes it by
// construction: Production startup requires trusted forwarded headers (above) and the
// scheme-enforcement middleware below rejects non-https requests before any form can render,
// so in Production the scheme reaching antiforgery is always https and Always is safe.
// Cookies:RequireSecure forces Always in any environment (https-only deployments; forms will
// throw over plain http by design). Development defaults to SameAsRequest so local http works.
var forwardedEnabledEarly = builder.Configuration.GetValue<bool>("ForwardedHeaders:Enabled");
// --- Trusted-proxy startup validation (Round 27) -------------------------------------------
// Production must never silently operate without a trusted TLS terminator: without forwarded
// headers the app cannot distinguish a proxied https request from plain http, and cookie
// security (antiforgery Secure below) would depend on deployment luck. Fail fast instead:
// enabled-without-valid-proxy, invalid proxy entries, and Production-without-forwarding are
// all startup errors with operator-actionable messages (no secrets involved).
var trustedProxyCount = 0;
if (forwardedEnabledEarly)
{
    foreach (var proxy in builder.Configuration.GetSection("ForwardedHeaders:KnownProxies").Get<string[]>() ?? [])
    {
        if (!IPAddress.TryParse(proxy, out _))
            throw new InvalidOperationException($"ForwardedHeaders:KnownProxies contains an invalid IP address: '{proxy}'. Fix or remove that entry.");
        trustedProxyCount++;
    }
    if (trustedProxyCount == 0)
        throw new InvalidOperationException("ForwardedHeaders is enabled but no valid trusted proxy is configured. Set ForwardedHeaders:KnownProxies__0 to the reverse proxy's IP as seen from the application container (see runbook §6).");
}
else if (builder.Environment.IsProduction())
{
    throw new InvalidOperationException("Production requires ForwardedHeaders:Enabled=true with at least one trusted proxy (ForwardedHeaders:KnownProxies__0=<proxy IP>). Plain-HTTP serving is not a supported production topology; see docs/production-runbook.md §6.");
}
// Scanner configuration validation (Round 35): enabled scanning must be operable at startup —
// a missing/nonexistent executable or absurd timeout fails fast here instead of failing every
// upload at runtime (runtime remains fail-closed regardless). Executable-path-only contract:
// the command is invoked directly (no shell) with document bytes on stdin; see runbook §6.1.
if (builder.Configuration.GetValue<bool>("DocumentScanner:Enabled"))
{
    var scannerCommand = builder.Configuration["DocumentScanner:Command"];
    if (string.IsNullOrWhiteSpace(scannerCommand))
        throw new InvalidOperationException("DocumentScanner:Enabled is true but DocumentScanner:Command is not configured. Set it to the scanner executable path (see runbook §6.1).");
    if (Directory.Exists(scannerCommand))
        throw new InvalidOperationException($"DocumentScanner:Command '{scannerCommand}' is a directory, not an executable file. Point it at the scanner binary itself (see runbook §6.1).");
    if (!File.Exists(scannerCommand))
        throw new InvalidOperationException($"DocumentScanner:Command executable not found: '{scannerCommand}'. Mount/provide the scanner binary in the container or disable scanning explicitly.");
    if (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS())
    {
        var mode = File.GetUnixFileMode(scannerCommand);
        if ((mode & (UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute)) == 0)
            throw new InvalidOperationException($"DocumentScanner:Command '{scannerCommand}' exists but is not executable (permission bits {Convert.ToString((int)mode, 8)}). Grant execute permission (chmod +x) or fix the mount.");
        // Format sniff: ELF binary or #! script. Anything else cannot exec on this platform
        // (e.g. a Windows PE binary or a stray text file) — fail fast instead of per-upload.
        var header = new byte[4];
        using (var fs = File.OpenRead(scannerCommand))
            _ = fs.Read(header, 0, header.Length);
        var isElf = header[0] == 0x7F && header[1] == (byte)'E' && header[2] == (byte)'L' && header[3] == (byte)'F';
        var isScript = header[0] == (byte)'#' && header[1] == (byte)'!';
        if (!isElf && !isScript)
            throw new InvalidOperationException($"DocumentScanner:Command '{scannerCommand}' is not a recognized executable format (expected an ELF binary or a #! script for this platform).");
    }
    var scannerTimeout = builder.Configuration.GetValue<int>("DocumentScanner:TimeoutSeconds", 30);
    if (scannerTimeout is < 1 or > 300)
        throw new InvalidOperationException($"DocumentScanner:TimeoutSeconds must be between 1 and 300 (configured: {scannerTimeout}).");
    // Bounded launch probe with EMPTY stdin (no document content): proves exec actually works
    // (permission/format/architecture at execve level) without invoking the scanner on payloads.
    // Any exit code is acceptable — verdicts matter only per-upload; failure to START is not.
    try
    {
        var probeInfo = new System.Diagnostics.ProcessStartInfo
        {
            FileName = scannerCommand,
            RedirectStandardInput = true,
            UseShellExecute = false
        };
        using var probe = System.Diagnostics.Process.Start(probeInfo)
            ?? throw new InvalidOperationException("scanner probe process did not start");
        probe.StandardInput.Close();
        var probeBudget = TimeSpan.FromSeconds(Math.Min(scannerTimeout, 30));
        if (!probe.WaitForExit((int)probeBudget.TotalMilliseconds))
        {
            try { probe.Kill(entireProcessTree: true); } catch { /* already gone */ }
            throw new InvalidOperationException($"DocumentScanner:Command '{scannerCommand}' did not respond to the startup availability probe within {probeBudget.TotalSeconds:0}s (empty stdin). Check the scanner binary and its configuration.");
        }
    }
    catch (InvalidOperationException) { throw; }
    catch (Exception ex)
    {
        throw new InvalidOperationException($"DocumentScanner:Command '{scannerCommand}' cannot be started ({ex.Message}). Check executable format, architecture, and permissions (see runbook §6.1).", ex);
    }
}
builder.Services.Configure<Microsoft.AspNetCore.Antiforgery.AntiforgeryOptions>(o =>
{
    if (builder.Environment.IsProduction() || builder.Configuration.GetValue<bool>("Cookies:RequireSecure"))
        o.Cookie.SecurePolicy = CookieSecurePolicy.Always;
});

builder.Services.AddScoped<Microsoft.AspNetCore.Authorization.IAuthorizationHandler, BrokerDesk.Web.Authorization.CurrentDbRolesHandler>();

// ---- Authorization policies ----
builder.Services.AddAuthorization(options =>
{
    // Database-authoritative: evaluated against current Identity roles on every request,
    // never from (potentially stale) cookie claims. See Authorization/PlatformAdminAuthorization.cs.
    // EVERY policy is database-authoritative: roles are reloaded from Identity storage and
    // intersected with these lists (see CurrentDbRolesAuthorization.cs). Role lists themselves
    // are unchanged from the claims-based definitions.
    options.AddPolicy("PlatformAdminOnly", p => p.AddRequirements(new BrokerDesk.Web.Authorization.CurrentDbRolesRequirement(RoleNames.PlatformAdministrator)));
    options.AddPolicy("AgencyOwnerOrAdmin", p => p.AddRequirements(new BrokerDesk.Web.Authorization.CurrentDbRolesRequirement(RoleNames.PlatformAdministrator, RoleNames.AgencyOwner, RoleNames.AgencyAdministrator)));
    options.AddPolicy("StaffOnly", p => p.AddRequirements(new BrokerDesk.Web.Authorization.CurrentDbRolesRequirement(RoleNames.Staff)));
    options.AddPolicy("FinanceAccess", p => p.AddRequirements(new BrokerDesk.Web.Authorization.CurrentDbRolesRequirement(RoleNames.PlatformAdministrator, RoleNames.AgencyOwner, RoleNames.AgencyAdministrator, RoleNames.FinanceOfficer)));
    options.AddPolicy("ClaimsAccess", p => p.AddRequirements(new BrokerDesk.Web.Authorization.CurrentDbRolesRequirement(RoleNames.PlatformAdministrator, RoleNames.AgencyOwner, RoleNames.AgencyAdministrator, RoleNames.ClaimsOfficer, RoleNames.Agent)));
    options.AddPolicy("SalesAccess", p => p.AddRequirements(new BrokerDesk.Web.Authorization.CurrentDbRolesRequirement(RoleNames.PlatformAdministrator, RoleNames.AgencyOwner, RoleNames.AgencyAdministrator, RoleNames.Agent, RoleNames.OperationsOfficer)));
    options.AddPolicy("CustomerOnly", p => p.AddRequirements(new BrokerDesk.Web.Authorization.CurrentDbRolesRequirement(RoleNames.Customer)));
    options.AddPolicy("ReportsAccess", p => p.AddRequirements(new BrokerDesk.Web.Authorization.CurrentDbRolesRequirement(RoleNames.PlatformAdministrator, RoleNames.AgencyOwner, RoleNames.AgencyAdministrator, RoleNames.FinanceOfficer)));
});

// ---- Rate limiting for authentication-sensitive endpoints ----
builder.Services.AddRateLimiter(options =>
{
    options.AddFixedWindowLimiter("auth", opt =>
    {
        opt.PermitLimit = builder.Configuration.GetValue<int>("RateLimiting:AuthPermitLimit", 10);
        opt.Window = TimeSpan.FromMinutes(1);
        opt.QueueLimit = 0;
    });
    options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
});

// ---- Forwarded headers (opt-in: only behind a trusted reverse proxy) ----
var forwardedEnabled = forwardedEnabledEarly;
if (forwardedEnabled)
{
    builder.Services.Configure<ForwardedHeadersOptions>(o =>
    {
        o.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedHost | ForwardedHeaders.XForwardedProto;
        o.KnownProxies.Clear();
        o.KnownIPNetworks.Clear();
        foreach (var proxy in builder.Configuration.GetSection("ForwardedHeaders:KnownProxies").Get<string[]>() ?? [])
        {
            if (System.Net.IPAddress.TryParse(proxy, out var ip)) o.KnownProxies.Add(ip);
        }
    });
}

// ---- Application services ----
builder.Services.AddInfrastructure(builder.Configuration);
builder.Services.AddApplicationServices();
builder.Services.AddHttpContextAccessor();
builder.Services.AddControllersWithViews(options =>
{
    options.Filters.Add(new Microsoft.AspNetCore.Mvc.AutoValidateAntiforgeryTokenAttribute());
});
// Per-check timeouts (Round 29): without them a paused/hung PostgreSQL left /health hanging
// >40s (observed live), which readiness probes cannot distinguish from a dead app.
builder.Services.AddHealthChecks()
    .AddCheck<BrokerDesk.Web.Health.DatabaseHealthCheck>("database", timeout: TimeSpan.FromSeconds(5))
    .AddCheck<BrokerDesk.Web.Health.DocumentStorageHealthCheck>("documents", timeout: TimeSpan.FromSeconds(5));

var app = builder.Build();

// ---- Startup: migrate (or create for Sqlite/tests) and optionally seed demo data ----
using (var scope = app.Services.CreateScope())
{
    var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
    var logger = scope.ServiceProvider.GetRequiredService<ILogger<Program>>();
    logger.LogInformation("Forwarded headers: enabled={ForwardedEnabled}, trustedProxies={TrustedProxyCount}", forwardedEnabledEarly, trustedProxyCount);
    try
    {
        if (db.Database.ProviderName?.Contains("Npgsql", StringComparison.OrdinalIgnoreCase) == true)
        {
            var retries = 10;
            while (true)
            {
                try { await db.Database.MigrateAsync(); break; }
                catch (Exception ex) when (retries-- > 0)
                {
                    logger.LogWarning(ex, "Database migration attempt failed; retrying ({Retries} left).", retries);
                    await Task.Delay(TimeSpan.FromSeconds(3));
                }
            }
        }
        else
        {
            await db.Database.EnsureCreatedAsync();
        }

        if (builder.Configuration.GetValue<bool>("Seed:DemoData"))
        {
            var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
            var roles = scope.ServiceProvider.GetRequiredService<RoleManager<IdentityRole<Guid>>>();
            var passwords = builder.Configuration.GetSection("Seed:DemoPasswords").Get<SeedData.DemoPasswords>() ?? new SeedData.DemoPasswords();
            // Platform-admin context bypasses tenant query filters during seeding.
            var tenantContext = (TenantContext)scope.ServiceProvider.GetRequiredService<ITenantContext>();
            tenantContext.Set(null, null, "seed", isPlatformAdmin: true);
            await SeedData.SeedAsync(db, users, roles, passwords, logger);
            tenantContext.Clear();
        }
    }
    catch (Exception ex)
    {
        logger.LogError(ex, "Database initialization failed.");
        if (!app.Environment.IsDevelopment()) throw;
    }
}

// ---- Middleware pipeline ----
if (forwardedEnabled) app.UseForwardedHeaders();
// Second host-filter pass AFTER forwarded headers (Round 28): the builder's automatic
// HostFilteringMiddleware runs on the ORIGINAL Host header before forwarding is applied, so a
// forwarded host would otherwise escape AllowedHosts validation. Filtering again here validates
// the effective (forwarded) host as well; with no AllowedHosts configured this is a no-op.
app.UseHostFiltering();
// Production scheme enforcement (Round 27): after forwarded headers have been applied, any
// non-https request (direct http, or http with spoofed/ignored forwarding from an untrusted
// source) is rejected BEFORE routing/controllers/antiforgery can issue a downgraded cookie or
// throw the framework's antiforgery SSL exception. /health is exempt (no cookies; liveness
// probes run over the internal hop). Development/Testing are unaffected (local http works).
if (app.Environment.IsProduction())
{
    app.Use(async (context, next) =>
    {
        if (!context.Request.Path.StartsWithSegments("/health", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(context.Request.Scheme, "https", StringComparison.OrdinalIgnoreCase))
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            await context.Response.WriteAsync("HTTPS required. This application must be served through a TLS-terminating reverse proxy with forwarded headers configured (see production runbook).");
            return;
        }
        await next();
    });
}
if (!app.Environment.IsDevelopment())
{
    app.UseExceptionHandler("/Home/Error");
    app.UseHsts();
}
if (!app.Environment.IsDevelopment() && !app.Environment.IsEnvironment("Testing"))
    app.UseHttpsRedirection();
app.UseStaticFiles();
app.UseRouting();
app.UseRateLimiter();
app.UseAuthentication();
app.UseMiddleware<TenantContextMiddleware>();
// Correlation scope for structured logs (Round 25 observability): every log line emitted by
// downstream handlers/services carries the ASP.NET request id and tenant id (no PII/secrets).
app.Use(async (context, next) =>
{
    var tenantContext = context.RequestServices.GetService<ITenantContext>();
    using (app.Logger.BeginScope(new Dictionary<string, object>
    {
        ["RequestId"] = context.TraceIdentifier,
        ["TenantId"] = tenantContext?.TenantId?.ToString() ?? "-"
    }))
    {
        await next();
    }
});
app.UseAuthorization();

app.Use(async (context, next) =>
{
    context.Response.Headers["X-Content-Type-Options"] = "nosniff";
    context.Response.Headers["X-Frame-Options"] = "DENY";
    context.Response.Headers["Referrer-Policy"] = "strict-origin-when-cross-origin";
    context.Response.Headers["Content-Security-Policy"] = "default-src 'self'; script-src 'self'; style-src 'self' 'unsafe-inline'; img-src 'self' data:; font-src 'self'; object-src 'none'; base-uri 'self'; frame-ancestors 'none'; form-action 'self'";
    await next();
});

app.MapStaticAssets();
app.MapControllerRoute(name: "default", pattern: "{controller=Home}/{action=Index}/{id?}");
app.MapHealthChecks("/health", new Microsoft.AspNetCore.Diagnostics.HealthChecks.HealthCheckOptions
{
    // Per-check timeouts are registered on each check (5s): a hung dependency must surface
    // as Unhealthy within seconds, not hang the probe (Round-29 paused-PostgreSQL exercise).
    // JSON breakdown by component (names + statuses only — never exception text, which can
    // contain host/user/path details). Lets an operator see WHICH dependency is down.
    ResponseWriter = async (context, report) =>
    {
        context.Response.ContentType = "application/json; charset=utf-8";
        var payload = new
        {
            status = report.Status.ToString(),
            checks = report.Entries.Select(e => new { name = e.Key, status = e.Value.Status.ToString() })
        };
        await context.Response.WriteAsync(System.Text.Json.JsonSerializer.Serialize(payload));
    }
});
app.Run();
