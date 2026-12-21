using System.Data.Common;
using System.Security.Claims;
using Duende.IdentityServer.EntityFramework.Entities;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using RoleRadar.Identity.Data;
using RoleRadar.Identity.Services;
using Xunit;

namespace RoleRadar.Tests.Unit.Identity;

/// <summary>
/// Feature 016 (research R7 and R8, FR-022, T037). After any credential change ONE class ends the other sessions and keeps the current
/// one: it bumps the security stamp, deletes the owner's grants except the current session's, re-issues the current browser's cookie so
/// it survives the stamp change, and only then raises the single event. The real <c>UserManager</c> and <c>SignInManager</c> run over a
/// SQLite database; the authentication service is a fake that records the cookie sign-in, and a command interceptor records the SQL, so
/// the ORDER is observed. A null current session id (unknown) revokes every grant of the owner. Fictional data only.
/// </summary>
public sealed class CredentialChangeCoordinatorTests : IDisposable
{
    private const string SessionA = "SESSION-A-0123456789ABCDEF0123";
    private const string SessionB = "SESSION-B-0123456789ABCDEF0123";

    private readonly SqliteConnection _connection = new("Data Source=:memory:");
    private readonly List<string> _trace = [];
    private readonly List<LoggedEvent> _events = [];
    private readonly Trace _interceptor;
    private readonly IdentityAppDbContext _db;
    private readonly ServiceProvider _provider;
    private readonly FakeAuthentication _authentication;
    private readonly IdentityUser<Guid> _owner = new() { Id = Guid.CreateVersion7(), UserName = "coordinator.owner@example.test", NormalizedUserName = "COORDINATOR.OWNER@EXAMPLE.TEST" };
    private readonly Guid _other = Guid.CreateVersion7();

    public CredentialChangeCoordinatorTests()
    {
        _connection.Open();
        _interceptor = new Trace(_trace);
        _db = new IdentityAppDbContext(new DbContextOptionsBuilder<IdentityAppDbContext>().UseSqlite(_connection).AddInterceptors(_interceptor).Options);
        _db.Database.EnsureCreated();

        var properties = new AuthenticationProperties();
        properties.Items[RecentSignIn.MarkerKey] = "2026-12-09T10:00:00.0000000Z";
        _authentication = new FakeAuthentication(_trace, properties, _owner.Id);

        var services = new ServiceCollection();
        services.AddLogging(logging => logging.AddProvider(new CapturingLoggerProvider(_trace, _events)));
        services.AddSingleton(_db);
        services.AddSingleton<IAuthenticationService>(_authentication);
        services.AddHttpContextAccessor();
        services.AddAuthentication();
        services.AddIdentityCore<IdentityUser<Guid>>().AddEntityFrameworkStores<IdentityAppDbContext>().AddSignInManager();
        services.AddScoped<OwnerGrantRevocation>();
        services.AddScoped<CredentialChangeCoordinator>();
        _provider = services.BuildServiceProvider();
        // As in a request: SignInManager reads the HttpContext when it is constructed.
        _provider.GetRequiredService<IHttpContextAccessor>().HttpContext = new DefaultHttpContext { RequestServices = _provider };

        var users = _provider.GetRequiredService<UserManager<IdentityUser<Guid>>>();
        users.CreateAsync(_owner).GetAwaiter().GetResult();
        _db.PersistedGrants.AddRange(
            Grant("a-refresh", _owner.Id, SessionA),
            Grant("b-refresh", _owner.Id, SessionB),
            Grant("no-session", _owner.Id, null),
            Grant("other-subject", _other, SessionA));
        _db.SaveChanges();
        _db.ChangeTracker.Clear();
        _trace.Clear();
    }

    public void Dispose()
    {
        _provider.Dispose();
        _db.Dispose();
        _connection.Dispose();
    }

    [Fact]
    public async Task CompleteAsync_RunsStamp_ThenGrants_ThenCookieRefresh_ThenTheEvent_InThatOrder()
    {
        await Coordinator().CompleteAsync(await OwnerAsync(), CredentialChange.PasswordChanged, SessionA);

        var observed = _trace.Where(entry => entry is "stamp" or "revoke" or "refresh" || entry.StartsWith("event:", StringComparison.Ordinal)).ToArray();
        Assert.True(observed.SequenceEqual(["stamp", "revoke", "refresh", "event:5011"]), "Observed order: " + string.Join(", ", observed) + " | full trace: " + string.Join(", ", _trace));
    }

    [Fact]
    public async Task TheSecurityStamp_Changes()
    {
        var before = (await OwnerAsync()).SecurityStamp;

        await Coordinator().CompleteAsync(await OwnerAsync(), CredentialChange.PasskeyRenamed, SessionA);

        _db.ChangeTracker.Clear();
        Assert.NotEqual(before, (await _db.Users.AsNoTracking().SingleAsync(u => u.Id == _owner.Id)).SecurityStamp);
    }

    [Fact]
    public async Task WithACurrentSession_ItsGrantsStay_AndTheOthersAndTheOneWithNoSessionGo()
    {
        await Coordinator().CompleteAsync(await OwnerAsync(), CredentialChange.PasskeyAdded, SessionA);

        Assert.Equal(["a-refresh", "other-subject"], await KeysAsync());
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public async Task WithNoCurrentSession_EveryGrantOfTheOwnerGoes_AndOtherSubjectsStay(string? unknown)
    {
        await Coordinator().CompleteAsync(await OwnerAsync(), CredentialChange.PasswordChanged, unknown);

        Assert.Equal(["other-subject"], await KeysAsync());
    }

    [Fact]
    public async Task TheCurrentBrowsersCookie_IsReissuedWithTheExistingPropertiesIncludingTheSignInMarker()
    {
        await Coordinator().CompleteAsync(await OwnerAsync(), CredentialChange.PasskeyRemoved, SessionA);

        var reissued = Assert.Single(_authentication.SignIns);
        Assert.Equal("2026-12-09T10:00:00.0000000Z", reissued.Items[RecentSignIn.MarkerKey]);
    }

    [Theory]
    [InlineData(CredentialChange.PasskeyAdded, 5007, "PasskeyAdded")]
    [InlineData(CredentialChange.PasskeyRenamed, 5009, "PasskeyRenamed")]
    [InlineData(CredentialChange.PasskeyRemoved, 5010, "PasskeyRemoved")]
    [InlineData(CredentialChange.PasswordChanged, 5011, "PasswordChanged")]
    [InlineData(CredentialChange.AuthenticatorReenrolled, 5012, "AuthenticatorReenrolled")]
    public async Task EachChange_RaisesExactlyOneEvent_WithTheSubjectOnly(CredentialChange change, int id, string name)
    {
        await Coordinator().CompleteAsync(await OwnerAsync(), change, SessionA);

        var raised = Assert.Single(_events);
        Assert.Equal(id, raised.Id);
        Assert.Equal(name, raised.Name);
        Assert.Equal(["subject"], raised.Properties.Keys.Where(key => key != "{OriginalFormat}").ToArray());
        Assert.Equal(_owner.Id.ToString("D"), raised.Properties["subject"]);
    }

    [Fact]
    public async Task AFailedStep_RaisesNoSuccessEvent()
    {
        _interceptor.FailOn = "DELETE FROM \"PersistedGrants\"";

        await Assert.ThrowsAnyAsync<Exception>(async () => await Coordinator().CompleteAsync(await OwnerAsync(), CredentialChange.PasswordChanged, SessionA));

        Assert.Empty(_events);
        Assert.DoesNotContain("refresh", _trace); // the cookie is not re-issued when the grants could not be revoked
    }

    [Fact]
    public void RefreshSignInAsync_IsCalledOnlyByTheCoordinator_AndPasskeySignInAsyncNowhere()
    {
        var src = Path.Combine(FindRepoRoot(), "src");
        var callers = new List<string>();
        var passkeyCallers = new List<string>();
        foreach (var file in Directory.EnumerateFiles(src, "*.cs", SearchOption.AllDirectories))
        {
            var normalized = file.Replace('\\', '/');
            if (normalized.Contains("/bin/", StringComparison.Ordinal) || normalized.Contains("/obj/", StringComparison.Ordinal))
            {
                continue;
            }

            foreach (var line in File.ReadLines(file))
            {
                var code = line.TrimStart();
                if (code.StartsWith("//", StringComparison.Ordinal) || code.StartsWith('*') || code.StartsWith("/*", StringComparison.Ordinal))
                {
                    continue;
                }

                if (code.Contains("RefreshSignInAsync(", StringComparison.Ordinal))
                {
                    callers.Add(Path.GetFileName(file));
                }

                if (code.Contains("PasskeySignInAsync(", StringComparison.Ordinal))
                {
                    passkeyCallers.Add(Path.GetFileName(file));
                }
            }
        }

        Assert.Equal(["CredentialChangeCoordinator.cs"], callers.Distinct().ToArray());
        Assert.Empty(passkeyCallers);
    }

    private CredentialChangeCoordinator Coordinator() => _provider.GetRequiredService<CredentialChangeCoordinator>();

    private async Task<IdentityUser<Guid>> OwnerAsync()
    {
        // As a page does: the user comes from the same context the coordinator's stores use.
        return await _provider.GetRequiredService<UserManager<IdentityUser<Guid>>>().FindByIdAsync(_owner.Id.ToString("D")) ?? throw new InvalidOperationException();
    }

    private async Task<string[]> KeysAsync()
    {
        _db.ChangeTracker.Clear();
        return await _db.PersistedGrants.AsNoTracking().OrderBy(grant => grant.Key).Select(grant => grant.Key).ToArrayAsync();
    }

    private static PersistedGrant Grant(string key, Guid subject, string? sessionId) => new()
    {
        Key = key,
        Type = "refresh_token",
        SubjectId = subject.ToString("D"),
        SessionId = sessionId,
        ClientId = "roleradar-web",
        CreationTime = new DateTime(2026, 12, 9, 9, 0, 0, DateTimeKind.Utc),
        Data = "fictional",
    };

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "RoleRadar.sln")))
        {
            dir = dir.Parent;
        }

        return dir?.FullName ?? throw new InvalidOperationException("Could not locate RoleRadar.sln.");
    }

    private sealed record LoggedEvent(int Id, string? Name, Dictionary<string, object?> Properties);

    private sealed class Trace(List<string> trace) : DbCommandInterceptor
    {
        public string? FailOn { get; set; }

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(DbCommand command, CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            Record(command);
            return base.NonQueryExecutingAsync(command, eventData, result, cancellationToken);
        }

        public override InterceptionResult<int> NonQueryExecuting(DbCommand command, CommandEventData eventData, InterceptionResult<int> result)
        {
            Record(command);
            return base.NonQueryExecuting(command, eventData, result);
        }

        // EF's SQLite provider runs an UPDATE with RETURNING as a reader, not as a non-query.
        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            Record(command);
            return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
        }

        public override InterceptionResult<DbDataReader> ReaderExecuting(DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result)
        {
            Record(command);
            return base.ReaderExecuting(command, eventData, result);
        }

        private void Record(DbCommand command)
        {
            var text = command.CommandText;
            if (FailOn is not null && text.Contains(FailOn, StringComparison.Ordinal))
            {
                throw new InvalidOperationException("Injected failure.");
            }

            if (text.Contains("UPDATE \"AspNetUsers\"", StringComparison.Ordinal) && text.Contains("SecurityStamp", StringComparison.Ordinal))
            {
                trace.Add("stamp");
            }
            else if (text.Contains("DELETE FROM \"PersistedGrants\"", StringComparison.Ordinal))
            {
                trace.Add("revoke");
            }
        }
    }

    private sealed class FakeAuthentication(List<string> trace, AuthenticationProperties properties, Guid userId) : IAuthenticationService
    {
        public List<AuthenticationProperties> SignIns { get; } = [];

        public Task<AuthenticateResult> AuthenticateAsync(HttpContext context, string? scheme)
        {
            trace.Add("authenticate:" + scheme);
            return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(
                new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, userId.ToString("D")), new Claim(ClaimTypes.AuthenticationMethod, "pwd")], "test")),
                properties,
                scheme ?? IdentityConstants.ApplicationScheme)));
        }

        public Task SignInAsync(HttpContext context, string? scheme, ClaimsPrincipal principal, AuthenticationProperties? signInProperties)
        {
            trace.Add("refresh");
            SignIns.Add(signInProperties ?? new AuthenticationProperties());
            return Task.CompletedTask;
        }

        public Task ChallengeAsync(HttpContext context, string? scheme, AuthenticationProperties? properties) => throw new NotSupportedException();

        public Task ForbidAsync(HttpContext context, string? scheme, AuthenticationProperties? properties) => throw new NotSupportedException();

        public Task SignOutAsync(HttpContext context, string? scheme, AuthenticationProperties? properties) => throw new NotSupportedException();
    }

    private sealed class CapturingLoggerProvider(List<string> trace, List<LoggedEvent> events) : ILoggerProvider
    {
        public ILogger CreateLogger(string categoryName) => new Capture(trace, events);

        public void Dispose()
        {
        }

        private sealed class Capture(List<string> trace, List<LoggedEvent> events) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            {
                if (eventId.Id is < 5005 or > 5014)
                {
                    return;
                }

                var properties = new Dictionary<string, object?>(StringComparer.Ordinal);
                if (state is IEnumerable<KeyValuePair<string, object?>> pairs)
                {
                    foreach (var pair in pairs)
                    {
                        properties[pair.Key] = pair.Value;
                    }
                }

                trace.Add($"event:{eventId.Id}");
                events.Add(new LoggedEvent(eventId.Id, eventId.Name, properties));
            }
        }
    }
}
