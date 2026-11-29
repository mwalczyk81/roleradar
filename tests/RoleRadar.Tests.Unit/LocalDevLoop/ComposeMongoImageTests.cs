using RoleRadar.AppHost;
using Xunit;

namespace RoleRadar.Tests.Unit.LocalDevLoop;

/// <summary>
/// ADR 0040: the AppHost takes its Mongo tag from <c>deploy/docker-compose.yml</c>. The reader must pick the
/// <c>mongo</c> service's image and refuse anything it cannot pass on as a plain tag. No tag here is the real one, so a
/// Dependabot bump of the compose file never needs an edit to these tests.
/// </summary>
public sealed class ComposeMongoImageTests
{
    private static string Compose(string mongoImageLine) =>
        $"""
        x-logging: &default-logging
          driver: json-file
        services:
          seed:
            image: mongo:1.1.1
          mongo:
            {mongoImageLine}
            logging: *default-logging
        """;

    [Theory]
    [InlineData("image: mongo:2.3.4")]
    [InlineData("image: \"mongo:2.3.4\"")]
    [InlineData("image: 'mongo:2.3.4' # a comment")]
    public void TheTag_IsTheMongoServicesImageTag(string line)
    {
        Assert.Equal("2.3.4", ComposeMongoImage.ParseTag(Compose(line)));
    }

    [Theory]
    [InlineData("restart: always")]
    [InlineData("image: mongo")]
    [InlineData("image: \"mongo:\"")]
    [InlineData("image: other/mongo:2.3.4")]
    [InlineData("image: mongo:2.3.4@sha256:0000000000000000000000000000000000000000000000000000000000000000")]
    [InlineData("image: mongo:${MONGO_TAG}")]
    public void AnImageThatIsNotAPlainMongoTag_IsRefused(string line)
    {
        var error = Assert.Throws<InvalidOperationException>(() => ComposeMongoImage.ParseTag(Compose(line)));

        Assert.Contains("services.mongo.image", error.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("")]
    [InlineData("volumes: {}")]
    [InlineData("services: {}")]
    [InlineData("- mongo:2.3.4")]
    public void ADocumentWithoutAMongoService_IsRefused(string yaml)
    {
        Assert.Throws<InvalidOperationException>(() => ComposeMongoImage.ParseTag(yaml));
    }

    [Fact]
    public void TheRepositoryComposeFile_IsReadable()
    {
        var composeFile = Path.Combine(RepositoryRoot(), "deploy", "docker-compose.yml");

        var tag = ComposeMongoImage.ReadTag(composeFile);

        Assert.Contains($"image: mongo:{tag}", File.ReadAllText(composeFile), StringComparison.Ordinal);
    }

    private static string RepositoryRoot()
    {
        var current = new DirectoryInfo(AppContext.BaseDirectory);
        while (current is not null && !File.Exists(Path.Combine(current.FullName, "RoleRadar.sln")))
        {
            current = current.Parent;
        }

        return current?.FullName ?? throw new DirectoryNotFoundException("Could not locate repository root.");
    }
}
