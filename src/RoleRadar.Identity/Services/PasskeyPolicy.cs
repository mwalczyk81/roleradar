using System.Buffers;
using System.Text;

namespace RoleRadar.Identity.Services;

/// <summary>
/// Feature 016 (data-model.md "Rules that live in our code"). The pure rules around passkeys, with no I/O: the cap, the name rules
/// and the last-working-method guard. The writes that must be atomic with these checks live in <see cref="PasskeyService"/>.
/// </summary>
public static class PasskeyPolicy
{
    /// <summary>At most 10 passkeys per user (FR-025).</summary>
    public const int MaxPasskeys = 10;

    /// <summary>A name is trimmed, 1 to 40 characters, with no control characters (FR-017).</summary>
    public const int MaxNameLength = 40;

    public static bool CanAdd(int currentCount) => currentCount < MaxPasskeys;

    /// <summary>
    /// Trims the name and checks it: 1 to <see cref="MaxNameLength"/> characters (Unicode scalar values), no control character, no
    /// unpaired surrogate. Markup is allowed as plain text; it is escaped where it is shown and is never used as a link, identifier
    /// or log value. On failure <paramref name="name"/> is empty.
    /// </summary>
    public static bool TryNormalizeName(string? input, out string name)
    {
        name = string.Empty;
        if (input is null)
        {
            return false;
        }

        var trimmed = input.Trim();
        if (trimmed.Length == 0)
        {
            return false;
        }

        var characters = 0;
        var remaining = trimmed.AsSpan();
        while (!remaining.IsEmpty)
        {
            if (Rune.DecodeFromUtf16(remaining, out var rune, out var consumed) != OperationStatus.Done || Rune.IsControl(rune))
            {
                return false;
            }

            characters++;
            if (characters > MaxNameLength)
            {
                return false;
            }

            remaining = remaining[consumed..];
        }

        name = trimmed;
        return true;
    }

    /// <summary>Each passkey is a working way to sign in; password plus authenticator counts only while an authenticator key exists (FR-019).</summary>
    public static int WorkingMethods(int passkeyCount, bool authenticatorEnrolled) =>
        passkeyCount + (authenticatorEnrolled ? 1 : 0);

    /// <summary>False when there is nothing to remove or when removing one passkey would leave no working sign-in method.</summary>
    public static bool CanRemove(int passkeyCount, bool authenticatorEnrolled) =>
        passkeyCount > 0 && WorkingMethods(passkeyCount - 1, authenticatorEnrolled) >= 1;
}
