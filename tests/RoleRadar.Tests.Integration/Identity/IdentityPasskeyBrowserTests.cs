using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using RoleRadar.Identity.Data;
using RoleRadar.Identity.Services;
using Xunit;

namespace RoleRadar.Tests.Integration.Identity;

/// <summary>
/// Feature 016 (T072, quickstart section 3). The passkey flows in a real Chromium with its virtual authenticator, against the real
/// Identity host in this process on <c>http://localhost:&lt;free port&gt;</c>. One host, one throwaway database and one Playwright run per
/// scenario, so the in-memory rate limit never carries over and no limit is changed. No Docker and no certificate. Each scenario also
/// scans everything the host logged for the secrets of that run (SC-006). The owner and every value are fictional.
/// </summary>
[Trait("Lane", "real-stack")]
[Collection("BenchmarkCollection")] // not beside the other Playwright run (RealStackEndToEndTests)
public sealed class IdentityPasskeyBrowserTests
{
    [Fact]
    public Task AddAfterSignIn_ThenSignInWithThePasskey() =>
        RunAsync("add-and-sign-in", new Setup(), async host =>
        {
            Assert.Equal(1, await host.PasskeyCountAsync());
            host.AssertEvents(5007, 1);
            host.AssertEvents(5005, 1);
        });

    [Fact]
    public Task ARefusedAssertion_CreatesNoSession_AndRaisesOneFailureEvent() =>
        RunAsync("rejected-assertion", new Setup(), host =>
        {
            host.AssertEvents(5006, 1);
            host.AssertEvents(5005, 0);
            return Task.CompletedTask;
        });

    [Fact]
    public Task ACancelledPrompt_AndAStorageLessDevice_SaveNothing() =>
        RunAsync("cancel-and-no-storage", new Setup(), async host =>
        {
            Assert.Equal(0, await host.PasskeyCountAsync());
            host.AssertEvents(5007, 0);
        });

    [Fact]
    public Task TheSkipPath_LeadsToAddingAPasskeyFromTheAccountArea() =>
        RunAsync("skip-path", new Setup(), async host => Assert.Equal(1, await host.PasskeyCountAsync()));

    [Fact]
    public Task TheFirstPasskeyStep_IsOfferedOnce() =>
        RunAsync("prompt-once", new Setup(), async host => Assert.Equal(0, await host.PasskeyCountAsync()));

    [Fact]
    public Task TheSameDevice_CannotBeRegisteredTwice() =>
        RunAsync("same-device-twice", new Setup(PromptAlreadyOffered: true), async host =>
        {
            Assert.Equal(1, await host.PasskeyCountAsync());
            host.AssertEvents(5007, 1);
        });

    [Fact]
    public Task TheLastWayToSignIn_CannotBeRemoved() =>
        RunAsync("last-method", new Setup(SeededPasskeys: 1), async host =>
        {
            Assert.Equal(1, await host.PasskeyCountAsync());
            host.AssertEvents(5010, 0);
            host.AssertEvents(5013, 1);
        });

    [Fact]
    public Task AChangeAfterTheWindow_AsksToSignInAgain_AndChangesNothing() =>
        RunAsync("gate", new Setup(SeededPasskeys: 1, WindowSeconds: 10), async host =>
        {
            Assert.Equal(["Seeded passkey 1"], await host.PasskeyNamesAsync());
            host.AssertEvents(5009, 0);
        });

    [Fact]
    public Task TheTenthPasskeyIsAdded_AndTheEleventhRefused() =>
        RunAsync("cap", new Setup(SeededPasskeys: 9), async host =>
        {
            Assert.Equal(10, await host.PasskeyCountAsync());
            host.AssertEvents(5007, 1);
            host.AssertEvents(5008, 1);
        });

    private static async Task RunAsync(string scenario, Setup setup, Func<BrowserHost, Task> assertAfterwards)
    {
        await using var host = await BrowserHost.StartAsync(setup);

        var (exitCode, output) = await RunPlaywrightAsync(host, scenario);
        TestContext.Current.TestOutputHelper?.WriteLine(output);

        Assert.True(exitCode == 0, $"Playwright scenario '{scenario}' exited {exitCode}.\n{output}");
        Assert.Contains("1 passed", output, StringComparison.Ordinal); // a skipped run also exits 0
        await assertAfterwards(host);
        await host.AssertNothingSecretWasLoggedAsync();
    }

    private static async Task<(int ExitCode, string Output)> RunPlaywrightAsync(BrowserHost host, string scenario)
    {
        // Its own output folder and the list reporter only, so a run never replaces another lane's results or report.
        var arguments = $"--filter web exec playwright test --project=identity-passkeys --grep=@{scenario} --reporter=list --output=test-results/identity-passkeys/{scenario}";
        var start = new ProcessStartInfo
        {
            FileName = OperatingSystem.IsWindows() ? "cmd.exe" : "pnpm",
            Arguments = OperatingSystem.IsWindows() ? $"/c pnpm {arguments}" : arguments,
            WorkingDirectory = RepositoryRoot(),
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        start.Environment["E2E_IDENTITY_URL"] = host.BaseUrl;
        start.Environment["E2E_USERNAME"] = BrowserHost.Username;
        start.Environment["E2E_PASSWORD"] = BrowserHost.Password;
        start.Environment["E2E_TOTP_KEY"] = host.AuthenticatorKey;

        using var process = Process.Start(start) ?? throw new InvalidOperationException("Failed to start Playwright.");
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        try
        {
            await process.WaitForExitAsync(timeout.Token);
        }
        catch (OperationCanceledException)
        {
            process.Kill(entireProcessTree: true);
            throw new TimeoutException($"Playwright scenario '{scenario}' did not finish in 3 minutes.");
        }

        return (process.ExitCode, await stdout + await stderr);
    }

    private static string RepositoryRoot()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            if (File.Exists(Path.Combine(directory.FullName, "RoleRadar.sln")))
            {
                return directory.FullName;
            }
        }

        throw new InvalidOperationException("Could not locate RoleRadar.sln from the test base directory.");
    }

    private sealed record Setup(int SeededPasskeys = 0, bool PromptAlreadyOffered = false, int? WindowSeconds = null);

    /// <summary>The real Identity host plus the test-only routes the spec uses to change state under a signed-in browser.</summary>
    private sealed class BrowserHost : IAsyncDisposable
    {
        public const string Username = "fictional-browser-owner";
        public const string Password = "Fictional-Browser-Pw-5!"; // gitleaks:allow

        private readonly WebApplication _app;
        private readonly string _directory;
        private readonly CapturedLog _log;

        private BrowserHost(WebApplication app, string directory, CapturedLog log, string baseUrl, string authenticatorKey)
        {
            _app = app;
            _directory = directory;
            _log = log;
            BaseUrl = baseUrl;
            AuthenticatorKey = authenticatorKey;
        }

        public string BaseUrl { get; }

        public string AuthenticatorKey { get; }

        public static async Task<BrowserHost> StartAsync(Setup setup)
        {
            var directory = Directory.CreateTempSubdirectory("rrtest-passkey-browser-").FullName;
            var baseUrl = $"http://localhost:{FreeLoopbackPort()}";
            var log = new CapturedLog();

            var app = RoleRadar.Identity.Program.CreateApp(["--urls", baseUrl], builder =>
            {
                var settings = new Dictionary<string, string?>
                {
                    ["ConnectionStrings:IdentityConnection"] = $"Data Source={Path.Combine(directory, "identity.db")}",
                    ["Identity:IssuerUri"] = baseUrl,
                    ["Clients:Web:Secret"] = "web-secret-test-123456789012345",
                    ["Clients:Headless:Secret"] = "headless-secret-test-123456789012345",
                    ["Clients:Web:RedirectUri"] = "http://localhost:5003/auth/callback",
                    ["Clients:Web:PostLogoutRedirectUri"] = "http://localhost:5003/auth/logout",
                };
                if (setup.WindowSeconds is { } seconds)
                {
                    settings[RecentSignIn.WindowSettingName] = seconds.ToString(System.Globalization.CultureInfo.InvariantCulture);
                }

                builder.Configuration.AddInMemoryCollection(settings);
                // The pages' scripts and styles live in the Identity project; outside a published build the platform serves them this way.
                builder.WebHost.UseStaticWebAssets();
                builder.Logging.AddProvider(log);
                builder.Services.AddSingleton<IStartupFilter, TestRoutes>();
            });
            await app.StartAsync();

            string authenticatorKey;
            using (var scope = app.Services.CreateScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<IdentityAppDbContext>();
                var owner = await OwnerProvisioningService.Create(db).ProvisionOwnerAsync(Username, Password);
                authenticatorKey = owner.AuthenticatorKey;
                var user = await db.Users.SingleAsync();
                user.TwoFactorEnabled = true;
                if (setup.PromptAlreadyOffered)
                {
                    db.UserTokens.Add(new IdentityUserToken<Guid> { UserId = owner.UserId, LoginProvider = "RoleRadar.Passkeys", Name = "PromptOffered", Value = "true" });
                }

                await db.SaveChangesAsync();
                for (var number = 1; number <= setup.SeededPasskeys; number++)
                {
                    await SeedPasskeyAsync(db, number);
                }
            }

            return new BrowserHost(app, directory, log, baseUrl, authenticatorKey);
        }

        public async Task<int> PasskeyCountAsync()
        {
            using var scope = _app.Services.CreateScope();
            return await scope.ServiceProvider.GetRequiredService<IdentityAppDbContext>().Set<IdentityUserPasskey<Guid>>().CountAsync();
        }

        public async Task<IReadOnlyList<string?>> PasskeyNamesAsync()
        {
            using var scope = _app.Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<IdentityAppDbContext>();
            return [.. (await db.Set<IdentityUserPasskey<Guid>>().AsNoTracking().ToListAsync()).Select(passkey => passkey.Data.Name)];
        }

        public void AssertEvents(int eventId, int expected)
        {
            var seen = _log.Entries.Count(entry => entry.EventId == eventId);
            Assert.True(seen == expected, $"Expected {expected} event(s) {eventId}, saw {seen}.");
        }

        public async Task AssertNothingSecretWasLoggedAsync()
        {
            var secrets = new List<string> { Username, Password, AuthenticatorKey, "Fictional laptop", "Fictional phone", "Fictional tenth", "Seeded passkey" };
            using (var scope = _app.Services.CreateScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<IdentityAppDbContext>();
                foreach (var passkey in await db.Set<IdentityUserPasskey<Guid>>().AsNoTracking().ToListAsync())
                {
                    secrets.Add(WebEncoders.Base64UrlEncode(passkey.CredentialId));
                    secrets.Add(Convert.ToBase64String(passkey.CredentialId));
                    secrets.Add(Convert.ToHexString(passkey.CredentialId));
                }
            }

            Assert.NotEmpty(_log.Entries);
            foreach (var secret in secrets)
            {
                var leaked = _log.Entries.FirstOrDefault(entry => entry.Text.Contains(secret, StringComparison.OrdinalIgnoreCase));
                Assert.True(leaked is null, $"A secret of this run ({secrets.IndexOf(secret)}) appears in a log record of category '{leaked?.Category}'.");
            }
        }

        public async ValueTask DisposeAsync()
        {
            await _app.DisposeAsync();
            SqliteConnection.ClearAllPools();
            try
            {
                Directory.Delete(_directory, recursive: true);
            }
            catch (IOException)
            {
            }
        }

        private static async Task SeedPasskeyAsync(IdentityAppDbContext db, int number)
        {
            var owner = await db.Users.AsNoTracking().SingleAsync();
            db.Set<IdentityUserPasskey<Guid>>().Add(new IdentityUserPasskey<Guid>
            {
                UserId = owner.Id,
                CredentialId = [0x7A, (byte)number, 0x31, 0x42, 0x53, 0x64, 0x75, 0x16],
                Data = new IdentityPasskeyData
                {
                    Name = $"Seeded passkey {number}",
                    PublicKey = [1, 2, 3],
                    CreatedAt = DateTimeOffset.UtcNow,
                    Transports = ["internal"],
                    IsUserVerified = true,
                    AttestationObject = [4],
                    ClientDataJson = [5],
                },
            });
            await db.SaveChangesAsync();
        }

        private static int FreeLoopbackPort()
        {
            using var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            return ((IPEndPoint)listener.LocalEndpoint).Port;
        }

        /// <summary>Added by a startup filter in this test only, ahead of the whole pipeline, so nothing ships and no permit is used.</summary>
        private sealed class TestRoutes : IStartupFilter
        {
            public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
            {
                app.Use(async (context, following) =>
                {
                    if (!HttpMethods.IsPost(context.Request.Method) || !context.Request.Path.StartsWithSegments("/__test", out var action))
                    {
                        await following(context);
                        return;
                    }

                    var db = context.RequestServices.GetRequiredService<IdentityAppDbContext>();
                    switch (action.Value)
                    {
                        case "/clear-authenticator-key":
                            await db.UserTokens.Where(token => token.Name == "AuthenticatorKey").ExecuteDeleteAsync();
                            break;
                        case "/remove-seeded-passkey":
                            var seeded = (await db.Set<IdentityUserPasskey<Guid>>().ToListAsync()).First(passkey => passkey.Data.Name == "Seeded passkey 1");
                            db.Remove(seeded);
                            await db.SaveChangesAsync();
                            break;
                        case "/seed-passkey":
                            await SeedPasskeyAsync(db, 1);
                            break;
                        default:
                            context.Response.StatusCode = StatusCodes.Status404NotFound;
                            return;
                    }

                    context.Response.StatusCode = StatusCodes.Status204NoContent;
                });
                next(app);
            };
        }
    }

    private sealed record LogEntry(string Category, int EventId, string Text);

    /// <summary>Every record the host writes, before any formatter or scrubber: message, state values and exception text.</summary>
    private sealed class CapturedLog : ILoggerProvider
    {
        private readonly ConcurrentQueue<LogEntry> _entries = new();

        public IReadOnlyList<LogEntry> Entries => [.. _entries];

        public ILogger CreateLogger(string categoryName) => new Writer(this, categoryName);

        public void Dispose()
        {
        }

        private sealed class Writer(CapturedLog log, string category) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            {
                var values = state is IEnumerable<KeyValuePair<string, object?>> pairs ? string.Join(' ', pairs.Select(pair => pair.Value)) : string.Empty;
                log._entries.Enqueue(new LogEntry(category, eventId.Id, $"{formatter(state, exception)} {values} {exception}"));
            }
        }
    }
}
