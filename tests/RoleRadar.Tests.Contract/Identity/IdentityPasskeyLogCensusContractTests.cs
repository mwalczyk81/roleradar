using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;

namespace RoleRadar.Tests.Contract.Identity;

/// <summary>
/// Feature 016 (FR-032 to FR-035, T045). Pre-scrub census of every flow this feature adds, in the pattern of
/// <see cref="PreScrubCensusContractTests"/>: the records are captured before the formatter and the scrubber run, so a leak that the
/// scrubber would hide still fails here. A credential id, an authenticator key, a passkey name, a username, a password and a one-time code
/// travel through the flows; none of them, in raw, base64, base64url or hex form, may appear in any log record (message, every property,
/// the exception text), trace attribute or response header. The passkey name is allowed in the page that lists it, and that page is not
/// part of the corpus. Each outcome raises exactly one event, and <c>subject</c> is present only when the account is known.
/// </summary>
public sealed partial class IdentityPasskeyLogCensusContractTests
{
    private const string UnknownUsername = "census-user-4b9e";
    private const string WrongPassword = "Census-Pw-2d7a!"; // gitleaks:allow (fictional redaction test vector, not a credential)
    private const string PasskeyName = "Census-Name-7c41";
    private const string GenericMessage = "Passkey sign-in failed. Try again or sign in another way.";

    private const string NewPassword = "Census-New-Pw-9f3b!"; // gitleaks:allow (fictional redaction test vector, not a credential)
    private const string TamperedCandidate = "census-candidate-5a1d";

    private static readonly byte[] UnknownCredentialId = [0xC3, 0x5A, 0x91, 0x07, 0xE2, 0x4D, 0x68, 0xB0, 0x1F, 0x73, 0xA9, 0x2C, 0x84, 0xD6, 0x3B, 0x50];

    [GeneratedRegex(@"name=""__RequestVerificationToken""[^>]*?value=""([^""]+)""")]
    private static partial Regex AntiForgery();

    [GeneratedRegex(@"name=""Handle""[^>]*?value=""([^""]+)""")]
    private static partial Regex HandleField();

    [GeneratedRegex(@"data-authenticator-key[^>]*>([^<]+)<")]
    private static partial Regex ShownKey();

    [GeneratedRegex(@"name=""Candidate""[^>]*?value=""([^""]+)""")]
    private static partial Regex CandidateField();

    [Fact]
    public async Task EveryFlowOfTheFeature_LogsNoCredentialMaterial_AndEachOutcomeRaisesExactlyOneEvent()
    {
        var capture = new PreScrubLogCapture();
        var sink = new EventSink();
        var headers = new HeaderCapture();
        var traceText = new List<string>();
        using var listener = new ActivityListener
        {
            ShouldListenTo = _ => true,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = activity =>
            {
                lock (traceText)
                {
                    traceText.Add(activity.DisplayName);
                    traceText.AddRange(activity.TagObjects.Select(tag => $"{tag.Key}={tag.Value}"));
                    traceText.AddRange(activity.Events.SelectMany(e => e.Tags.Select(tag => $"{tag.Key}={tag.Value}")));
                }
            },
        };
        ActivitySource.AddActivityListener(listener);

        await using var host = await SessionProbeHost.StartAsync(configure: builder =>
        {
            builder.Configuration["Identity:IssuerUri"] = "http://localhost:15001";
            builder.Logging.AddProvider(capture);
            builder.Logging.AddProvider(sink);
            builder.Services.AddSingleton<IStartupFilter>(new HeaderCaptureFilter(headers));
        });
        var authenticatorKey = await host.AuthenticatorKeyAsync();
        await host.SeedPasskeysAsync(2);
        var subject = await host.OwnerSubjectAsync();
        var usedCodes = new List<string>();
        var events = new EventCursor(sink);

        // 1. Password step: an unknown username and the owner with a wrong password. Existing events, unchanged (SC-007); no passkey event.
        using (var browser = Browser(host, 1))
        {
            var login = await browser.GetStringAsync("/Account/Login");
            await PostLoginAsync(browser, login, UnknownUsername, WrongPassword);
            await PostLoginAsync(browser, login, "testowner", WrongPassword);
        }

        Assert.DoesNotContain(events.Take(), e => e.Id is >= 5005 and <= 5014);

        // 2. Password and code: success. The existing 5001, no passkey event.
        var code = TotpTestCodes.NextUnused(authenticatorKey);
        usedCodes.Add(code);
        var (signedIn, _) = await host.SignInBrowserAsync("/Account/Manage");
        signedIn.Dispose();
        Assert.DoesNotContain(events.Take(), e => e.Id is >= 5005 and <= 5014);

        // 3. Passkey sign-in: an assertion nobody holds (unknown credential) and a known credential with a bad signature.
        using (var browser = Browser(host, 2))
        {
            var login = await browser.GetStringAsync("/Account/Login");
            var unknown = await PostPasskeyAsync(browser, login, UnknownCredentialId);
            Assert.Contains(GenericMessage, unknown, StringComparison.Ordinal);
            var unknownEvent = Assert.Single(events.Take());
            Assert.Equal(5006, unknownEvent.Id);
            Assert.DoesNotContain("subject", unknownEvent.Properties.Keys);

            var known = await PostPasskeyAsync(browser, login, SessionProbeHost.SeededCredentialId(1));
            Assert.Contains(GenericMessage, known, StringComparison.Ordinal);
            var knownEvent = Assert.Single(events.Take());
            Assert.Equal(5006, knownEvent.Id);
            Assert.Equal(subject, knownEvent.Properties["subject"]);
        }

        // 4. The account area, signed in: a refused add with a name, a rename to the sentinel name, a first-passkey add, a remove, the last-method guard.
        var session = await host.SignInAsync();
        events.Take();
        From(session, 30);

        var list = await session.Browser.GetStringAsync("/Account/Manage/Passkeys");
        await PostAsync(session, "/Account/Manage/Passkeys?handler=Add", list, expect: HttpStatusCode.Redirect, ("PasskeyCredentialJson", "{\"id\":\"" + WebEncoders.Base64UrlEncode(UnknownCredentialId) + "\"}"), ("Name", PasskeyName));
        AssertOneEvent(events, 5008, subject);

        await PostAsync(session, "/Account/Manage/FirstPasskey?handler=Add", list, expect: HttpStatusCode.OK, ("PasskeyCredentialJson", "garbage"), ("Name", PasskeyName));
        AssertOneEvent(events, 5008, subject);

        await PostAsync(session, "/Account/Manage/Passkeys?handler=Rename", list, expect: HttpStatusCode.Redirect, ("Handle", Handle(list)), ("Name", PasskeyName));
        AssertOneEvent(events, 5009, subject);

        list = await session.Browser.GetStringAsync("/Account/Manage/Passkeys");
        await PostAsync(session, "/Account/Manage/Passkeys?handler=Remove", list, expect: HttpStatusCode.Redirect, ("Handle", Handle(list)));
        AssertOneEvent(events, 5010, subject);

        // 5. The password page: a wrong current password, a new password that breaks the rules, then a good change.
        From(session, 31);
        var passwordPage = await session.Browser.GetStringAsync("/Account/Manage/Password");
        Assert.Empty(events.Take());
        await PostAsync(session, "/Account/Manage/Password", passwordPage, HttpStatusCode.OK, ("CurrentPassword", WrongPassword), ("NewPassword", NewPassword), ("ConfirmNewPassword", NewPassword));
        Assert.Equal("WrongPassword", AssertOneEvent(events, 5013, subject).Properties["reason"]);
        await PostAsync(session, "/Account/Manage/Password", passwordPage, HttpStatusCode.OK, ("CurrentPassword", "Password123!"), ("NewPassword", "weak"), ("ConfirmNewPassword", "weak"));
        Assert.Equal("InvalidInput", AssertOneEvent(events, 5013, subject).Properties["reason"]);
        await PostAsync(session, "/Account/Manage/Password", passwordPage, HttpStatusCode.Redirect, ("CurrentPassword", "Password123!"), ("NewPassword", NewPassword), ("ConfirmNewPassword", NewPassword));
        AssertOneEvent(events, 5011, subject);

        // 6. The authenticator page: show a candidate, a tampered candidate, a wrong code, then a good code.
        From(session, 32);
        var enrolment = await session.Browser.GetStringAsync("/Account/Manage/Authenticator");
        var candidateKey = ShownKey().Match(enrolment).Groups[1].Value.Trim();
        var candidate = WebUtility.HtmlDecode(CandidateField().Match(enrolment).Groups[1].Value);
        Assert.NotEmpty(candidateKey);
        Assert.Empty(events.Take());
        await PostAsync(session, "/Account/Manage/Authenticator", enrolment, HttpStatusCode.OK, ("Candidate", TamperedCandidate), ("Code", "not-a-code"));
        Assert.Equal("InvalidCandidate", AssertOneEvent(events, 5013, subject).Properties["reason"]);
        await PostAsync(session, "/Account/Manage/Authenticator", enrolment, HttpStatusCode.OK, ("Candidate", candidate), ("Code", "not-a-code"));
        Assert.Equal("WrongCode", AssertOneEvent(events, 5013, subject).Properties["reason"]);
        var confirming = TotpTestCodes.NextUnused(candidateKey);
        usedCodes.Add(confirming);
        await PostAsync(session, "/Account/Manage/Authenticator", enrolment, HttpStatusCode.Redirect, ("Candidate", candidate), ("Code", confirming));
        AssertOneEvent(events, 5012, subject);

        From(session, 33);
        await host.SeedPasskeysAsync(0, clearAuthenticator: true); // a passkey is now the only working method
        list = await session.Browser.GetStringAsync("/Account/Manage/Passkeys");
        await PostAsync(session, "/Account/Manage/Passkeys?handler=Remove", list, expect: HttpStatusCode.Redirect, ("Handle", Handle(list)));
        var refused = AssertOneEvent(events, 5013, subject);
        Assert.Equal("LastMethod", refused.Properties["reason"]);

        // The corpus: everything the host wrote or sent while the flows above ran, except page bodies.
        var corpus = new List<string>();
        foreach (var entry in capture.Entries)
        {
            corpus.Add(entry.Message);
            corpus.Add(entry.EventId.Name ?? string.Empty);
            corpus.Add(entry.Exception?.ToString() ?? string.Empty);
            corpus.AddRange(entry.Properties.Select(p => $"{p.Key}={p.Value}"));
        }

        lock (traceText)
        {
            corpus.AddRange(traceText);
        }

        corpus.AddRange(headers.All());
        Assert.True(capture.Entries.Count > 20, "The census must not be vacuous: the flows above write log records.");
        Assert.NotEmpty(headers.All());

        var sentinels = new (string Name, string[] Forms)[]
        {
            ("seeded credential id", Forms(SessionProbeHost.SeededCredentialId(1))),
            ("second seeded credential id", Forms(SessionProbeHost.SeededCredentialId(2))),
            ("unknown credential id", Forms(UnknownCredentialId)),
            ("authenticator key", Forms(authenticatorKey)),
            ("passkey name", Forms(PasskeyName)),
            ("unknown username", Forms(UnknownUsername)),
            ("owner username", Forms("testowner")),
            ("password", Forms("Password123!")),
            ("wrong password", Forms(WrongPassword)),
            ("new password", Forms(NewPassword)),
            ("candidate authenticator key", Forms(candidateKey)),
            ("protected candidate field", [candidate]),
        };
        foreach (var (name, forms) in sentinels)
        {
            foreach (var form in forms)
            {
                var leaks = corpus.Where(line => line.Contains(form, StringComparison.Ordinal)).Take(3).ToArray();
                Assert.True(leaks.Length == 0, $"The {name} appears in a log record, trace attribute or response header (form '{form}'): {string.Join(" | ", leaks)}");
            }
        }

        foreach (var oneTimeCode in usedCodes)
        {
            Assert.DoesNotContain(corpus, line => Regex.IsMatch(line, $@"(?<!\d){Regex.Escape(oneTimeCode)}(?!\d)"));
        }
    }

    private static string[] Forms(byte[] bytes) =>
    [
        Convert.ToBase64String(bytes),
        WebEncoders.Base64UrlEncode(bytes),
        Convert.ToHexString(bytes),
        Convert.ToHexString(bytes).ToLowerInvariant(),
    ];

    private static string[] Forms(string text) => [text, .. Forms(Encoding.UTF8.GetBytes(text))];

    private static string Handle(string page) => WebUtility.HtmlDecode(HandleField().Match(page).Groups[1].Value);

    private static SecurityEventRecord AssertOneEvent(EventCursor events, int id, string subject)
    {
        var taken = Assert.Single(events.Take());
        Assert.Equal(id, taken.Id);
        Assert.Equal(subject, taken.Properties["subject"]);
        return taken;
    }

    /// <summary>Moves a signed-in browser to another address, which is a new limiter window.</summary>
    private static void From(SignedInSession session, int address)
    {
        session.Browser.DefaultRequestHeaders.Remove("X-Test-Remote-Address");
        session.Browser.DefaultRequestHeaders.Add("X-Test-Remote-Address", $"198.51.100.{address}");
    }

    /// <summary>A browser that names its own address, so the 10-per-minute limiter of one address never decides the outcome of this census.</summary>
    private static HttpClient Browser(SessionProbeHost host, int address)
    {
        var client = new HttpClient(new HttpClientHandler { CookieContainer = new CookieContainer(), AllowAutoRedirect = false }) { BaseAddress = host.Client.BaseAddress };
        client.DefaultRequestHeaders.Add("X-Test-Remote-Address", $"198.51.100.{address}");
        return client;
    }

    private static async Task PostLoginAsync(HttpClient browser, string page, string username, string password)
    {
        using var response = await browser.PostAsync("/Account/Login", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["__RequestVerificationToken"] = AntiForgery().Match(page).Groups[1].Value,
            ["ReturnUrl"] = "/",
            ["RequiresTwoFactor"] = "false",
            ["Input.Username"] = username,
            ["Input.Password"] = password,
        }));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    private static async Task<string> PostPasskeyAsync(HttpClient browser, string page, byte[] credentialId)
    {
        var credential = JsonSerializer.Serialize(new
        {
            id = WebEncoders.Base64UrlEncode(credentialId),
            rawId = WebEncoders.Base64UrlEncode(credentialId),
            type = "public-key",
            response = new { clientDataJSON = "e30", authenticatorData = "AAAA", signature = "AAAA" },
        });
        using var response = await browser.PostAsync("/Account/Login?handler=Passkey", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["__RequestVerificationToken"] = AntiForgery().Match(page).Groups[1].Value,
            ["PasskeyCredentialJson"] = credential,
            ["ReturnUrl"] = "/",
        }));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return await response.Content.ReadAsStringAsync();
    }

    private static async Task PostAsync(SignedInSession session, string path, string pageWithToken, HttpStatusCode expect, params (string Name, string Value)[] fields)
    {
        var form = new List<KeyValuePair<string, string>> { new("__RequestVerificationToken", AntiForgery().Match(pageWithToken).Groups[1].Value) };
        form.AddRange(fields.Select(f => new KeyValuePair<string, string>(f.Name, f.Value)));
        using var response = await session.Browser.PostAsync(path, new FormUrlEncodedContent(form));
        Assert.Equal(expect, response.StatusCode);
    }

    /// <summary>Hands out the security events raised since the last call, so each step asserts only its own outcome.</summary>
    private sealed class EventCursor(EventSink sink)
    {
        private int _taken;

        public SecurityEventRecord[] Take()
        {
            var all = sink.Events;
            var fresh = all.Skip(_taken).ToArray();
            _taken = all.Count;
            return fresh;
        }
    }

    private sealed class HeaderCapture
    {
        private readonly object _gate = new();
        private readonly List<string> _lines = [];

        public void Add(IHeaderDictionary headers)
        {
            lock (_gate)
            {
                _lines.AddRange(headers.Select(header => $"{header.Key}: {header.Value}"));
            }
        }

        public IReadOnlyList<string> All()
        {
            lock (_gate)
            {
                return [.. _lines];
            }
        }
    }

    private sealed class HeaderCaptureFilter(HeaderCapture capture) : IStartupFilter
    {
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            app.Use((context, nextMiddleware) =>
            {
                context.Response.OnStarting(() =>
                {
                    capture.Add(context.Response.Headers);
                    return Task.CompletedTask;
                });
                return nextMiddleware();
            });
            next(app);
        };
    }
}
