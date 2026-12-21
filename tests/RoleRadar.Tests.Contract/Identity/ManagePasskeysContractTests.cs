using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Logging;
using Xunit;

namespace RoleRadar.Tests.Contract.Identity;

/// <summary>
/// Feature 016 (contracts/identity-pages.md "/Account/Manage/Passkeys", FR-009, FR-012, FR-016 to FR-019, FR-025, T058). The list shows each
/// passkey's name, when it was added and when it was last used, and a handle: never a credential id, key or anything that could sign in.
/// Names are text nodes. Rename and remove run the coordinator: the current session continues and another session's refresh token is
/// refused. The last working method cannot be removed. The cap of 10 is refused with a plain message. Exactly one event per outcome.
/// </summary>
public sealed partial class ManagePasskeysContractTests
{
    private const string Page = "/Account/Manage/Passkeys";

    [GeneratedRegex(@"name=""__RequestVerificationToken""[^>]*?value=""([^""]+)""")]
    private static partial Regex AntiForgery();

    [GeneratedRegex(@"name=""Handle""[^>]*?value=""([^""]+)""")]
    private static partial Regex HandleField();

    [GeneratedRegex(@"data-options=""([^""]*)""")]
    private static partial Regex DataOptions();

    private static Action<Microsoft.AspNetCore.Builder.WebApplicationBuilder> Configure(EventSink sink, string issuer = "http://localhost:15001") => builder =>
    {
        builder.Configuration["Identity:IssuerUri"] = issuer;
        builder.Logging.AddProvider(sink);
    };

    [Fact]
    public async Task TheList_ShowsNameAddedDateAndLastUsed_AndOnlyAHandle_NeverACredentialId()
    {
        await using var host = await SessionProbeHost.StartAsync(configure: Configure(new EventSink()));
        await host.SeedPasskeysAsync(2);
        var session = await host.SignInAsync();

        var full = await session.Browser.GetStringAsync(Page);
        // The creation options legitimately list the existing credential ids as excludeCredentials (the browser needs them to refuse a
        // second passkey on the same device, FR-012). They are not shown in the list, so the check is on the page without that attribute.
        var html = Regex.Replace(full, "data-options=\"[^\"]*\"", "data-options=\"\"");

        Assert.Contains("Seeded 1", html, StringComparison.Ordinal);
        Assert.Contains("Seeded 2", html, StringComparison.Ordinal);
        Assert.Contains("2026-12-01", html, StringComparison.Ordinal);
        Assert.Contains("never", html, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(4, HandleField().Count(html)); // a rename form and a remove form per passkey, each with its handle
        foreach (var number in new[] { 1, 2 })
        {
            var id = SessionProbeHost.SeededCredentialId(number);
            Assert.DoesNotContain(Convert.ToHexString(id), html, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(WebEncoders.Base64UrlEncode(id), html, StringComparison.Ordinal);
            Assert.DoesNotContain(Convert.ToBase64String(id), html, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task ANameWithMarkup_IsShownAsTextOnly()
    {
        var sink = new EventSink();
        await using var host = await SessionProbeHost.StartAsync(configure: Configure(sink));
        await host.SeedPasskeysAsync(1);
        var session = await host.SignInAsync();
        var page = await session.Browser.GetStringAsync(Page);

        await PostAsync(session, "Rename", page, ("Handle", Handle(page)), ("Name", "<img src=x onerror=alert(1)>"));
        var after = await session.Browser.GetStringAsync(Page);

        Assert.DoesNotContain("<img src=x", after, StringComparison.Ordinal);
        Assert.Contains("&lt;img src=x onerror=alert(1)&gt;", after, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TheAddForm_IsShownBelowTheCap_AndTheCapIsExplainedAtTen()
    {
        await using var host = await SessionProbeHost.StartAsync(configure: Configure(new EventSink()));
        await host.SeedPasskeysAsync(3);
        var below = await (await host.SignInAsync()).Browser.GetStringAsync(Page);

        Assert.Single(Regex.Matches(below, "data-passkey-mode=\"create\""));
        Assert.Contains("excludeCredentials", WebUtility.HtmlDecode(DataOptions().Match(below).Groups[1].Value), StringComparison.Ordinal);
        Assert.Equal("localhost", JsonDocument.Parse(WebUtility.HtmlDecode(DataOptions().Match(below).Groups[1].Value)).RootElement.GetProperty("rp").GetProperty("id").GetString());

        await using var full = await SessionProbeHost.StartAsync(configure: Configure(new EventSink()));
        await full.SeedPasskeysAsync(10);
        var atCap = await (await full.SignInAsync()).Browser.GetStringAsync(Page);

        Assert.DoesNotContain("data-passkey-mode", atCap, StringComparison.Ordinal);
        Assert.Contains("10 passkeys", atCap, StringComparison.Ordinal);
        Assert.Contains("remove one", atCap, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task AnAddAtTheCap_IsRefused_WithOneEvent_AndNothingIsAdded()
    {
        var sink = new EventSink();
        await using var host = await SessionProbeHost.StartAsync(configure: Configure(sink));
        await host.SeedPasskeysAsync(10);
        var session = await host.SignInAsync();
        var page = await session.Browser.GetStringAsync(Page);

        await PostAsync(session, "Add", page, ("PasskeyCredentialJson", "{}"), ("Name", "Eleventh"));
        var after = await session.Browser.GetStringAsync(Page);

        Assert.Equal(10, await host.PasskeyCountAsync());
        Assert.Contains("most passkeys allowed", after, StringComparison.Ordinal);
        Assert.Equal("LimitReached", Assert.Single(sink.WithId(5008)).Properties["reason"]);
        Assert.Empty(sink.WithId(5007));
    }

    [Fact]
    public async Task ARenameWithAValidName_ChangesIt_RaisesOneEvent_KeepsTheCurrentSession_AndEndsTheOther()
    {
        var sink = new EventSink();
        await using var host = await SessionProbeHost.StartAsync(configure: Configure(sink));
        await host.SeedPasskeysAsync(1);
        var a = await host.SignInAsync();
        var b = await host.SignInAsync();
        var page = await a.Browser.GetStringAsync(Page);

        await PostAsync(a, "Rename", page, ("Handle", Handle(page)), ("Name", "  Work laptop  "));

        Assert.Contains("Work laptop", await a.Browser.GetStringAsync(Page), StringComparison.Ordinal);
        Assert.Single(sink.WithId(5009));
        Assert.Equal(HttpStatusCode.OK, (await IdentityContractTestServer.RefreshAsync(host.Client, a.Tokens.RefreshToken!)).Status);
        Assert.Equal(HttpStatusCode.BadRequest, (await IdentityContractTestServer.RefreshAsync(host.Client, b.Tokens.RefreshToken!)).Status);
    }

    [Fact]
    public async Task ARenameWithAnInvalidName_ChangesNothing_AndRaisesOneRefusal()
    {
        var sink = new EventSink();
        await using var host = await SessionProbeHost.StartAsync(configure: Configure(sink));
        await host.SeedPasskeysAsync(1);
        var session = await host.SignInAsync();
        var page = await session.Browser.GetStringAsync(Page);

        await PostAsync(session, "Rename", page, ("Handle", Handle(page)), ("Name", new string('x', 41)));

        Assert.Contains("Seeded 1", await session.Browser.GetStringAsync(Page), StringComparison.Ordinal);
        var refused = Assert.Single(sink.WithId(5013));
        Assert.Equal("RenamePasskey", refused.Properties["action"]);
        Assert.Equal("InvalidInput", refused.Properties["reason"]);
        Assert.Empty(sink.WithId(5009));
    }

    [Fact]
    public async Task AWrongHandle_ChangesNothing_AndRaisesOneInvalidHandleRefusal()
    {
        var sink = new EventSink();
        await using var host = await SessionProbeHost.StartAsync(configure: Configure(sink));
        await host.SeedPasskeysAsync(1);
        var session = await host.SignInAsync();
        var page = await session.Browser.GetStringAsync(Page);

        await PostAsync(session, "Remove", page, ("Handle", "not-a-handle"));

        Assert.Equal(1, await host.PasskeyCountAsync());
        var refused = Assert.Single(sink.WithId(5013));
        Assert.Equal("RemovePasskey", refused.Properties["action"]);
        Assert.Equal("InvalidHandle", refused.Properties["reason"]);
    }

    [Fact]
    public async Task RemovingThePasskey_IsRefused_WhenNoAuthenticatorWouldRemain_AndAllowedWhenOneDoes()
    {
        var sink = new EventSink();
        await using var host = await SessionProbeHost.StartAsync(configure: Configure(sink));
        var session = await host.SignInAsync();            // sign in first: with the authenticator key gone, a code can no longer sign in
        await host.SeedPasskeysAsync(1, clearAuthenticator: true);
        var page = await session.Browser.GetStringAsync(Page);

        await PostAsync(session, "Remove", page, ("Handle", Handle(page)));

        Assert.Equal(1, await host.PasskeyCountAsync());
        var refused = Assert.Single(sink.WithId(5013));
        Assert.Equal("LastMethod", refused.Properties["reason"]);
        Assert.Empty(sink.WithId(5010));

        await using var withAuthenticator = await SessionProbeHost.StartAsync(configure: Configure(sink));
        await withAuthenticator.SeedPasskeysAsync(1);
        var other = await withAuthenticator.SignInAsync();
        var otherPage = await other.Browser.GetStringAsync(Page);
        await PostAsync(other, "Remove", otherPage, ("Handle", Handle(otherPage)));
        Assert.Equal(0, await withAuthenticator.PasskeyCountAsync());
        Assert.Single(sink.WithId(5010));
    }

    [Fact]
    public async Task RemovingAPasskey_KeepsTheCurrentSession_AndEndsTheOther()
    {
        await using var host = await SessionProbeHost.StartAsync(configure: Configure(new EventSink()));
        await host.SeedPasskeysAsync(2);
        var a = await host.SignInAsync();
        var b = await host.SignInAsync();
        var page = await a.Browser.GetStringAsync(Page);

        await PostAsync(a, "Remove", page, ("Handle", Handle(page)));

        Assert.Equal(HttpStatusCode.OK, (await IdentityContractTestServer.RefreshAsync(host.Client, a.Tokens.RefreshToken!)).Status);
        Assert.Equal(HttpStatusCode.BadRequest, (await IdentityContractTestServer.RefreshAsync(host.Client, b.Tokens.RefreshToken!)).Status);
        Assert.Equal(1, await host.PasskeyCountAsync());
    }

    [Fact]
    public async Task WithAnIpLiteralIssuer_ThePageSaysWhyPasskeysAreUnavailable_AndShowsNoForm()
    {
        await using var host = await SessionProbeHost.StartAsync(configure: Configure(new EventSink(), "http://127.0.0.1:15001"));
        var html = await (await host.SignInAsync()).Browser.GetStringAsync(Page);

        Assert.Contains("host name", html, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("data-passkey-mode", html, StringComparison.Ordinal);
    }

    private static string Handle(string page) => WebUtility.HtmlDecode(HandleField().Match(page).Groups[1].Value);

    /// <summary>Posts a handler of the page with its anti-forgery token and follows the redirect back to the list.</summary>
    private static async Task PostAsync(SignedInSession session, string handler, string pageWithToken, params (string Name, string Value)[] fields)
    {
        var form = new List<KeyValuePair<string, string>> { new("__RequestVerificationToken", AntiForgery().Match(pageWithToken).Groups[1].Value) };
        form.AddRange(fields.Select(f => new KeyValuePair<string, string>(f.Name, f.Value)));
        using var response = await session.Browser.PostAsync($"{Page}?handler={handler}", new FormUrlEncodedContent(form));
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
    }
}
