using System.Text.RegularExpressions;
using Xunit;

namespace RoleRadar.Tests.Architecture;

/// <summary>
/// Feature 016 (research R3, ADR 0034, FR-033, SC-009, T042). The passkey script needs no <c>fetch</c>, so the /Account policy
/// stays exactly as ADR 0034 records it: <c>script-src 'self'</c>, no <c>connect-src</c>, no inline script, no <c>style=</c> attribute,
/// no <c>on*=</c> attribute. The one new script is a committed static file that makes no network call. No WebAuthn, CBOR or COSE code
/// is written or referenced from <c>src</c> (Principle X: the platform provides it).
/// </summary>
public sealed partial class AccountPagesPolicyArchitectureTests
{
    private static readonly string Root = FindRepoRoot();

    [GeneratedRegex(@"<script\b[^>]*>(?<body>.*?)</script>", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex ScriptElement();

    [GeneratedRegex(@"<script\b(?![^>]*\ssrc\s*=)[^>]*>", RegexOptions.IgnoreCase)]
    private static partial Regex ScriptWithoutSrc();

    [GeneratedRegex(@"<[a-z][^>]*\son[a-z]+\s*=", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex EventHandlerAttribute();

    [GeneratedRegex(@"<[a-z][^>]*\sstyle\s*=", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex StyleAttribute();

    [Fact]
    public void AccountPages_HaveNoInlineScript_NoEventHandlerAttribute_AndNoStyleAttribute()
    {
        var pages = Directory.EnumerateFiles(Path.Combine(Root, "src", "RoleRadar.Identity", "Pages"), "*.cshtml", SearchOption.AllDirectories).ToList();
        Assert.NotEmpty(pages);

        var offences = new List<string>();
        foreach (var page in pages)
        {
            var html = File.ReadAllText(page);
            offences.AddRange(ScriptWithoutSrc().Matches(html).Select(_ => $"{Relative(page)}: <script> without src (inline script)"));
            offences.AddRange(ScriptElement().Matches(html).Where(m => m.Groups["body"].Value.Trim().Length > 0).Select(_ => $"{Relative(page)}: <script> with a body"));
            offences.AddRange(EventHandlerAttribute().Matches(html).Select(m => $"{Relative(page)}: on*= attribute near '{Trim(m.Value)}'"));
            offences.AddRange(StyleAttribute().Matches(html).Select(m => $"{Relative(page)}: style= attribute near '{Trim(m.Value)}'"));
        }

        Assert.Empty(offences);
    }

    [Fact]
    public void TheAccountPolicy_IsTheAdr0034String_WithNoConnectSrcAndNoUnsafeDirective()
    {
        var source = File.ReadAllText(Path.Combine(Root, "src", "RoleRadar.Identity", "Services", "AccountSecurityHeaders.cs"));
        var declaration = Regex.Match(source, @"BasePolicy\s*=\s*(?<literals>(?:""[^""]*""\s*\+?\s*)+);", RegexOptions.Singleline);
        Assert.True(declaration.Success, "BasePolicy was not found in AccountSecurityHeaders.cs.");
        var policy = string.Concat(Regex.Matches(declaration.Groups["literals"].Value, "\"([^\"]*)\"").Select(m => m.Groups[1].Value));

        var adr = File.ReadAllText(Path.Combine(Root, "docs", "adr", "0034-identity-serves-kit-assets-and-csp.md"));
        var recorded = Regex.Match(adr, @"`(?<policy>default-src 'none';[^`]*?) <origins>`").Groups["policy"].Value;
        Assert.False(string.IsNullOrEmpty(recorded), "The policy string was not found in ADR 0034.");

        Assert.Equal(recorded, policy);
        Assert.DoesNotContain("connect-src", policy, StringComparison.Ordinal);
        Assert.DoesNotContain("'unsafe-inline'", policy, StringComparison.Ordinal);
        Assert.DoesNotContain("'unsafe-eval'", policy, StringComparison.Ordinal);
        Assert.Contains("script-src 'self'", policy, StringComparison.Ordinal);
    }

    [Fact]
    public void ThePasskeyScript_IsAStaticFile_WithNoNetworkCall_AndNoEmbeddedCredentialOrOptionValues()
    {
        var path = Path.Combine(Root, "src", "RoleRadar.Identity", "wwwroot", "js", "passkeys.js");
        Assert.True(File.Exists(path), "wwwroot/js/passkeys.js must exist: the passkey browser code ships as a static file.");

        var script = File.ReadAllText(path);
        Assert.DoesNotContain("fetch(", script, StringComparison.Ordinal);
        Assert.DoesNotContain("XMLHttpRequest", script, StringComparison.Ordinal);
        Assert.DoesNotContain("sendBeacon", script, StringComparison.Ordinal);
        Assert.DoesNotContain("WebSocket", script, StringComparison.Ordinal);
        Assert.DoesNotContain("innerHTML", script, StringComparison.Ordinal);
        Assert.DoesNotContain("eval(", script, StringComparison.Ordinal);
        Assert.DoesNotMatch(@"[A-Za-z0-9_-]{43,}", script); // no embedded challenge, credential id or key
    }

    [Fact]
    public void NoWebAuthnCborOrCoseCode_IsWrittenOrReferencedFromSrc()
    {
        var forbidden = new[] { "Fido2", "CborReader", "CborWriter", "System.Formats.Cbor", "PeterO.Cbor", "CoseKey", "COSE_Key", "AuthenticatorAssertionResponse", "AuthenticatorAttestationResponse" };
        var offences = new List<string>();
        foreach (var file in Directory.EnumerateFiles(Path.Combine(Root, "src"), "*.*", SearchOption.AllDirectories)
                     .Where(f => (f.EndsWith(".cs", StringComparison.Ordinal) || f.EndsWith(".csproj", StringComparison.Ordinal)) && !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal) && !f.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.Ordinal)))
        {
            foreach (var line in File.ReadLines(file))
            {
                var code = line.TrimStart();
                if (code.StartsWith("//", StringComparison.Ordinal) || code.StartsWith('*') || code.StartsWith("/*", StringComparison.Ordinal))
                {
                    continue;
                }

                offences.AddRange(forbidden.Where(token => code.Contains(token, StringComparison.Ordinal)).Select(token => $"{Relative(file)}: {token}"));
            }
        }

        Assert.Empty(offences);
    }

    private static string Trim(string value) => value.Length <= 60 ? value : value[..60];

    private static string Relative(string path) => Path.GetRelativePath(Root, path).Replace(Path.DirectorySeparatorChar, '/');

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "RoleRadar.sln")))
        {
            dir = dir.Parent;
        }

        return dir?.FullName ?? throw new InvalidOperationException("Could not locate RoleRadar.sln.");
    }
}
