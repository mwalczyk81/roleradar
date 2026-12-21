using System.Reflection;
using Microsoft.Extensions.Logging;
using Xunit;

namespace RoleRadar.Tests.Unit.Observability;

/// <summary>
/// Feature 016 (research R10, T006). Every <c>[LoggerMessage]</c> in the repository's own assemblies keeps its event id to one
/// name: the same id with the same name is allowed (5002 is declared twice on purpose, with and without a subject), the same id
/// with a different name is a collision.
/// </summary>
public sealed class EventIdUniquenessTests
{
    [Fact]
    public void EveryLoggerMessageInSrc_KeepsOneNamePerEventId()
    {
        var declared = RepositoryAssemblies()
            .SelectMany(assembly => assembly.GetTypes())
            .SelectMany(type => type.GetMethods(BindingFlags.Static | BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
            .Select(method => (Method: method, Attribute: method.GetCustomAttribute<LoggerMessageAttribute>()))
            .Where(pair => pair.Attribute is not null && pair.Attribute.EventId > 0)
            .Select(pair => (Id: pair.Attribute!.EventId, Name: pair.Attribute.EventName ?? pair.Method.Name, Where: $"{pair.Method.DeclaringType?.FullName}.{pair.Method.Name}"))
            .ToList();

        Assert.NotEmpty(declared);
        Assert.Empty(FindCollisions(declared));
    }

    [Fact]
    public void TheCheckItself_DetectsARepeatedIdWithADifferentName()
    {
        var collisions = FindCollisions(
        [
            (5002, "SignInFailed", "A.SignInFailed"),
            (5002, "SignInFailed", "B.SignInFailed"),
            (5020, "One", "A.One"),
            (5020, "Two", "B.Two"),
        ]);

        var only = Assert.Single(collisions);
        Assert.Contains("5020", only, StringComparison.Ordinal);
    }

    private static List<string> FindCollisions(IEnumerable<(int Id, string Name, string Where)> declared) =>
        declared
            .GroupBy(item => item.Id)
            .Where(group => group.Select(item => item.Name).Distinct(StringComparer.Ordinal).Count() > 1)
            .Select(group => $"Event id {group.Key} is used with different names: " +
                string.Join("; ", group.Select(item => $"{item.Name} ({item.Where})")))
            .ToList();

    private static IEnumerable<Assembly> RepositoryAssemblies() =>
    [
        typeof(RoleRadar.Observability.SecurityEvents).Assembly,
        typeof(RoleRadar.Identity.Program).Assembly,
        typeof(RoleRadar.Cli.Program).Assembly,
        typeof(RoleRadar.Infrastructure.Backup.BackupOptions).Assembly,
        typeof(RoleRadar.Application.Abstractions.IRequestContext).Assembly,
        typeof(RoleRadar.Api.Program).Assembly,
    ];
}
