using System.Xml.Linq;
using Xunit;

namespace EasyGet.Tests;

public class ProjectDependencyTests
{
    [Fact]
    public void AllProjectPackageReferencesUsePinnedVersions()
    {
        var projects = Directory.EnumerateFiles(TestRepositoryPaths.GetRootPath("src"), "*.csproj", SearchOption.AllDirectories)
            .Concat(Directory.EnumerateFiles(TestRepositoryPaths.GetRootPath(Path.Combine("agent", "src")), "*.csproj", SearchOption.AllDirectories))
            .Append(TestRepositoryPaths.GetRootPath("EasyGet.csproj"))
            .Append(TestRepositoryPaths.GetRootPath(Path.Combine("EasyGet.Tests", "EasyGet.Tests.csproj")));
        var packageVersions = projects
            .SelectMany(path => XDocument.Load(path).Descendants("PackageReference"))
            .Select(package => (
                Name: package.Attribute("Include")?.Value ?? "",
                Version: package.Attribute("Version")?.Value ?? ""))
            .Where(package => !string.IsNullOrWhiteSpace(package.Name))
            .ToList();

        Assert.NotEmpty(packageVersions);
        Assert.All(packageVersions, package =>
        {
            Assert.False(
                package.Version.Contains('*', StringComparison.Ordinal),
                $"{package.Name} should use a pinned version instead of {package.Version}.");
            Assert.Matches(@"^\d+(?:\.\d+){2,3}$", package.Version);
        });
    }

}
