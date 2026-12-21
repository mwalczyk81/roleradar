using System.CommandLine;
using System.Diagnostics;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Identity;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using OtpNet;
using RoleRadar.Cli.Commands.Identity;
using RoleRadar.Identity.Configuration;
using RoleRadar.Identity.Data;
using RoleRadar.Identity.Services;
using Xunit;

namespace RoleRadar.Tests.Integration.Cli;

/// <summary>
/// Feature 016 (contracts/cli-recover-owner.md steps 1 to 7, FR-028 to FR-031, T066). The real <c>identity</c> command tree with a fake
/// terminal over a throwaway SQLite file. Nothing is written before the confirmation, an acceptable password (or none) and a good code. The developer's identity database
/// is never touched: every path is a new temporary directory.
/// </summary>
[Trait("Lane", "default")]
public sealed partial class OwnerRecoveryCommandTests : IDisposable
{
    private const string Username = "fictional-owner";
    private const string Token = "RECOVER-OWNER-ACCESS";
    private const string KeepPassword = "";
    private const string OldPassword = "Fictional-Password-1!"; // gitleaks:allow
    private const string NewPassword = "Fictional-Newer-Pw-7#"; // gitleaks:allow

    private readonly string _directory = Directory.CreateTempSubdirectory("rrtest-recovery-").FullName;

    private string DatabasePath => Path.Combine(_directory, "identity.db");

    [GeneratedRegex(@"Base32 Secret:\s+([A-Z2-7]+)")]
    private static partial Regex PrintedSecret();

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try
        {
            Directory.Delete(_directory, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    [Fact]
    public async Task WithoutAnInteractiveTerminal_ItIsRefused_BeforeTheDatabaseIsEvenOpened()
    {
        var terminal = new FakeTerminal(interactive: false, Token);

        var exitCode = await RunAsync(terminal);

        Assert.Equal(1, exitCode);
        Assert.Equal("Recovery refused: this command needs an interactive terminal.", terminal.ErrorText.Trim());
        Assert.Empty(terminal.OutText);
        Assert.False(File.Exists(DatabasePath), "The refusal comes before MigrateAsync, so no database file appears.");
    }

    [Fact]
    public async Task TheBuiltCli_WithRedirectedInput_IsRefused_AndCreatesNoDatabase()
    {
        var start = new ProcessStartInfo("dotnet")
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            WorkingDirectory = _directory,
        };
        start.ArgumentList.Add(Path.Combine(AppContext.BaseDirectory, "RoleRadar.Cli.dll"));
        start.ArgumentList.Add("identity");
        start.ArgumentList.Add("recover-owner");
        start.Environment["ROLERADAR_IDENTITY_DB"] = $"Data Source={DatabasePath}";
        start.Environment["ROLERADAR_MONGO_CONNECTION_STRING"] = "mongodb://127.0.0.1:1"; // never contacted by this command

        using var process = Process.Start(start)!;
        await process.StandardInput.WriteLineAsync(Token);
        process.StandardInput.Close();
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await process.WaitForExitAsync(timeout.Token);

        Assert.Equal(1, process.ExitCode);
        Assert.Contains("Recovery refused: this command needs an interactive terminal.", await error, StringComparison.Ordinal);
        Assert.DoesNotContain("Base32", await output, StringComparison.Ordinal);
        Assert.False(File.Exists(DatabasePath));
    }

    [Fact]
    public async Task WithNoOwner_ItSaysToUseCreateOwner()
    {
        var terminal = new FakeTerminal(interactive: true, Token);

        var exitCode = await RunAsync(terminal);

        Assert.Equal(1, exitCode);
        Assert.Equal("No owner account exists. Use identity create-owner.", terminal.ErrorText.Trim());
        Assert.DoesNotContain("Base32", terminal.OutText, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("")]
    [InlineData("yes")]
    [InlineData("recover-owner-access")]
    [InlineData(" RECOVER-OWNER-ACCESS")]
    [InlineData(null)] // end of input
    public async Task AnythingButTheExactConfirmation_CancelsWithNothingChanged(string? typed)
    {
        await SeedOwnerAsync();
        var before = await StateAsync();
        var terminal = typed is null ? new FakeTerminal(interactive: true) : new FakeTerminal(interactive: true, typed);

        var exitCode = await RunAsync(terminal);

        Assert.Equal(1, exitCode);
        Assert.Equal("Recovery cancelled. Nothing was changed.", terminal.ErrorText.Trim());
        Assert.DoesNotContain("Base32", terminal.OutText, StringComparison.Ordinal);
        Assert.Equal(before, await StateAsync());
    }

    [Theory]
    [InlineData("")]
    [InlineData("12")]
    [InlineData("abcdef")]
    [InlineData(null)] // end of input
    public async Task AWrongOrMissingCode_ChangesNothing(string? typed)
    {
        await SeedOwnerAsync();
        var before = await StateAsync();
        var terminal = typed is null ? new FakeTerminal(interactive: true, Token, KeepPassword) : new FakeTerminal(interactive: true, Token, KeepPassword, typed);

        var exitCode = await RunAsync(terminal);

        Assert.Equal(1, exitCode);
        Assert.Equal("Invalid code. Nothing was changed.", terminal.ErrorText.Trim());
        Assert.Matches(PrintedSecret(), terminal.OutText);
        Assert.Equal(before, await StateAsync());
    }

    [Fact]
    public async Task BeforeAsking_ItSaysWhatWillHappen()
    {
        await SeedOwnerAsync(passkeys: 2);
        var terminal = new FakeTerminal(interactive: true, "no");

        await RunAsync(terminal);

        Assert.Contains("2 passkeys will be removed", terminal.OutText, StringComparison.Ordinal);
        Assert.Contains("authenticator key will be replaced", terminal.OutText, StringComparison.Ordinal);
        Assert.Contains("sessions", terminal.OutText, StringComparison.Ordinal);
        Assert.Contains($"Type {Token} to continue:", terminal.OutText, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AConfirmedRecoveryWithAGoodCode_Succeeds_PrintsTheNewSecretOnce_AndNothingElseSecret()
    {
        var oldKey = await SeedOwnerAsync(passkeys: 1);
        var log = new CapturingProvider();
        var terminal = new FakeTerminal(interactive: true, Token, KeepPassword);
        terminal.NextLine = () => CodeOf(PrintedSecret().Match(terminal.OutText).Groups[1].Value);

        var exitCode = await RunAsync(terminal, log);

        Assert.Equal(0, exitCode);
        Assert.Empty(terminal.ErrorText);
        var output = terminal.OutText;
        var key = Assert.Single(PrintedSecret().Matches(output)).Groups[1].Value;
        Assert.NotEqual(oldKey, key);
        Assert.Single(Regex.Matches(output, "otpauth://totp/"));
        Assert.Contains("Recovery complete.", output, StringComparison.Ordinal);
        Assert.Contains("10 minutes", output, StringComparison.Ordinal);
        Assert.DoesNotContain(Username, output, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(oldKey, output, StringComparison.Ordinal);
        Assert.DoesNotContain(Convert.ToHexString(CredentialId(1)), output, StringComparison.OrdinalIgnoreCase);
        var after = await StateAsync();
        Assert.Equal(key, after.AuthenticatorKey);
        Assert.Equal(0, after.Passkeys);
        Assert.Single(log.Entries, entry => entry.EventId == 5014);
        Assert.DoesNotContain(log.Entries, entry => entry.Message.Contains(key, StringComparison.Ordinal) || entry.Message.Contains(Username, StringComparison.Ordinal));
        Assert.DoesNotContain("OwnerAccessRecovered", output, StringComparison.Ordinal); // the event goes to the log (stderr), not stdout
    }

    [Fact]
    public async Task StoppingAtTheCodePrompt_LeavesTheAccountExactlyAsItWas()
    {
        await SeedOwnerAsync(passkeys: 1);
        var before = await StateAsync();
        var terminal = new FakeTerminal(interactive: true, Token, KeepPassword) { NextLine = () => throw new OperationCanceledException() };

        await Record.ExceptionAsync(() => RunAsync(terminal));

        Assert.Matches(PrintedSecret(), terminal.OutText); // it got as far as the code prompt
        Assert.Equal(before, await StateAsync());
    }

    [Fact]
    public async Task ANewPassword_IsAskedTwiceWithoutEcho_AfterTheConfirmationAndBeforeTheCode_AndReplacesTheOldOne()
    {
        await SeedOwnerAsync();
        var log = new CapturingProvider();
        var terminal = new FakeTerminal(interactive: true, Token, NewPassword, NewPassword);
        terminal.NextLine = () => CodeOf(PrintedSecret().Match(terminal.OutText).Groups[1].Value);

        var exitCode = await RunAsync(terminal, log);

        Assert.Equal(0, exitCode);
        Assert.Equal([NewPassword, NewPassword], terminal.ReadWithoutEcho);
        var output = terminal.OutText;
        var positions = new[] { $"Type {Token} to continue:", "New password", "Confirm new password:", "Base32 Secret:", "Enter the 6-digit verification code" }
            .Select(text => output.IndexOf(text, StringComparison.Ordinal))
            .ToArray();
        Assert.DoesNotContain(-1, positions);
        Assert.Equal(positions.Order(), positions);
        Assert.Contains("The password was changed.", output, StringComparison.Ordinal);
        Assert.True(await PasswordIsAsync(NewPassword));
        Assert.False(await PasswordIsAsync(OldPassword));
        Assert.DoesNotContain(NewPassword, output, StringComparison.Ordinal);
        Assert.DoesNotContain(NewPassword, terminal.ErrorText, StringComparison.Ordinal);
        Assert.NotEmpty(log.Entries);
        Assert.DoesNotContain(log.Entries, entry => entry.Message.Contains(NewPassword, StringComparison.Ordinal));
        Assert.Single(log.Entries, entry => entry.EventId == 5014);
    }

    [Fact]
    public async Task AnEmptyFirstEntry_KeepsTheCurrentPassword_AndAsksNothingMoreAboutIt()
    {
        await SeedOwnerAsync();
        var before = await StateAsync();
        var terminal = new FakeTerminal(interactive: true, Token, KeepPassword);
        terminal.NextLine = () => CodeOf(PrintedSecret().Match(terminal.OutText).Groups[1].Value);

        var exitCode = await RunAsync(terminal);

        Assert.Equal(0, exitCode);
        Assert.Equal([KeepPassword], terminal.ReadWithoutEcho);
        Assert.DoesNotContain("Confirm new password:", terminal.OutText, StringComparison.Ordinal);
        Assert.Contains("The password was not changed.", terminal.OutText, StringComparison.Ordinal);
        Assert.Equal(before.PasswordHash, (await StateAsync()).PasswordHash);
        Assert.True(await PasswordIsAsync(OldPassword));
    }

    [Fact]
    public async Task PasswordsThatDoNotMatch_ChangeNothing()
    {
        await SeedOwnerAsync(passkeys: 1);
        var before = await StateAsync();
        var terminal = new FakeTerminal(interactive: true, Token, NewPassword, NewPassword + "x");

        var exitCode = await RunAsync(terminal);

        Assert.Equal(1, exitCode);
        Assert.Equal("The new passwords do not match. Nothing was changed.", terminal.ErrorText.Trim());
        Assert.DoesNotContain("Base32", terminal.OutText, StringComparison.Ordinal);
        Assert.DoesNotContain(NewPassword, terminal.OutText + terminal.ErrorText, StringComparison.Ordinal);
        Assert.Equal(before, await StateAsync());
    }

    [Theory]
    [InlineData("Ab1!xyz", "at least 8 characters")]
    [InlineData("all-lowercase-1!", "uppercase")]
    [InlineData("ALL-UPPERCASE-1!", "lowercase")]
    [InlineData("No-Digits-Here!", "digit")]
    [InlineData("NoSymbolsHere123", "non alphanumeric")]
    public async Task APasswordThatBreaksARule_SaysWhy_AndChangesNothing(string password, string why)
    {
        await SeedOwnerAsync(passkeys: 1);
        var before = await StateAsync();
        var terminal = new FakeTerminal(interactive: true, Token, password, password);

        var exitCode = await RunAsync(terminal);

        Assert.Equal(1, exitCode);
        Assert.Contains(why, terminal.ErrorText, StringComparison.Ordinal);
        Assert.EndsWith("Nothing was changed.", terminal.ErrorText.Trim(), StringComparison.Ordinal);
        Assert.DoesNotContain("Base32", terminal.OutText, StringComparison.Ordinal);
        Assert.DoesNotContain(password, terminal.OutText + terminal.ErrorText, StringComparison.Ordinal);
        Assert.Equal(before, await StateAsync());
    }

    [Theory]
    [InlineData(false)] // at the first entry
    [InlineData(true)] // at the confirmation
    public async Task EndOfInputAtAPasswordPrompt_CancelsWithNothingChanged(bool afterTheFirstEntry)
    {
        await SeedOwnerAsync();
        var before = await StateAsync();
        var terminal = afterTheFirstEntry ? new FakeTerminal(interactive: true, Token, NewPassword) : new FakeTerminal(interactive: true, Token);

        var exitCode = await RunAsync(terminal);

        Assert.Equal(1, exitCode);
        Assert.Equal("Recovery cancelled. Nothing was changed.", terminal.ErrorText.Trim());
        Assert.DoesNotContain("Base32", terminal.OutText, StringComparison.Ordinal);
        Assert.Equal(before, await StateAsync());
    }

    [Fact]
    public async Task AWrongCodeAfterANewPassword_LeavesTheOldPassword()
    {
        await SeedOwnerAsync();
        var before = await StateAsync();
        var terminal = new FakeTerminal(interactive: true, Token, NewPassword, NewPassword, "12");

        var exitCode = await RunAsync(terminal);

        Assert.Equal(1, exitCode);
        Assert.Equal("Invalid code. Nothing was changed.", terminal.ErrorText.Trim());
        Assert.Equal(before, await StateAsync());
        Assert.True(await PasswordIsAsync(OldPassword));
    }

    [Fact]
    public void TheCommand_HasNoOptionThatCouldSkipTheTerminal_OrCarryAPassword()
    {
        using var services = Services(new FakeTerminal(interactive: false), log: null);

        var command = Assert.Single(IdentityCommand.Create(services).Subcommands, c => c.Name == "recover-owner");

        Assert.Empty(command.Options);
        Assert.Empty(command.Arguments);
    }

    private async Task<int> RunAsync(FakeTerminal terminal, CapturingProvider? log = null)
    {
        await using var services = Services(terminal, log);
        var root = new RootCommand { IdentityCommand.Create(services) };
        var configuration = new InvocationConfiguration { EnableDefaultExceptionHandler = false };
        return await root.Parse(["identity", "recover-owner"]).InvokeAsync(configuration);
    }

    private ServiceProvider Services(ITerminal terminal, CapturingProvider? log)
    {
        var services = new ServiceCollection();
        services.AddLogging(logging =>
        {
            logging.SetMinimumLevel(LogLevel.Trace);
            if (log is not null)
            {
                logging.AddProvider(log);
            }
        });
        services.AddDbContext<IdentityAppDbContext>(options => options.UseSqlite($"Data Source={DatabasePath}"));
        services.AddIdentityStoreOptions();
        services.AddSingleton(terminal);
        return services.BuildServiceProvider();
    }

    private static byte[] CredentialId(byte number) => [0x5C, number, 0x21, 0x43, 0x65, 0x87];

    private static string CodeOf(string base32Key) => new Totp(Base32Encoding.ToBytes(base32Key)).ComputeTotp(DateTime.UtcNow);

    private async Task<string> SeedOwnerAsync(int passkeys = 0)
    {
        await using var services = Services(new FakeTerminal(interactive: false), log: null);
        using var scope = services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<IdentityAppDbContext>();
        await db.Database.MigrateAsync();
        var owner = await OwnerProvisioningService.Create(db).ProvisionOwnerAsync(Username, OldPassword);
        for (byte number = 1; number <= passkeys; number++)
        {
            db.Set<IdentityUserPasskey<Guid>>().Add(new IdentityUserPasskey<Guid>
            {
                UserId = owner.UserId,
                CredentialId = CredentialId(number),
                Data = new IdentityPasskeyData
                {
                    Name = $"Fictional key {number}",
                    PublicKey = [1, 2, 3],
                    CreatedAt = DateTimeOffset.UtcNow,
                    Transports = ["internal"],
                    IsUserVerified = true,
                    AttestationObject = [4],
                    ClientDataJson = [5],
                },
            });
        }

        await db.SaveChangesAsync();
        return owner.AuthenticatorKey;
    }

    private async Task<bool> PasswordIsAsync(string password)
    {
        await using var services = Services(new FakeTerminal(interactive: false), log: null);
        using var scope = services.CreateScope();
        var user = await scope.ServiceProvider.GetRequiredService<IdentityAppDbContext>().Users.AsNoTracking().SingleAsync();
        return new PasswordHasher<IdentityUser<Guid>>().VerifyHashedPassword(user, user.PasswordHash!, password) != PasswordVerificationResult.Failed;
    }

    private sealed record AccountState(string AuthenticatorKey, string SecurityStamp, string PasswordHash, int Passkeys, int Tokens, int UsedCodes);

    private async Task<AccountState> StateAsync()
    {
        await using var services = Services(new FakeTerminal(interactive: false), log: null);
        using var scope = services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<IdentityAppDbContext>();
        return new AccountState(
            (await db.UserTokens.AsNoTracking().SingleAsync(t => t.Name == "AuthenticatorKey")).Value!,
            (await db.Users.AsNoTracking().SingleAsync()).SecurityStamp!,
            (await db.Users.AsNoTracking().SingleAsync()).PasswordHash!,
            await db.Set<IdentityUserPasskey<Guid>>().CountAsync(),
            await db.UserTokens.CountAsync(),
            await db.UsedAuthenticatorCodes.CountAsync());
    }

    /// <summary>Hands the scripted lines to the command, then <see cref="NextLine"/> (computed when asked), then end of input.</summary>
#pragma warning disable CA1001 // A StringWriter holds no unmanaged resource.
    private sealed class FakeTerminal : ITerminal
    {
        private readonly Queue<string> _lines;
        private readonly StringWriter _out = new();
        private readonly StringWriter _error = new();

        public FakeTerminal(bool interactive, params string[] lines)
        {
            IsInteractive = interactive;
            _lines = new Queue<string>(lines);
            Input = new ScriptedReader(this);
        }

        public bool IsInteractive { get; }

        public TextReader Input { get; }

        public TextWriter Output => _out;

        public TextWriter Diagnostics => _error;

        public string OutText => _out.ToString();

        public string ErrorText => _error.ToString();

        public Func<string>? NextLine { get; set; }

        /// <summary>The lines the command asked for with no echo.</summary>
        public List<string> ReadWithoutEcho { get; } = [];

        public string? ReadSecret()
        {
            var line = Input.ReadLine();
            if (line is not null)
            {
                ReadWithoutEcho.Add(line);
            }

            return line;
        }

        private sealed class ScriptedReader(FakeTerminal terminal) : TextReader
        {
            public override string? ReadLine()
            {
                if (terminal._lines.TryDequeue(out var line))
                {
                    return line;
                }

                var next = terminal.NextLine;
                terminal.NextLine = null;
                return next?.Invoke();
            }
        }
    }
#pragma warning restore CA1001

    private sealed class CapturingProvider : ILoggerProvider, ILogger
    {
        public List<(int EventId, string Message)> Entries { get; } = [];

        public ILogger CreateLogger(string categoryName) => this;

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            lock (Entries)
            {
                Entries.Add((eventId.Id, formatter(state, exception)));
            }
        }

        public void Dispose()
        {
        }
    }
}
