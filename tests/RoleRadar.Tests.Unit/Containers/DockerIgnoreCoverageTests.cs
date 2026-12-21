using System.Text;
using System.Text.RegularExpressions;
using Xunit;

namespace RoleRadar.Tests.Unit.Containers;

/// <summary>
/// The repository's <c>.dockerignore</c> is deny-by-default (<c>**</c> followed by allow-list entries).
/// A source file type that is not on the allow-list is silently dropped from the build context, which
/// is exactly how the Identity image once shipped without its compiled Razor login page.
/// These tests evaluate the real <c>.dockerignore</c> against the real files under <c>src/</c> so that
/// any future change that drops a build input (for example removing <c>!src/**/*.cshtml</c>) fails fast,
/// without needing a Docker daemon.
/// </summary>
public sealed class DockerIgnoreCoverageTests
{
    // Extensions that are compile inputs for the shipped images. If one is excluded from the
    // build context, the image either fails to build or (worse for Razor) builds without the UI.
    private static readonly string[] BuildInputExtensions = [".cs", ".csproj", ".cshtml", ".razor", ".css", ".js"];

    [Fact]
    public void DockerIgnore_AllowsEveryBuildInputUnderSrc()
    {
        // Covers: every compile input under src/ (including Razor pages) survives the deny-by-default
        // rules, so the Identity login page can never be dropped from the Docker build context again.
        var repoRoot = FindRepoRoot();
        var rules = ParseRules(File.ReadAllLines(Path.Combine(repoRoot, ".dockerignore")));
        var srcRoot = Path.Combine(repoRoot, "src");

        var excluded = Directory
            .EnumerateFiles(srcRoot, "*.*", SearchOption.AllDirectories)
            .Select(path => Path.GetRelativePath(repoRoot, path).Replace('\\', '/'))
            .Where(rel => !rel.Contains("/bin/", StringComparison.Ordinal) && !rel.Contains("/obj/", StringComparison.Ordinal))
            .Where(rel => BuildInputExtensions.Contains(Path.GetExtension(rel), StringComparer.OrdinalIgnoreCase))
            .Where(rel => !IsIncluded(rules, rel))
            .ToList();

        Assert.True(
            excluded.Count == 0,
            $".dockerignore excludes build inputs from the Docker context: {string.Join(", ", excluded)}");
    }

    [Fact]
    public void DockerIgnore_AllowsTheIdentityLoginPageSpecifically()
    {
        // Covers: a pinpoint guard for the regression, so a failure message names the page directly
        // and the test also proves the file exists (a renamed page cannot make the suite vacuous).
        var repoRoot = FindRepoRoot();
        const string loginPage = "src/RoleRadar.Identity/Pages/Account/Login.cshtml";
        Assert.True(File.Exists(Path.Combine(repoRoot, loginPage)), $"Expected '{loginPage}' to exist.");

        var rules = ParseRules(File.ReadAllLines(Path.Combine(repoRoot, ".dockerignore")));

        Assert.True(IsIncluded(rules, loginPage), $".dockerignore must allow '{loginPage}'.");
    }

    [Fact]
    public void Matcher_WithoutCshtmlAllowEntry_ExcludesLoginPage()
    {
        // Covers: the matcher itself. Using the real file with the allow entry removed must report the
        // page as excluded; otherwise the two tests above could never fail and would give false comfort.
        var repoRoot = FindRepoRoot();
        var lines = File.ReadAllLines(Path.Combine(repoRoot, ".dockerignore"))
            .Where(l => !l.Trim().Equals("!src/**/*.cshtml", StringComparison.Ordinal))
            .ToArray();
        var rules = ParseRules(lines);

        Assert.False(IsIncluded(rules, "src/RoleRadar.Identity/Pages/Account/Login.cshtml"));
        Assert.True(IsIncluded(rules, "src/RoleRadar.Identity/Program.cs"));
    }

    private static readonly string[] IdentityOwnedStaticAssets =
    [
        "src/RoleRadar.Identity/wwwroot/css/identity.css",
        "src/RoleRadar.Identity/wwwroot/js/theme.js",
        "src/RoleRadar.Identity/wwwroot/js/passkeys.js", // feature 016: the one new script (ADR 0034 ignore-file defect cannot recur)
    ];

    [Fact]
    public void DockerIgnore_AllowsTheIdentityOwnedStylesheetAndThemeScript()
    {
        // Covers: a pinpoint guard for the sign-in page assets (009 US4). Without these two files the Identity image
        // builds and reports healthy but serves an unstyled sign-in page, the same silent failure *.cshtml once had.
        var repoRoot = FindRepoRoot();
        var rules = ParseRules(File.ReadAllLines(Path.Combine(repoRoot, ".dockerignore")));

        foreach (var asset in IdentityOwnedStaticAssets)
        {
            Assert.True(File.Exists(Path.Combine(repoRoot, asset)), $"Expected '{asset}' to exist.");
            Assert.True(IsIncluded(rules, asset), $".dockerignore must allow '{asset}'.");
        }
    }

    [Fact]
    public void Matcher_WithoutWwwrootAllowEntry_ExcludesTheIdentityOwnedAssets()
    {
        // Covers: the matcher for the new entry. With the allow line removed both files must read as excluded;
        // otherwise the pinpoint test above could never fail.
        var repoRoot = FindRepoRoot();
        var lines = File.ReadAllLines(Path.Combine(repoRoot, ".dockerignore"))
            .Where(l => !l.Trim().Equals("!src/RoleRadar.Identity/wwwroot/**", StringComparison.Ordinal))
            .ToArray();
        var rules = ParseRules(lines);

        foreach (var asset in IdentityOwnedStaticAssets)
        {
            Assert.False(IsIncluded(rules, asset), $"'{asset}' must be excluded when the wwwroot allow entry is absent.");
        }

        Assert.True(IsIncluded(rules, "src/RoleRadar.Identity/Program.cs"));
    }

    private static readonly string[] WebBuildInputExtensions = [".ts", ".tsx", ".jsx", ".json", ".css", ".woff2"];

    [Fact]
    public void DockerIgnore_AllowsEveryWebBuildInputUnderWeb()
    {
        var repoRoot = FindRepoRoot();
        var rules = ParseRules(File.ReadAllLines(Path.Combine(repoRoot, ".dockerignore")));
        var webRoot = Path.Combine(repoRoot, "web");

        if (!Directory.Exists(webRoot))
        {
            return;
        }

        var excluded = Directory
            .EnumerateFiles(webRoot, "*.*", SearchOption.AllDirectories)
            .Select(path => Path.GetRelativePath(repoRoot, path).Replace('\\', '/'))
            .Where(rel => !rel.Contains("/node_modules/", StringComparison.Ordinal)
                       && !rel.Contains("/build/", StringComparison.Ordinal)
                       && !rel.Contains("/dist/", StringComparison.Ordinal)
                       && !rel.Contains("/.react-router/", StringComparison.Ordinal)
                       && !rel.Contains("/coverage/", StringComparison.Ordinal)
                       && !rel.Contains("/tests/", StringComparison.Ordinal))
            .Where(rel => WebBuildInputExtensions.Contains(Path.GetExtension(rel), StringComparer.OrdinalIgnoreCase))
            .Where(rel => !IsIncluded(rules, rel))
            .ToList();

        Assert.True(
            excluded.Count == 0,
            $".dockerignore excludes web build inputs from the Docker context: {string.Join(", ", excluded)}");
    }

    [Fact]
    public void DockerIgnore_AllowsRootMonorepoManifests()
    {
        var repoRoot = FindRepoRoot();
        var rules = ParseRules(File.ReadAllLines(Path.Combine(repoRoot, ".dockerignore")));

        string[] requiredFiles = ["package.json", "pnpm-lock.yaml", "pnpm-workspace.yaml", "nx.json", ".node-version"];
        foreach (var file in requiredFiles)
        {
            Assert.True(IsIncluded(rules, file), $".dockerignore must allow '{file}'.");
        }
    }

    [Fact]
    public void DockerIgnore_AllowsTheObservabilityProjectInputs()
    {
        // Covers: feature 013 (ADR 0041) added RoleRadar.Observability, referenced by every .NET host image.
        var repoRoot = FindRepoRoot();
        var rules = ParseRules(File.ReadAllLines(Path.Combine(repoRoot, ".dockerignore")));

        string[] required =
        [
            "src/RoleRadar.Observability/RoleRadar.Observability.csproj",
            "src/RoleRadar.Observability/packages.lock.json",
            "src/RoleRadar.Observability/TraceIds.cs",
        ];

        foreach (var file in required)
        {
            Assert.True(File.Exists(Path.Combine(repoRoot, file)), $"Expected '{file}' to exist.");
            Assert.True(IsIncluded(rules, file), $".dockerignore must allow '{file}'.");
        }
    }

    [Theory]
    [InlineData("Dockerfile", false)]
    [InlineData("deploy/Dockerfile.api", true)]
    [InlineData("deploy/Dockerfile.identity", true)]
    public void Dockerfiles_CopyTheObservabilityProjectBeforeRestore(string dockerfile, bool copiesSourcePerProject)
    {
        // Covers: a locked restore of any host fails unless the Observability csproj and lock file are copied
        // before `dotnet restore`; the per-project deploy Dockerfiles must also copy its source before publish.
        var repoRoot = FindRepoRoot();
        var lines = File.ReadAllLines(Path.Combine(repoRoot, dockerfile)).Select(l => l.Trim()).ToList();

        const string restoreCopy =
            "COPY src/RoleRadar.Observability/RoleRadar.Observability.csproj src/RoleRadar.Observability/packages.lock.json src/RoleRadar.Observability/";
        var firstRestore = lines.FindIndex(l => l.Contains("dotnet restore", StringComparison.Ordinal));
        var restoreCopyIndex = lines.IndexOf(restoreCopy);

        Assert.True(firstRestore >= 0, $"{dockerfile} has no 'dotnet restore' line.");
        Assert.True(
            restoreCopyIndex >= 0 && restoreCopyIndex < firstRestore,
            $"{dockerfile} must have '{restoreCopy}' before its first 'dotnet restore'.");

        if (copiesSourcePerProject)
        {
            const string sourceCopy = "COPY src/RoleRadar.Observability/ src/RoleRadar.Observability/";
            var publish = lines.FindIndex(l => l.Contains("dotnet publish", StringComparison.Ordinal));
            var sourceCopyIndex = lines.IndexOf(sourceCopy);

            Assert.True(
                sourceCopyIndex > firstRestore && sourceCopyIndex < publish,
                $"{dockerfile} must have '{sourceCopy}' between its restore and its 'dotnet publish'.");
        }
    }

    private sealed record Rule(bool Negated, Regex Pattern);

    private static List<Rule> ParseRules(IEnumerable<string> lines)
    {
        var rules = new List<Rule>();
        foreach (var raw in lines)
        {
            var line = raw.Trim();
            if (line.Length == 0 || line.StartsWith('#'))
            {
                continue;
            }

            var negated = line.StartsWith('!');
            var glob = (negated ? line[1..] : line).TrimEnd('/');
            rules.Add(new Rule(negated, new Regex("^" + GlobToRegex(glob) + "$", RegexOptions.CultureInvariant)));
        }

        return rules;
    }

    // Docker semantics: the LAST matching rule wins; a rule that matches a parent directory also
    // applies to the files beneath it; a path matched by no rule is included.
    private static bool IsIncluded(IReadOnlyList<Rule> rules, string relativePath)
    {
        var segments = relativePath.Split('/');
        var candidates = Enumerable.Range(1, segments.Length)
            .Select(count => string.Join('/', segments.Take(count)))
            .ToArray();

        var included = true;
        foreach (var rule in rules)
        {
            if (candidates.Any(candidate => rule.Pattern.IsMatch(candidate)))
            {
                included = rule.Negated;
            }
        }

        return included;
    }

    private static string GlobToRegex(string glob)
    {
        var sb = new StringBuilder();
        for (var i = 0; i < glob.Length; i++)
        {
            var c = glob[i];
            if (c == '*' && i + 1 < glob.Length && glob[i + 1] == '*')
            {
                var followedBySlash = i + 2 < glob.Length && glob[i + 2] == '/';
                sb.Append(followedBySlash ? "(?:.*/)?" : ".*");
                i += followedBySlash ? 2 : 1;
            }
            else if (c == '*')
            {
                sb.Append("[^/]*");
            }
            else if (c == '?')
            {
                sb.Append("[^/]");
            }
            else
            {
                sb.Append(Regex.Escape(c.ToString()));
            }
        }

        return sb.ToString();
    }

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "RoleRadar.sln")))
            {
                return dir.FullName;
            }

            dir = dir.Parent;
        }

        throw new InvalidOperationException("Could not locate RoleRadar.sln from test base directory.");
    }
}
