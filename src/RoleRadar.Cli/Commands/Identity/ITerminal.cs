using System.Text;

namespace RoleRadar.Cli.Commands.Identity;

/// <summary>
/// Feature 016 (contracts/cli-recover-owner.md). The terminal a command that must be run by a person talks to, so a test can play the
/// person. <see cref="IsInteractive"/> is false when standard input is redirected.
/// </summary>
public interface ITerminal
{
    bool IsInteractive { get; }

    TextReader Input { get; }

    TextWriter Output { get; }

    TextWriter Diagnostics { get; }

    /// <summary>One line typed with nothing echoed, or null at end of input. For a password.</summary>
    string? ReadSecret();
}

/// <summary>The process console.</summary>
public sealed class ConsoleTerminal : ITerminal
{
    public bool IsInteractive => !Console.IsInputRedirected;

    public TextReader Input => Console.In;

    public TextWriter Output => Console.Out;

    public TextWriter Diagnostics => Console.Error;

    /// <summary>.NET has no line reader that hides input, so this reads key by key, as <c>backup</c> does for its passphrase.</summary>
    public string? ReadSecret()
    {
        var typed = new StringBuilder();
        while (true)
        {
            var key = Console.ReadKey(intercept: true);
            if (key.Key == ConsoleKey.Enter)
            {
                Console.WriteLine();
                return typed.ToString();
            }

            // Ctrl+Z (Windows) and Ctrl+D (elsewhere) end the input, which must not read as "keep the current password".
            if (key.Modifiers.HasFlag(ConsoleModifiers.Control) && key.Key is ConsoleKey.Z or ConsoleKey.D)
            {
                Console.WriteLine();
                return null;
            }

            if (key.Key == ConsoleKey.Backspace)
            {
                if (typed.Length > 0)
                {
                    typed.Length--;
                }
            }
            else if (!char.IsControl(key.KeyChar))
            {
                typed.Append(key.KeyChar);
            }
        }
    }
}
