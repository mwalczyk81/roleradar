using System.Net;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;
using static RoleRadar.Tests.Contract.Identity.IdentityContractTestServer;

namespace RoleRadar.Tests.Contract.Identity;

/// <summary>
/// Feature 016 (contracts/identity-pages.md "/Account/Manage/Password", FR-014, FR-022, T060). The current password plus a new one that
/// follows the rules changes it, keeps the current session and ends the others. Anything else changes nothing, shows what to fix and
/// raises exactly one refusal. "The rules" are the host's Identity password rules with at least 8 characters, which is what
/// <c>create-owner</c> asks for, so the page never accepts a password either of them would refuse.
/// </summary>
public sealed partial class ManagePasswordContractTests
{
    private const string Page = "/Account/Manage/Password";
    private const string Current = "Password123!"; // gitleaks:allow (fictional test password)
    private const string Replacement = "Replacement-Pass-456!"; // gitleaks:allow (fictional test password)

    [GeneratedRegex(@"name=""__RequestVerificationToken""[^>]*?value=""([^""]+)""")]
    private static partial Regex AntiForgery();

    [Fact]
    public async Task TheForm_AsksForTheCurrentPasswordAndTheNewOneTwice()
    {
        await using var host = await SessionProbeHost.StartAsync();
        var session = await host.SignInAsync();

        var page = await session.Browser.GetStringAsync(Page);

        foreach (var field in new[] { "CurrentPassword", "NewPassword", "ConfirmNewPassword" })
        {
            Assert.Contains($"name=\"{field}\"", page, StringComparison.Ordinal);
        }

        Assert.Equal(3, Regex.Count(page, "type=\"password\""));
        Assert.Contains("autocomplete=\"current-password\"", page, StringComparison.Ordinal);
        Assert.Contains("autocomplete=\"new-password\"", page, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ACorrectCurrentPasswordAndAValidNewOne_ChangesIt_SaysSo_RaisesOneEvent_AndEndsOnlyTheOtherSession()
    {
        var sink = new EventSink();
        await using var host = await SessionProbeHost.StartAsync(configure: builder => builder.Logging.AddProvider(sink));
        var a = await host.SignInAsync();
        var b = await host.SignInAsync();

        using var response = await PostAsync(a, Current, Replacement, Replacement);

        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.Equal("/Account/Manage", response.Headers.Location!.OriginalString);
        Assert.Contains("Password changed.", await a.Browser.GetStringAsync("/Account/Manage"), StringComparison.Ordinal);
        Assert.True(await PasswordIsAsync(host, Replacement));
        Assert.False(await PasswordIsAsync(host, Current));
        Assert.Equal(await host.OwnerSubjectAsync(), Assert.Single(sink.WithId(5011)).Properties["subject"]);
        Assert.Empty(sink.WithId(5013));
        Assert.Equal(HttpStatusCode.OK, (await RefreshAsync(host.Client, a.Tokens.RefreshToken!)).Status);
        Assert.Equal(HttpStatusCode.BadRequest, (await RefreshAsync(host.Client, b.Tokens.RefreshToken!)).Status);
        using var stillSignedIn = await a.Browser.GetAsync(Page);
        Assert.Equal(HttpStatusCode.OK, stillSignedIn.StatusCode);
    }

    [Theory]
    [InlineData("Wrong-Password-1!", Replacement, Replacement, "WrongPassword", "current password is not correct")]
    [InlineData(Current, "Ab1!xyz", "Ab1!xyz", "InvalidInput", "at least 8 characters")]
    [InlineData(Current, "lowercase-only-1!", "lowercase-only-1!", "InvalidInput", "uppercase")]
    [InlineData(Current, Replacement, "Replacement-Pass-457!", "InvalidInput", "do not match")]
    [InlineData(Current, "", "", "InvalidInput", "Enter")]
    [InlineData("", Replacement, Replacement, "InvalidInput", "Enter")]
    public async Task ARefusedChange_ChangesNothing_ShowsWhatToFix_AndRaisesOneRefusal(string current, string replacement, string confirm, string reason, string shown)
    {
        var sink = new EventSink();
        await using var host = await SessionProbeHost.StartAsync(configure: builder => builder.Logging.AddProvider(sink));
        var a = await host.SignInAsync();
        var b = await host.SignInAsync();

        using var response = await PostAsync(a, current, replacement, confirm);
        var body = WebUtility.HtmlDecode(await response.Content.ReadAsStringAsync());

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains(shown, body, StringComparison.Ordinal);
        foreach (var typed in new[] { current, replacement, confirm }.Where(value => value.Length > 0))
        {
            Assert.DoesNotContain(typed, body, StringComparison.Ordinal);
        }

        Assert.True(await PasswordIsAsync(host, Current));
        var refused = Assert.Single(sink.WithId(5013));
        Assert.Equal("ChangePassword", refused.Properties["action"]);
        Assert.Equal(reason, refused.Properties["reason"]);
        Assert.Equal(await host.OwnerSubjectAsync(), refused.Properties["subject"]);
        Assert.Empty(sink.WithId(5011));
        Assert.Equal(HttpStatusCode.OK, (await RefreshAsync(host.Client, b.Tokens.RefreshToken!)).Status);
    }

    [Fact]
    public async Task APostWithNoAntiForgeryToken_IsRefused_AndChangesNothing()
    {
        await using var host = await SessionProbeHost.StartAsync();
        var session = await host.SignInAsync();

        using var response = await session.Browser.PostAsync(Page, new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["CurrentPassword"] = Current,
            ["NewPassword"] = Replacement,
            ["ConfirmNewPassword"] = Replacement,
        }));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.True(await PasswordIsAsync(host, Current));
    }

    private static async Task<HttpResponseMessage> PostAsync(SignedInSession session, string current, string replacement, string confirm)
    {
        var page = await session.Browser.GetStringAsync(Page);
        return await session.Browser.PostAsync(Page, new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["__RequestVerificationToken"] = AntiForgery().Match(page).Groups[1].Value,
            ["CurrentPassword"] = current,
            ["NewPassword"] = replacement,
            ["ConfirmNewPassword"] = confirm,
        }));
    }

    private static async Task<bool> PasswordIsAsync(SessionProbeHost host, string password)
    {
        using var scope = host.Services.CreateScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<IdentityUser<Guid>>>();
        return await users.CheckPasswordAsync((await users.FindByNameAsync("testowner"))!, password);
    }
}
