using System.CommandLine;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using RoleRadar.Identity.Data;
using RoleRadar.Identity.Services;

namespace RoleRadar.Cli.Commands.Identity;

/// <summary>
/// Feature 016 (contracts/cli-recover-owner.md). <c>identity recover-owner</c>: at an interactive terminal the owner types a
/// confirmation, a new password if they want one, and a code from the new key. There is no option that skips the confirmation or the
/// code, or carries a password. The rules are <see cref="OwnerRecoveryService"/>'s.
/// </summary>
public static class RecoverOwnerCommand
{
    public const string ConfirmationToken = "RECOVER-OWNER-ACCESS";

    public static Command Create(IServiceProvider services)
    {
        var command = new Command("recover-owner", "Replace the authenticator and remove every passkey when all of them are lost. Needs an interactive terminal.");

        command.SetAction(async (_, cancellationToken) =>
            await RunAsync(services, services.GetService<ITerminal>() ?? new ConsoleTerminal(), cancellationToken));

        return command;
    }

    private static async Task<int> RunAsync(IServiceProvider services, ITerminal terminal, CancellationToken cancellationToken)
    {
        // 1. A person at a terminal, checked before the database is opened.
        if (!terminal.IsInteractive)
        {
            return Fail(terminal, "Recovery refused: this command needs an interactive terminal.");
        }

        // 2. The owner.
        using var scope = services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<IdentityAppDbContext>();
        await db.Database.MigrateAsync(cancellationToken);
        var recovery = new OwnerRecoveryService(db, TimeProvider.System, scope.ServiceProvider.GetRequiredService<ILogger<OwnerRecoveryService>>());
        if (await recovery.FindOwnerAsync(cancellationToken) is not { } ownerId)
        {
            return Fail(terminal, "No owner account exists. Use identity create-owner.");
        }

        // 3. What will happen, and the confirmation.
        var passkeys = await recovery.CountPasskeysAsync(ownerId, cancellationToken);
        var output = terminal.Output;
        output.WriteLine("This recovers access to the owner account:");
        output.WriteLine(passkeys == 1 ? "  - 1 passkey will be removed." : $"  - {passkeys} passkeys will be removed.");
        output.WriteLine("  - The authenticator key will be replaced.");
        output.WriteLine("  - All sessions and refresh tokens will end.");
        output.WriteLine("You can also set a new password.");
        output.Write($"Type {ConfirmationToken} to continue: ");
        if (!string.Equals(terminal.Input.ReadLine(), ConfirmationToken, StringComparison.Ordinal))
        {
            return Fail(terminal, "Recovery cancelled. Nothing was changed.");
        }

        // 4. A new password, or none. Judged before the key is shown, so a refused password costs no enrolment. Still nothing written.
        output.Write("New password (leave empty to keep the current one): ");
        if (terminal.ReadSecret() is not { } typed)
        {
            return Fail(terminal, "Recovery cancelled. Nothing was changed.");
        }

        string? newPassword = null;
        if (typed.Length > 0)
        {
            output.Write("Confirm new password: ");
            if (terminal.ReadSecret() is not { } confirmation)
            {
                return Fail(terminal, "Recovery cancelled. Nothing was changed.");
            }

            if (!string.Equals(typed, confirmation, StringComparison.Ordinal))
            {
                return Fail(terminal, "The new passwords do not match. Nothing was changed.");
            }

            var errors = await recovery.CheckPasswordAsync(ownerId, typed, cancellationToken);
            if (errors.Count > 0)
            {
                foreach (var error in errors)
                {
                    terminal.Diagnostics.WriteLine(error);
                }

                return Fail(terminal, "Nothing was changed.");
            }

            newPassword = typed;
        }

        // 5. The new key, shown once, and a code that proves the owner has it. Still nothing written.
        var candidate = recovery.NewCandidate();
        output.WriteLine();
        output.WriteLine($"Base32 Secret:  {candidate.Key}");
        output.WriteLine($"OtpAuth URI:    {candidate.EnrolmentUri}");
        output.WriteLine("Enter the Base32 secret into your authenticator app.");
        output.WriteLine("This secret is displayed ONCE and is NOT saved in any log or configuration file.");
        output.Write("Enter the 6-digit verification code from your authenticator: ");
        var code = terminal.Input.ReadLine()?.Trim();

        // 6. One transaction, only after the code is verified.
        if (!await recovery.RecoverAsync(ownerId, candidate.Key, code, newPassword, cancellationToken))
        {
            return Fail(terminal, "Invalid code. Nothing was changed.");
        }

        // 7. Done. The service logged the event.
        output.WriteLine();
        output.WriteLine("Recovery complete.");
        output.WriteLine(newPassword is null ? "The password was not changed." : "The password was changed.");
        output.WriteLine("All sessions have ended. Access tokens already issued run out within about 10 minutes, and the web app signs in again.");
        output.WriteLine("You can add a passkey from the account area.");
        return 0;
    }

    private static int Fail(ITerminal terminal, string message)
    {
        terminal.Diagnostics.WriteLine(message);
        return 1;
    }
}
