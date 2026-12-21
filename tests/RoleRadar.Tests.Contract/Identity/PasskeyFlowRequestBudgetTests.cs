using System.Net;
using System.Text.RegularExpressions;
using Xunit;

namespace RoleRadar.Tests.Contract.Identity;

/// <summary>
/// Feature 016 (research R9, FR-037, T044). The auth rate limit is 10 page requests per minute per address, and a normal flow must fit
/// inside it with room to spare: no flow may need more than 8 (planned maximum 7). Every request the flow makes to a Razor Page under
/// /Account is counted by a delegating handler, redirects followed by hand so each hop counts. The count is made WITHOUT depending on
/// the limiter, because research R9 "Observed" measured that the host does not enforce it today; the assertions that need a 429 are in
/// <c>IdentityHostWiringContractTests</c> (skipped with that reason). A virtual authenticator is needed to complete a ceremony, so the
/// add and sign-in flows are counted up to and including the ceremony's POST, which is the same number of requests whether it succeeds
/// or is refused (the browser lane exercises the real ceremonies).
/// </summary>
public sealed partial class PasskeyFlowRequestBudgetTests
{
    private const int Budget = 8;

    [GeneratedRegex(@"name=""__RequestVerificationToken""[^>]*?value=""([^""]+)""")]
    private static partial Regex AntiForgery();

    [Fact]
    public async Task PasskeySignIn_Costs2PageRequests()
    {
        await using var host = await SessionProbeHost.StartAsync(configure: b => b.Configuration["Identity:IssuerUri"] = "http://localhost:15001");
        using var flow = new CountedBrowser(host.Client.BaseAddress!);

        var login = await flow.GetAsync("/Account/Login");
        await flow.PostAsync("/Account/Login?handler=Passkey", Form(login, ("PasskeyCredentialJson", "{}"), ("ReturnUrl", "/")));

        AssertBudget("passkey sign-in", flow.Count, expected: 2);
    }

    [Fact]
    public async Task PasswordAndCodeSignIn_ForAnOwnerWithAPasskey_Costs3PageRequests()
    {
        await using var host = await SessionProbeHost.StartAsync();
        var key = await host.AuthenticatorKeyAsync();
        var seeded = await host.SignInAsync();
        await host.SeedPasskeyAsync(seeded);
        using var flow = new CountedBrowser(host.Client.BaseAddress!);

        await flow.SignInAsync(key, returnUrl: "/");

        AssertBudget("password and code, owner has a passkey", flow.Count, expected: 3);
    }

    [Fact]
    public async Task FirstSignInWithThePromptThenSkip_Costs5PageRequests_AndTheLinkToTheAccountArea_6()
    {
        await using var host = await SessionProbeHost.StartAsync(configure: b => b.Configuration["Identity:IssuerUri"] = "http://localhost:15001", promptOffered: false);
        var key = await host.AuthenticatorKeyAsync();
        using var flow = new CountedBrowser(host.Client.BaseAddress!);

        var prompt = await flow.SignInAsync(key, returnUrl: "/");   // GET login, POST password, POST code, GET the prompt (followed redirect)
        Assert.Equal(4, flow.Count);
        await flow.PostAsync("/Account/Manage/FirstPasskey?handler=Skip&returnUrl=%2F", Form(prompt));
        Assert.Equal(5, flow.Count);
        await flow.GetAsync("/Account/Manage");                        // the link on the page shown after skipping

        AssertBudget("first sign-in, prompt, skip, link to the account area", flow.Count, expected: 6);
    }

    [Fact]
    public async Task AddingAPasskeyFromTheAccountArea_Costs3PageRequests_And7AfterAReSignIn()
    {
        var clock = TestClock.StartingNow();
        await using var host = await SessionProbeHost.StartAsync(clock);
        var key = await host.AuthenticatorKeyAsync();
        using var flow = new CountedBrowser(host.Client.BaseAddress!);
        await flow.SignInAsync(key, returnUrl: "/Account/Manage/Passkeys");
        flow.Reset();

        var list = await flow.GetAsync("/Account/Manage/Passkeys");
        await flow.PostAsync("/Account/Manage/Passkeys?handler=Add", Form(list, ("PasskeyCredentialJson", "{}"), ("Name", "New passkey")));
        await flow.GetAsync("/Account/Manage/Passkeys");
        AssertBudget("add from the account area", flow.Count, expected: 3);

        flow.Reset();
        clock.Advance(TimeSpan.FromMinutes(11));
        flow.NextMinute();                                                                  // 11 minutes later is a new limiter window
        await flow.GetAsync("/Account/Manage/Passkeys");                                   // 302 to sign in again, followed
        var afterReauth = await flow.ContinueSignInAsync(key);                                // POST password, POST code, redirect back to the list
        await flow.PostAsync("/Account/Manage/Passkeys?handler=Add", Form(afterReauth, ("PasskeyCredentialJson", "{}"), ("Name", "New passkey")));
        await flow.GetAsync("/Account/Manage/Passkeys");
        AssertBudget("add after a re-sign-in", flow.Count, expected: 7);
    }

    [Fact]
    public async Task RenameThenRemove_Costs4PageRequests()
    {
        await using var host = await SessionProbeHost.StartAsync();
        var key = await host.AuthenticatorKeyAsync();
        using var flow = new CountedBrowser(host.Client.BaseAddress!);
        await host.SeedPasskeyAsync(await host.SignInAsync());

        await flow.SignInAsync(key, returnUrl: "/Account/Manage/Passkeys");
        flow.Reset();
        var list = await flow.GetAsync("/Account/Manage/Passkeys");
        var handle = Regex.Match(list, @"name=""Handle""[^>]*?value=""([^""]+)""").Groups[1].Value;
        Assert.False(string.IsNullOrEmpty(handle), "The list must offer a handle for the passkey.");
        flow.Reset();

        var afterRename = await flow.PostAsync("/Account/Manage/Passkeys?handler=Rename", Form(list, ("Handle", System.Net.WebUtility.HtmlDecode(handle)), ("Name", "Renamed")));
        await flow.PostAsync("/Account/Manage/Passkeys?handler=Remove", Form(afterRename, ("Handle", System.Net.WebUtility.HtmlDecode(Regex.Match(afterRename, @"name=""Handle""[^>]*?value=""([^""]+)""").Groups[1].Value))));

        AssertBudget("rename then remove (POST, GET, POST, GET)", flow.Count, expected: 4);
    }

    [Fact]
    public async Task ChangePasswordAfterAReSignIn_Costs6PageRequests()
    {
        await using var host = await SessionProbeHost.StartAsync();
        var key = await host.AuthenticatorKeyAsync();
        using var flow = new CountedBrowser(host.Client.BaseAddress!);

        // GET login (the gate's destination), POST password, POST code, GET the password page (followed), POST it, GET the overview (followed).
        var form = await flow.SignInAsync(key, returnUrl: "/Account/Manage/Password");
        var overview = await flow.PostAsync("/Account/Manage/Password", Form(form,
            ("CurrentPassword", "Password123!"), ("NewPassword", "Replacement-Pass-456!"), ("ConfirmNewPassword", "Replacement-Pass-456!")));

        Assert.Contains("Password changed.", overview, StringComparison.Ordinal);
        AssertBudget("change password after a re-sign-in", flow.Count, expected: 6);
    }

    [Fact]
    public async Task ARequestOver10PerMinute_Is429WithNoSideEffect_AndTheStaticScriptNever()
    {
        await using var host = await SessionProbeHost.StartAsync();
        using var flow = new CountedBrowser(host.Client.BaseAddress!);

        var page = string.Empty;
        for (var request = 0; request < 10; request++)
        {
            page = await flow.GetAsync("/Account/Login");
            Assert.Equal(HttpStatusCode.OK, flow.LastStatus);
        }

        // The 11th request carries the correct password, so if it were processed it would reach the code step.
        await flow.PostAsync("/Account/Login", Form(page, ("ReturnUrl", "/"), ("RequiresTwoFactor", "false"), ("Input.Username", "testowner"), ("Input.Password", "Password123!")));
        Assert.Equal(HttpStatusCode.TooManyRequests, flow.LastStatus);
        Assert.False(flow.LastSetIdentityCookie, "A refused request must not set an identity cookie.");

        // The policy is attached to the Razor Page endpoints only, so the static script is never limited. This host has no wwwroot
        // (its content root is the test output folder), so the file itself is a 404 here; the built image serves it and
        // IdentityImageLoginPageTests fetches it more than 10 times in a minute.
        for (var request = 0; request < 12; request++)
        {
            await flow.GetAsync("/js/passkeys.js");
            Assert.NotEqual(HttpStatusCode.TooManyRequests, flow.LastStatus);
        }
    }

    private static void AssertBudget(string flow, int count, int expected)
    {
        if (Environment.GetEnvironmentVariable("R9_BUDGET_FILE") is { Length: > 0 } file)
        {
            File.AppendAllText(file, $"R9-BUDGET {flow}: {count}{Environment.NewLine}");
        }

        Assert.True(count <= Budget, $"'{flow}' needs {count} page requests; the budget is {Budget}.");
        Assert.Equal(expected, count);
    }

    private static List<KeyValuePair<string, string>> Form(string page, params (string Name, string Value)[] fields)
    {
        var token = AntiForgery().Match(page).Groups[1].Value;
        var form = new List<KeyValuePair<string, string>> { new("__RequestVerificationToken", token) };
        form.AddRange(fields.Select(f => new KeyValuePair<string, string>(f.Name, f.Value)));
        return form;
    }

    /// <summary>A browser with its own cookie jar that counts every request to a page under /Account and follows redirects itself.</summary>
    private sealed class CountedBrowser : IDisposable
    {
        private readonly HttpClient _client;
        private string? _loginUrl;
        private string _returnUrl = "/";

        public CountedBrowser(Uri baseAddress)
        {
            _client = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false, CookieContainer = new CookieContainer() }) { BaseAddress = baseAddress };
        }

        public int Count { get; private set; }

        public HttpStatusCode LastStatus { get; private set; }

        public bool LastSetIdentityCookie { get; private set; }

        /// <summary>The address this browser calls from. Each address has its own 10-per-minute window, like the real limiter.</summary>
        public string Address { get; private set; } = "198.51.100.10";

        /// <summary>Stands for "the next minute": the limiter's window cannot be moved with the fake clock, so a flow that follows an
        /// earlier one by more than a minute in real life is a new address here, which is a new window.</summary>
        public void NextMinute() => Address = $"198.51.100.{int.Parse(Address.AsSpan(Address.LastIndexOf('.') + 1), System.Globalization.CultureInfo.InvariantCulture) + 1}";

        public void Reset() => Count = 0;

        public void Dispose() => _client.Dispose();

        public async Task<string> GetAsync(string path) => await SendAsync(HttpMethod.Get, path, null);

        public async Task<string> PostAsync(string path, List<KeyValuePair<string, string>> form) => await SendAsync(HttpMethod.Post, path, form);

        /// <summary>GET login, POST password, POST code, then follow the redirect. Returns the page the owner lands on.</summary>
        public async Task<string> SignInAsync(string authenticatorKey, string returnUrl)
        {
            _returnUrl = returnUrl;
            _loginUrl = $"/Account/Login?returnUrl={Uri.EscapeDataString(returnUrl)}";
            return await ContinueSignInAsync(authenticatorKey, fetchLoginFirst: true);
        }

        /// <summary>After a redirect to the login page was followed: POST password, POST code, follow the redirect.</summary>
        public async Task<string> ContinueSignInAsync(string authenticatorKey, bool fetchLoginFirst = false)
        {
            var login = fetchLoginFirst ? await GetAsync(_loginUrl!) : _lastPage;
            var codeStep = await PostAsync(_loginUrl ?? "/Account/Login", Form(login, ("ReturnUrl", _returnUrl), ("RequiresTwoFactor", "false"), ("Input.Username", "testowner"), ("Input.Password", "Password123!")));
            return await PostAsync(_loginUrl ?? "/Account/Login", Form(codeStep, ("ReturnUrl", _returnUrl), ("RequiresTwoFactor", "true"), ("TwoFactorInput.Code", TotpTestCodes.NextUnused(authenticatorKey))));
        }

        private string _lastPage = string.Empty;

        private async Task<string> SendAsync(HttpMethod method, string path, List<KeyValuePair<string, string>>? form)
        {
            var current = path;
            var currentMethod = method;
            var currentForm = form;
            for (var hop = 0; hop < 8; hop++)
            {
                if (current.StartsWith("/Account", StringComparison.OrdinalIgnoreCase))
                {
                    Count++;
                }

                using var request = new HttpRequestMessage(currentMethod, current);
                request.Headers.Add("X-Test-Remote-Address", Address);
                if (currentForm is not null)
                {
                    request.Content = new FormUrlEncodedContent(currentForm);
                }

                using var response = await _client.SendAsync(request);
                LastStatus = response.StatusCode;
                LastSetIdentityCookie = response.Headers.TryGetValues("Set-Cookie", out var cookies)
                    && cookies.Any(c => c.StartsWith(".AspNetCore.Identity.Application", StringComparison.Ordinal));
                if (response.StatusCode is HttpStatusCode.Redirect or HttpStatusCode.SeeOther)
                {
                    current = new Uri(_client.BaseAddress!, response.Headers.Location!).PathAndQuery;
                    if (current.StartsWith("/Account/Login", StringComparison.OrdinalIgnoreCase))
                    {
                        _loginUrl = current;
                    }

                    if (!current.StartsWith("/Account", StringComparison.OrdinalIgnoreCase))
                    {
                        return _lastPage = string.Empty; // left the account area (the web app, or "/"): not a page of ours, not counted
                    }

                    currentMethod = HttpMethod.Get;
                    currentForm = null;
                    continue;
                }

                return _lastPage = await response.Content.ReadAsStringAsync();
            }

            throw new InvalidOperationException("Too many redirects.");
        }
    }
}
