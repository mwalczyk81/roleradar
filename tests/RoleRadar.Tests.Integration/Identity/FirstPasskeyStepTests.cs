using System.Net;
using Xunit;

namespace RoleRadar.Tests.Integration.Identity;

/// <summary>
/// Feature 016 (research R9). The sign-in helper of the tests that sign in over plain HTTP says plainly when the auth rate limit refused a
/// page, so a lane that runs out of permits is not read as a broken page. It does not retry and does not wait out the window. No server
/// and no container: a handler answers the requests.
/// </summary>
[Trait("Lane", "default")]
public sealed class FirstPasskeyStepTests
{
    private const string Step = "/Account/Manage/FirstPasskey?returnUrl=%2F";

    [Fact]
    public async Task ARefusedOneTimeCode_FailsAsRateLimited()
    {
        using var client = Client(_ => new HttpResponseMessage(HttpStatusCode.OK));
        using var refused = new HttpResponseMessage(HttpStatusCode.TooManyRequests);

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => FirstPasskeyStep.ContinueAfterSignInAsync(client, refused));

        Assert.Contains("rate limited (429)", error.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("GET")]
    [InlineData("POST")]
    public async Task ARefusedPageOfTheStep_FailsAsRateLimited(string refusedMethod)
    {
        var requests = 0;
        using var client = Client(request =>
        {
            requests++;
            return request.Method.Method == refusedMethod
                ? new HttpResponseMessage(HttpStatusCode.TooManyRequests)
                : new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("<input name=\"__RequestVerificationToken\" value=\"t\" />") };
        });
        using var redirect = new HttpResponseMessage(HttpStatusCode.Redirect);
        redirect.Headers.Location = new Uri(Step, UriKind.Relative);

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => FirstPasskeyStep.ContinueAfterSignInAsync(client, redirect));

        Assert.Contains("rate limited (429)", error.Message, StringComparison.Ordinal);
        Assert.Equal(refusedMethod == "GET" ? 1 : 2, requests); // no retry
    }

    private static HttpClient Client(Func<HttpRequestMessage, HttpResponseMessage> answer) =>
        new(new Handler(answer)) { BaseAddress = new Uri("http://identity.fictional.invalid") };

    private sealed class Handler(Func<HttpRequestMessage, HttpResponseMessage> answer) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(answer(request));
    }
}
