using System.Buffers.Binary;
using System.Security.Cryptography;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.WebUtilities;

namespace RoleRadar.Identity.Services;

/// <summary>
/// ASP.NET Core Data Protection for a short-lived, user-bound value (the passkey form handle, the re-enrolment candidate). The
/// protector is purpose-bound by Data Protection; the expiry and the user id travel inside the protected payload and are checked
/// against the injected <see cref="TimeProvider"/>, because <c>ITimeLimitedDataProtector</c> always reads the system clock and a
/// test could then never pass the limit. The payload is [expiry UTC ticks, 8 bytes][user id, 16 bytes][value].
/// </summary>
internal sealed class ExpiringProtector
{
    private const int HeaderLength = sizeof(long) + 16;

    private readonly IDataProtector _protector;
    private readonly TimeProvider _clock;
    private readonly TimeSpan _lifetime;

    public ExpiringProtector(IDataProtectionProvider provider, string purpose, TimeProvider clock, TimeSpan lifetime)
    {
        ArgumentNullException.ThrowIfNull(provider);
        ArgumentException.ThrowIfNullOrWhiteSpace(purpose);
        ArgumentNullException.ThrowIfNull(clock);
        _protector = provider.CreateProtector(purpose);
        _clock = clock;
        _lifetime = lifetime;
    }

    public string Protect(Guid userId, ReadOnlySpan<byte> value)
    {
        var buffer = new byte[HeaderLength + value.Length];
        BinaryPrimitives.WriteInt64BigEndian(buffer, (_clock.GetUtcNow() + _lifetime).UtcTicks);
        userId.TryWriteBytes(buffer.AsSpan(sizeof(long)), bigEndian: true, out _);
        value.CopyTo(buffer.AsSpan(HeaderLength));
        return WebEncoders.Base64UrlEncode(_protector.Protect(buffer));
    }

    /// <summary>False, with an empty value, for text that is missing, malformed, tampered, for another purpose or user, or expired.</summary>
    public bool TryUnprotect(Guid userId, string? text, out byte[] value)
    {
        value = [];
        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        byte[] plain;
        try
        {
            plain = _protector.Unprotect(WebEncoders.Base64UrlDecode(text));
        }
        catch (Exception ex) when (ex is FormatException or CryptographicException)
        {
            return false;
        }

        if (plain.Length < HeaderLength
            || BinaryPrimitives.ReadInt64BigEndian(plain) < _clock.GetUtcNow().UtcTicks
            || new Guid(plain.AsSpan(sizeof(long), 16), bigEndian: true) != userId)
        {
            return false;
        }

        value = plain[HeaderLength..];
        return true;
    }
}
