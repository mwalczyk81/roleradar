using System.Text.RegularExpressions;
using YamlDotNet.RepresentationModel;

namespace RoleRadar.AppHost;

/// <summary>
/// The Mongo image tag of the local dev loop, read from <c>deploy/docker-compose.yml</c>: the one place that names it, so a
/// Dependabot bump of that file moves the loop too (ADR 0040). It refuses anything that is not a plain
/// <c>mongo:&lt;tag&gt;</c>, because only the tag is handed to Aspire and the rest would be silently dropped.
/// </summary>
internal static partial class ComposeMongoImage
{
    public static string ReadTag(string composeFile) => ParseTag(File.ReadAllText(composeFile));

    public static string ParseTag(string composeYaml)
    {
        var stream = new YamlStream();
        using var reader = new StringReader(composeYaml);
        stream.Load(reader);

        var root = stream.Documents.Count > 0 ? stream.Documents[0].RootNode : null;
        var image = (Child(Child(Child(root, "services"), "mongo"), "image") as YamlScalarNode)?.Value;
        var match = PlainMongoReference().Match(image ?? string.Empty);

        return match.Success
            ? match.Groups["tag"].Value
            : throw new InvalidOperationException(
                $"The compose file must set services.mongo.image to '{AppHostSettings.MongoImage}:<tag>' " +
                $"(no digest and no variable). Found: {image ?? "nothing"}.");
    }

    private static YamlNode? Child(YamlNode? node, string key) =>
        node is YamlMappingNode map && map.Children.TryGetValue(new YamlScalarNode(key), out var child) ? child : null;

    // The tag grammar is the OCI distribution specification's.
    [GeneratedRegex("^" + AppHostSettings.MongoImage + @":(?<tag>[A-Za-z0-9_][A-Za-z0-9._-]{0,127})\z")]
    private static partial Regex PlainMongoReference();
}
