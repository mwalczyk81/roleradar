using System.Net;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using RoleRadar.Identity.Data;
using RoleRadar.Identity.Services;
using Xunit;
using static RoleRadar.Tests.Contract.Identity.IdentityContractTestServer;

namespace RoleRadar.Tests.Contract.Identity;

/// <summary>
/// Feature 016 (contracts/cli-recover-owner.md, FR-029 to FR-031, T067). What the running host does after the real recovery service has
/// run on its database: the old key's codes are refused, the new key signs in, there are no passkeys, both sessions' refresh tokens are
/// refused at the token endpoint, the "Add a passkey" step is offered once, and there is one 5014.
/// </summary>
public sealed partial class OwnerRecoveryHostContractTests
{
    [GeneratedRegex(@"name=""__RequestVerificationToken""[^>]*?value=""([^""]+)""")]
    private static partial Regex AntiForgery();

    [Fact]
    public async Task AfterRecovery_TheHostAcceptsOnlyTheNewKey_AndEverySessionHasEnded()
    {
        var sink = new EventSink();
        await using var host = await SessionProbeHost.StartAsync(configure: builder =>
        {
            builder.Configuration["Identity:IssuerUri"] = "http://localhost:15001";
            builder.Logging.AddProvider(sink);
        });
        await host.SeedPasskeysAsync(1);
        var a = await host.SignInAsync();
        var b = await host.SignInAsync();
        var oldKey = await host.AuthenticatorKeyAsync();
        string newKey;

        using (var scope = host.Services.CreateScope())
        {
            var recovery = new OwnerRecoveryService(
                scope.ServiceProvider.GetRequiredService<IdentityAppDbContext>(),
                TimeProvider.System,
                scope.ServiceProvider.GetRequiredService<ILogger<OwnerRecoveryService>>());
            var ownerId = await recovery.FindOwnerAsync();
            Assert.NotNull(ownerId);
            var candidate = recovery.NewCandidate();
            newKey = candidate.Key;
            Assert.True(await recovery.RecoverAsync(ownerId.Value, candidate.Key, TotpTestCodes.NextUnused(candidate.Key)));
        }

        Assert.Equal(0, await host.PasskeyCountAsync());
        Assert.Equal(await host.OwnerSubjectAsync(), Assert.Single(sink.WithId(5014)).Properties["subject"]);
        Assert.Equal(HttpStatusCode.BadRequest, (await RefreshAsync(host.Client, a.Tokens.RefreshToken!)).Status);
        Assert.Equal(HttpStatusCode.BadRequest, (await RefreshAsync(host.Client, b.Tokens.RefreshToken!)).Status);

        var (oldCode, _, _) = await SignInAsync(host, "198.51.100.51", TotpTestCodes.NextUnused(oldKey));
        Assert.Equal(HttpStatusCode.OK, oldCode); // the code step again, with an error

        var (first, firstLocation, firstBrowser) = await SignInAsync(host, "198.51.100.52", TotpTestCodes.NextUnused(newKey));
        Assert.Equal(HttpStatusCode.Redirect, first);
        Assert.StartsWith("/Account/Manage/FirstPasskey", firstLocation, StringComparison.Ordinal);
        using (var step = await firstBrowser.GetAsync(firstLocation))
        {
            Assert.Equal(HttpStatusCode.OK, step.StatusCode);
        }

        var list = await firstBrowser.GetStringAsync("/Account/Manage/Passkeys");
        Assert.Contains("No passkeys yet.", list, StringComparison.Ordinal);

        var (second, secondLocation, _) = await SignInAsync(host, "198.51.100.53", TotpTestCodes.NextUnused(newKey));
        Assert.Equal(HttpStatusCode.Redirect, second);
        Assert.Equal("/", secondLocation); // offered once
    }

    [Fact]
    public async Task AfterRecoveryWithANewPassword_TheHostRefusesTheOldOne_AndAcceptsTheNewOne()
    {
        const string newPassword = "Fictional-Newer-Pw-7#"; // gitleaks:allow
        await using var host = await SessionProbeHost.StartAsync(configure: builder => builder.Configuration["Identity:IssuerUri"] = "http://localhost:15001");
        string newKey;

        using (var scope = host.Services.CreateScope())
        {
            var recovery = new OwnerRecoveryService(
                scope.ServiceProvider.GetRequiredService<IdentityAppDbContext>(),
                TimeProvider.System,
                scope.ServiceProvider.GetRequiredService<ILogger<OwnerRecoveryService>>());
            var ownerId = await recovery.FindOwnerAsync();
            var candidate = recovery.NewCandidate();
            newKey = candidate.Key;
            Assert.True(await recovery.RecoverAsync(ownerId!.Value, candidate.Key, TotpTestCodes.NextUnused(candidate.Key), newPassword));
        }

        var (withOld, _, _) = await SignInAsync(host, "198.51.100.61", TotpTestCodes.NextUnused(newKey));
        var (withNew, _, _) = await SignInAsync(host, "198.51.100.62", TotpTestCodes.NextUnused(newKey), newPassword);

        Assert.Equal(HttpStatusCode.OK, withOld); // refused at the password step, so no sign-in
        Assert.Equal(HttpStatusCode.Redirect, withNew);
    }

    /// <summary>Recovery runs outside the host, so it must judge a password exactly as the host's password page does.</summary>
    [Theory]
    [InlineData("abc")]
    [InlineData("Ab1!xyz")]
    [InlineData("all-lowercase-1!")]
    [InlineData("ALL-UPPERCASE-1!")]
    [InlineData("No-Digits-Here!")]
    [InlineData("NoSymbolsHere123")]
    [InlineData("Fictional-Newer-Pw-7#")]
    public async Task TheRecoveryPasswordRules_AreTheHostsRules(string password)
    {
        await using var host = await SessionProbeHost.StartAsync();
        using var scope = host.Services.CreateScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<IdentityUser<Guid>>>();
        var owner = await users.FindByNameAsync("testowner");
        var hostErrors = new List<string>();
        foreach (var validator in users.PasswordValidators)
        {
            hostErrors.AddRange((await validator.ValidateAsync(users, owner!, password)).Errors.Select(error => error.Description));
        }

        var recovery = new OwnerRecoveryService(
            scope.ServiceProvider.GetRequiredService<IdentityAppDbContext>(),
            TimeProvider.System,
            scope.ServiceProvider.GetRequiredService<ILogger<OwnerRecoveryService>>());

        Assert.Equal(hostErrors, await recovery.CheckPasswordAsync(owner!.Id, password));
    }

    /// <summary>A fresh browser, from its own address, sends the password and then this code.</summary>
    private static async Task<(HttpStatusCode Status, string? Location, HttpClient Browser)> SignInAsync(SessionProbeHost host, string address, string code, string password = "Password123!")
    {
        var browser = new HttpClient(new HttpClientHandler { CookieContainer = new CookieContainer(), AllowAutoRedirect = false }) { BaseAddress = host.Client.BaseAddress };
        browser.DefaultRequestHeaders.Add("X-Test-Remote-Address", address);
        var page = await browser.GetStringAsync("/Account/Login");
        using var passwordStep = await browser.PostAsync("/Account/Login", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["__RequestVerificationToken"] = AntiForgery().Match(page).Groups[1].Value,
            ["ReturnUrl"] = "/",
            ["RequiresTwoFactor"] = "false",
            ["Input.Username"] = "testowner",
            ["Input.Password"] = password,
        }));
        var codeStep = await passwordStep.Content.ReadAsStringAsync();
        if (!codeStep.Contains("TwoFactorInput", StringComparison.Ordinal))
        {
            return (passwordStep.StatusCode, passwordStep.Headers.Location?.OriginalString, browser);
        }

        using var response = await browser.PostAsync("/Account/Login", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["__RequestVerificationToken"] = AntiForgery().Match(codeStep).Groups[1].Value,
            ["ReturnUrl"] = "/",
            ["RequiresTwoFactor"] = "true",
            ["TwoFactorInput.Code"] = code,
        }));
        return (response.StatusCode, response.Headers.Location?.OriginalString, browser);
    }
}
