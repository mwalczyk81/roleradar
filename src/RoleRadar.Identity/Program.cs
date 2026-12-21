using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.HttpLogging;
using Microsoft.AspNetCore.Identity;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using OpenTelemetry.Trace;
using RoleRadar.Identity.Configuration;
using RoleRadar.Identity.Data;
using RoleRadar.Identity.Observability;
using RoleRadar.Identity.Services;
using RoleRadar.Observability;

namespace RoleRadar.Identity;

public partial class Program
{
    /// <summary>What the image's built-in <c>--healthcheck</c> calls unless ROLERADAR_HEALTHCHECK_URL says otherwise: readiness, not just liveness.</summary>
    public const string DefaultHealthcheckUrl = "http://127.0.0.1:8080/health/ready";

    public static async Task<int> Main(string[] args)
    {
        if (args.Contains("--healthcheck", StringComparer.OrdinalIgnoreCase))
        {
            var healthUrl = Environment.GetEnvironmentVariable("ROLERADAR_HEALTHCHECK_URL")
                ?? DefaultHealthcheckUrl;
            using var handler = new SocketsHttpHandler { ConnectTimeout = TimeSpan.FromSeconds(2) };
            using var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(3) };
            try
            {
                using var response = await client.GetAsync(healthUrl);
                return response.IsSuccessStatusCode ? 0 : 1;
            }
            catch
            {
                return 1;
            }
        }

        var app = CreateApp(args);
        await app.RunAsync();
        return 0;
    }

    public static WebApplication CreateApp(
        string[]? args = null,
        Action<WebApplicationBuilder>? configureBuilder = null)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            Args = args ?? [],
            ApplicationName = typeof(Program).Assembly.GetName().Name
        });

        // Logging first, so providers a test adds through configureBuilder are kept (feature 013, ADR 0041).
        builder.Logging.ClearProviders().AddRoleRadarLogging("identity", LogStream.Split, builder.Configuration);

        // OpenTelemetry tracing (feature 015, ADR 0050, ADR 0050 addendum): registered before configureBuilder so RoleRadarSpanAttributeProcessor
        // runs ahead of any test exporter added via ConfigureOpenTelemetryTracerProvider.
        // Uses OpenTelemetry.Instrumentation.AspNetCore (Principle X, maintained library) instead of hand-set span tags.
        builder.Services.AddRoleRadarTelemetry("roleradar-identity", builder.Configuration, tracing =>
        {
            tracing.AddAspNetCoreInstrumentation(options =>
            {
                options.RecordException = false;
            });
        });

        builder.Services.AddHttpLogging(logging =>
        {
            logging.LoggingFields = HttpLoggingFields.RequestMethod
                | HttpLoggingFields.RequestPath
                | HttpLoggingFields.ResponseStatusCode
                | HttpLoggingFields.Duration;
            logging.CombineLogs = true;
        });

        configureBuilder?.Invoke(builder);

        var identityConnectionString = builder.Configuration.GetConnectionString("IdentityConnection")
            ?? Environment.GetEnvironmentVariable("ROLERADAR_IDENTITY_DB")
            ?? "Data Source=/data/identity/identity.db";

        var sqliteDataSource = new SqliteConnectionStringBuilder(identityConnectionString).DataSource;
        var identityDataDir = Path.GetDirectoryName(sqliteDataSource);
        if (string.IsNullOrWhiteSpace(identityDataDir))
        {
            identityDataDir = "/data/identity";
        }

        var dpKeysDir = new DirectoryInfo(Path.Combine(identityDataDir, "dpkeys"));
        dpKeysDir.Create();
        builder.Services.AddDataProtection()
            .PersistKeysToFileSystem(dpKeysDir);

        var signingKeysDir = Path.Combine(identityDataDir, "keys");
        Directory.CreateDirectory(signingKeysDir);

        builder.Services.AddRazorPages()
            .AddApplicationPart(typeof(Program).Assembly);

        builder.Services.AddDbContext<IdentityAppDbContext>(options =>
            options.UseSqlite(identityConnectionString));

        builder.Services.AddIdentity<IdentityUser<Guid>, IdentityRole<Guid>>(options =>
        {
            // Feature 016 (research R11): schema version 3, shared by every place that builds the context.
            IdentityStoreSetup.ConfigureIdentityOptions(options);
            // Feature 016 (FR-014): the password page's rules, shared with identity recover-owner.
            OwnerPasswordRules.Configure(options.Password);
            options.Lockout.AllowedForNewUsers = true;
            options.Lockout.MaxFailedAccessAttempts = 5;
            options.Lockout.DefaultLockoutTimeSpan = TimeSpan.FromMinutes(15);
        })
        .AddEntityFrameworkStores<IdentityAppDbContext>()
        .AddDefaultTokenProviders()
        .AddClaimsPrincipalFactory<RoleRadar.Identity.Services.RoleRadarUserClaimsPrincipalFactory>();

        // Feature 014 (ADR 0042): the sign-in page checks one-time codes through this service (platform provider + replay guard).
        builder.Services.AddScoped<RoleRadar.Identity.Services.OwnerProvisioningService>();

        var issuerUri = builder.Configuration["Identity:IssuerUri"]
            ?? Environment.GetEnvironmentVariable("ROLERADAR_IDENTITY_ISSUER_URI");

        // Feature 016 (passkeys and the account area). The relying party and the one allowed origin come from the issuer address and are never
        // hard-coded (contracts/configuration.md). A passkey must verify the user and be discoverable, because sign-in is usernameless.
        var passkeyEnvironment = new PasskeyEnvironment(issuerUri);
        builder.Services.AddSingleton(passkeyEnvironment);
        builder.Services.Configure<IdentityPasskeyOptions>(options =>
        {
            passkeyEnvironment.Configure(options);
            options.UserVerificationRequirement = "required";
            options.ResidentKeyRequirement = "required";
        });

        // Research R7: another session's cookie must end within the access-token tail (10 minutes), and the platform default for the stamp
        // check is 30 minutes. One minute, driven by the host's TimeProvider so tests control it.
        builder.Services.TryAddSingleton(TimeProvider.System);
        builder.Services.AddOptions<SecurityStampValidatorOptions>().Configure<TimeProvider>((options, clock) =>
        {
            options.ValidationInterval = TimeSpan.FromMinutes(1);
            options.TimeProvider = clock;
        });

        // The window can only be shortened, within 1 to 600 seconds; an invalid value stops startup here (research R6).
        var recentSignInWindow = RecentSignIn.ResolveWindow(builder.Configuration[RecentSignIn.WindowSettingName]);
        builder.Services.AddSingleton(services => new RecentSignIn(services.GetRequiredService<TimeProvider>(), recentSignInWindow));
        builder.Services.AddSingleton<PasskeyHandle>();
        builder.Services.AddSingleton<AuthenticatorEnrolment>();
        builder.Services.AddScoped<AuthenticatorKeyReplacement>();
        builder.Services.AddScoped<PasskeyLastUsedStore>();
        builder.Services.AddScoped<PasskeyService>();
        builder.Services.AddScoped<CurrentSessionId>();
        builder.Services.AddScoped<OwnerGrantRevocation>();
        builder.Services.AddScoped<CredentialChangeCoordinator>();
        builder.Services.AddScoped<OwnerSignIn>();
        builder.Services.AddScoped<PasskeySignInPolicy>();
        builder.Services.AddScoped<FirstPasskeyPrompt>();
        builder.Services.AddScoped<PasskeyRegistration>();

        var clients = IdentityServerConfig.GetClients(builder.Configuration).ToList();

        // Loopback HTTP (the local AppHost loop) cannot use SameSite=None cookies; every other setup keeps Duende's default.
        var loopbackSameSite = LoopbackCookiePolicy.Resolve(issuerUri);
        if (loopbackSameSite != SameSiteMode.Unspecified)
        {
            builder.Services.PostConfigure<Microsoft.AspNetCore.Authentication.Cookies.CookieAuthenticationOptions>(
                IdentityConstants.ApplicationScheme,
                cookie => cookie.Cookie.SameSite = loopbackSameSite);
        }

        builder.Services.AddIdentityServer(options =>
        {
            if (!string.IsNullOrWhiteSpace(issuerUri))
            {
                options.IssuerUri = issuerUri.Trim();
            }

            if (loopbackSameSite != SameSiteMode.Unspecified)
            {
                options.Authentication.CookieSameSiteMode = loopbackSameSite;
                options.Authentication.CheckSessionCookieSameSiteMode = loopbackSameSite;
            }

            options.Events.RaiseErrorEvents = true;
            options.Events.RaiseInformationEvents = true;
            options.Events.RaiseFailureEvents = true;
            options.Events.RaiseSuccessEvents = true;
            options.KeyManagement.Enabled = true;
            options.KeyManagement.RotationInterval = TimeSpan.FromDays(30);
            options.KeyManagement.KeyPath = signingKeysDir;
        })
        .AddAspNetIdentity<IdentityUser<Guid>>()
        .AddProfileService<RoleRadar.Identity.Services.RoleRadarProfileService>()
        .AddOperationalStore<IdentityAppDbContext>(options =>
        {
            options.EnableTokenCleanup = true;
            options.TokenCleanupInterval = 3600;
        })
        .AddInMemoryIdentityResources(IdentityServerConfig.GetIdentityResources())
        .AddInMemoryApiScopes(IdentityServerConfig.GetApiScopes())
        .AddInMemoryApiResources(IdentityServerConfig.GetApiResources())
        .AddInMemoryClients(clients);

        IdentityServerConfig.ConfigureRateLimiting(builder.Services);

        builder.Services.AddHealthChecks()
            .AddCheck<IdentityReadinessCheck>("identity-db", failureStatus: HealthStatus.Unhealthy, tags: [HealthEndpoints.ReadyTag]);

        var app = builder.Build();

        using (var scope = app.Services.CreateScope())
        {
            var dbContext = scope.ServiceProvider.GetRequiredService<IdentityAppDbContext>();
            dbContext.Database.Migrate();
        }

        app.UseHttpLogging();

        // 009 US4: the kit and Identity assets, then the /Account headers (form-action comes from the registered clients).
        app.UseStaticFiles();
        app.UseAccountSecurityHeaders(clients);

        // The limiter reads the endpoint's RequireRateLimiting metadata, which only exists after routing has chosen the endpoint
        // (ADR 0017 addendum). Static files above are served before it, so they are never limited.
        app.UseRouting();
        app.UseRateLimiter();

        app.UseIdentityServer();
        app.UseAuthorization();

        app.MapRoleRadarHealth();

        app.MapRazorPages().RequireRateLimiting(IdentityServerConfig.AuthRateLimitPolicy);

        return app;
    }
}
