using Microsoft.AspNetCore.Identity;

namespace RoleRadar.Identity.Services;

/// <summary>
/// Feature 016 (contracts/configuration.md, research R2, FR-011, FR-032). Derives the WebAuthn relying party id and the one allowed
/// origin from the configured issuer address. Nothing is hard-coded. A relying party must be a domain name, so an IP literal (or an
/// issuer that is not an http or https address) makes passkeys unavailable. The comparison is exact on scheme, host (ignoring case)
/// and port. With no issuer configured the platform infers the relying party from the request host and its own origin check applies.
/// </summary>
public sealed class PasskeyEnvironment
{
    private readonly Uri? _issuer;

    public PasskeyEnvironment(string? issuerUri)
    {
        if (string.IsNullOrWhiteSpace(issuerUri))
        {
            IsIssuerConfigured = false;
            IsAvailable = true;
            return;
        }

        IsIssuerConfigured = true;
        if (Uri.TryCreate(issuerUri.Trim(), UriKind.Absolute, out var uri)
            && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps)
            && uri.HostNameType == UriHostNameType.Dns)
        {
            _issuer = uri;
            ServerDomain = uri.Host.ToLowerInvariant();
            IsAvailable = true;
        }
    }

    /// <summary>True when an issuer address was configured.</summary>
    public bool IsIssuerConfigured { get; }

    /// <summary>True when passkeys can work for this issuer. With no issuer, true; see <see cref="IsAvailableForRequestHost"/>.</summary>
    public bool IsAvailable { get; }

    /// <summary>The relying party id: the issuer's host name. Null when no issuer is configured or when passkeys are unavailable.</summary>
    public string? ServerDomain { get; }

    /// <summary>With an issuer, <see cref="IsAvailable"/>. With none, false when the request host is an IP literal (no relying party can exist there).</summary>
    public bool IsAvailableForRequestHost(string? requestHost)
    {
        if (IsIssuerConfigured)
        {
            return IsAvailable;
        }

        return string.IsNullOrWhiteSpace(requestHost)
            || !Uri.TryCreate("http://" + requestHost.Trim(), UriKind.Absolute, out var host)
            || host.HostNameType == UriHostNameType.Dns;
    }

    /// <summary>
    /// Accepts only the issuer's own origin and never a cross-origin request. Rejects everything when passkeys are unavailable or no
    /// issuer is configured (in that case it is not installed, see <see cref="Configure"/>).
    /// </summary>
    public ValueTask<bool> ValidateOrigin(PasskeyOriginValidationContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        return ValueTask.FromResult(IsIssuerOrigin(context));
    }

    /// <summary>
    /// Sets the relying party id and the origin check on the platform options when an issuer is configured. With none, both stay at the
    /// platform defaults. When the issuer cannot be a relying party the origin check rejects every origin.
    /// </summary>
    public void Configure(IdentityPasskeyOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (!IsIssuerConfigured)
        {
            return;
        }

        options.ServerDomain = ServerDomain;
        options.ValidateOrigin = ValidateOrigin;
    }

    private bool IsIssuerOrigin(PasskeyOriginValidationContext context)
    {
        if (_issuer is null
            || context.CrossOrigin
            || !Uri.TryCreate(context.Origin, UriKind.Absolute, out var origin)
            || origin.PathAndQuery != "/"
            || origin.Fragment.Length != 0
            || origin.UserInfo.Length != 0)
        {
            return false;
        }

        return string.Equals(origin.Scheme, _issuer.Scheme, StringComparison.OrdinalIgnoreCase)
            && string.Equals(origin.Host, _issuer.Host, StringComparison.OrdinalIgnoreCase)
            && origin.Port == _issuer.Port;
    }
}
