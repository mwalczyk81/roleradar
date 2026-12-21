using System.Reflection;
using Microsoft.Extensions.Logging;
using RoleRadar.Observability;
using Xunit;

namespace RoleRadar.Tests.Unit.Observability;

/// <summary>
/// Feature 016 (contracts/security-events.md, T006). The ten new security events: ids, names, levels and parameters exactly as the
/// contract has them, and no parameter that could carry a username, password, code, credential id, key, assertion, attestation,
/// passkey name or authenticator key (FR-026, FR-027). The vocabulary classes are found by name so a missing one fails here, not at
/// compile time.
/// </summary>
public sealed class PasskeySecurityEventsTests
{
    private static readonly string[] AllowedParameterNames = ["logger", "subject", "reason", "action"];

    public static TheoryData<int, string, LogLevel, string> Contract => new()
    {
        { 5005, "PasskeySignInSucceeded", LogLevel.Information, "subject" },
        { 5006, "PasskeySignInFailed", LogLevel.Warning, "subject,reason" },
        { 5007, "PasskeyAdded", LogLevel.Information, "subject" },
        { 5008, "PasskeyAddRefused", LogLevel.Warning, "subject,reason" },
        { 5009, "PasskeyRenamed", LogLevel.Information, "subject" },
        { 5010, "PasskeyRemoved", LogLevel.Information, "subject" },
        { 5011, "PasswordChanged", LogLevel.Information, "subject" },
        { 5012, "AuthenticatorReenrolled", LogLevel.Information, "subject" },
        { 5013, "CredentialChangeRefused", LogLevel.Warning, "subject,action,reason" },
        { 5014, "OwnerAccessRecovered", LogLevel.Warning, "subject" },
    };

    [Theory]
    [MemberData(nameof(Contract))]
    public void EventExists_WithTheContractIdNameLevelAndParameters(int id, string name, LogLevel level, string parameters)
    {
        var (method, attribute) = FindEvent(typeof(SecurityEvents), id);

        Assert.True(method is not null, $"Event {id} {name} is missing from SecurityEvents.");
        Assert.Equal(name, attribute!.EventName);
        Assert.Equal(level, attribute.Level);
        Assert.Equal(name, method!.Name);

        var actual = method.GetParameters().Skip(1).Select(p => p.Name).ToArray();
        Assert.Equal(parameters.Split(','), actual);
        Assert.Equal(typeof(ILogger), method.GetParameters()[0].ParameterType);
        Assert.All(method.GetParameters().Skip(1), p => Assert.Equal(typeof(string), p.ParameterType));
    }

    [Fact]
    public void FailedPasskeySignIn_HasASecondFormWithNoSubjectAtAll()
    {
        var (method, attribute) = FindEvent(typeof(UnmatchedAccountEvents), 5006);

        Assert.True(method is not null, "Event 5006 PasskeySignInFailed (no subject) is missing from UnmatchedAccountEvents.");
        Assert.Equal("PasskeySignInFailed", attribute!.EventName);
        Assert.Equal(LogLevel.Warning, attribute.Level);
        Assert.Equal(["reason"], method!.GetParameters().Skip(1).Select(p => p.Name).ToArray());
    }

    [Fact]
    public void NoSecurityEventMethodTakesAnythingButTheLoggerSubjectReasonOrAction()
    {
        var offenders = new[] { typeof(SecurityEvents), typeof(UnmatchedAccountEvents) }
            .SelectMany(type => type.GetMethods(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
            .Where(method => method.GetCustomAttribute<LoggerMessageAttribute>() is not null)
            .SelectMany(method => method.GetParameters().Select(p => (Method: method.Name, Parameter: p.Name ?? string.Empty)))
            .Where(item => !AllowedParameterNames.Contains(item.Parameter, StringComparer.Ordinal))
            .Select(item => $"{item.Method}({item.Parameter})")
            .ToList();

        Assert.Empty(offenders);
    }

    [Fact]
    public void RefusalReasons_AreTheContractVocabulary()
    {
        AssertConstants(
            "SecurityEventReasons",
            ["AssertionInvalid", "UserVerificationMissing", "LockedOut", "NotAllowed", "UnknownCredential", "Malformed",
             "LimitReached", "DeviceRefused", "InvalidName", "AttestationFailed", "PasskeysUnavailable",
             "ReauthenticationRequired", "LastMethod", "InvalidHandle", "InvalidInput", "WrongPassword", "WrongCode", "InvalidCandidate"]);
    }

    [Fact]
    public void RefusalActions_AreTheContractVocabulary()
    {
        AssertConstants(
            "SecurityEventActions",
            ["AddPasskey", "RenamePasskey", "RemovePasskey", "ChangePassword", "ReenrolAuthenticator"]);
    }

    private static void AssertConstants(string typeName, string[] expectedNames)
    {
        var type = typeof(SecurityEvents).Assembly.GetType($"RoleRadar.Observability.{typeName}");
        Assert.True(type is not null, $"RoleRadar.Observability.{typeName} is missing.");

        var constants = type!.GetFields(BindingFlags.Public | BindingFlags.Static | BindingFlags.DeclaredOnly)
            .Where(field => field.IsLiteral && field.FieldType == typeof(string))
            .ToDictionary(field => field.Name, field => (string)field.GetRawConstantValue()!, StringComparer.Ordinal);

        Assert.Equal(expectedNames.OrderBy(n => n, StringComparer.Ordinal), constants.Keys.OrderBy(n => n, StringComparer.Ordinal));
        Assert.All(constants, pair => Assert.Equal(pair.Key, pair.Value));
    }

    private static (MethodInfo? Method, LoggerMessageAttribute? Attribute) FindEvent(Type type, int id)
    {
        foreach (var method in type.GetMethods(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
        {
            var attribute = method.GetCustomAttribute<LoggerMessageAttribute>();
            if (attribute?.EventId == id)
            {
                return (method, attribute);
            }
        }

        return (null, null);
    }
}
