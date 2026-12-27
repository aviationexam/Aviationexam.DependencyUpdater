using Aviationexam.DependencyUpdater.Common;
using Aviationexam.DependencyUpdater.Nuget.Extensions;
using Aviationexam.DependencyUpdater.Nuget.Helpers;
using Aviationexam.DependencyUpdater.Nuget.Models;
using Aviationexam.DependencyUpdater.Nuget.Parsers;
using Aviationexam.DependencyUpdater.Nuget.Tests.Infrastructure;
using Aviationexam.DependencyUpdater.Nuget.Writers;
using Microsoft.Extensions.Logging.Abstractions;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Xunit;
using static Aviationexam.DependencyUpdater.Nuget.Tests.Infrastructure.TestPackages;

namespace Aviationexam.DependencyUpdater.Nuget.Tests;

/// <summary>
/// Verifies that an update is written to the element it was parsed from.
/// </summary>
public sealed class PackageDeclarationTests
{
    private const string PropsFile = "Directory.Packages.props";
    private const string ProjectFile = "Project.csproj";
    private const string Net8Condition = "'$(TargetFramework)' == 'net8.0'";
    private const string Net10Condition = "'$(TargetFramework)' == 'net10.0'";

    [Theory]
    [InlineData(PropsFile, """<PackageVersion Include="A" Version="1.0.0" />""", """<PackageVersion Update="A" Version="2.0.0" />""")]
    [InlineData(ProjectFile, """<PackageReference Include="A" Version="1.0.0" />""", """<PackageReference Update="A" Version="2.0.0" />""")]
    [InlineData(ProjectFile, """<PackageReference Include="A" />""", """<PackageReference Update="A" VersionOverride="2.0.0" />""")]
    [InlineData(ProjectFile, "", """<PackageReference Include="A" VersionOverride="2.0.0" />""")]
    public async Task Update_VersionDeclaration_WritesOnlySelectedElementAsync(string fileName, string baseElement, string element)
    {
        // Arrange
        var content = $"<Project><ItemGroup>{baseElement}{element}</ItemGroup></Project>";
        var fileSystem = new InMemoryFileSystem { [fileName] = content };
        var dependency = Parse(fileSystem, fileName).Last();

        // Act
        var result = await WriteAsync(fileSystem, dependency, Package("A", 2, 1, 0), TestContext.Current.CancellationToken);

        // Assert
        Assert.Equal(Package("A", 2, 0, 0).Version, dependency.NugetPackage.GetVersion());
        Assert.Equal(ESetVersion.VersionSet, result);
        Assert.Equal(content.Replace("2.0.0", "2.1.0"), fileSystem[fileName]);
    }

    [Theory]
    [InlineData(PropsFile, "'$(MSBuildProjectName)' != 'Legacy'", "'$(MSBuildProjectName)' == 'Legacy'")]
    [InlineData(PropsFile, "'$(TargetFramework)' == 'net8.0'", "'$(TargetFramework)' != 'net8.0'")]
    [InlineData(PropsFile, Net10Condition, Net8Condition)]
    [InlineData(ProjectFile, "'$(Configuration)' != 'Legacy'", "'$(Configuration)' == 'Legacy'")]
    [InlineData(ProjectFile, "'$(TargetFramework)' == 'net8.0'", "'$(TargetFramework)' != 'net8.0'")]
    [InlineData(ProjectFile, Net10Condition, Net8Condition)]
    public async Task Update_ChangesOnlyItsOwnDeclaration(string fileName, string firstCondition, string secondCondition)
    {
        // Arrange
        var fileSystem = new InMemoryFileSystem { [fileName] = Content(fileName, firstCondition, "10.0.0", secondCondition, "8.0.0") };
        var dependency = Parse(fileSystem, fileName).Last();

        // Act
        var result = await WriteAsync(fileSystem, dependency, Package("A", 8, 0, 6), TestContext.Current.CancellationToken);

        // Assert
        Assert.Equal(ESetVersion.VersionSet, result);
        Assert.Equal(Content(fileName, firstCondition, "10.0.0", secondCondition, "8.0.6"), fileSystem[fileName]);
    }

    [Theory]
    [InlineData(PropsFile)]
    [InlineData(ProjectFile)]
    public async Task Update_OnBranchWithEarlierUpdate_ChangesTheSameDeclaration(string fileName)
    {
        // Arrange
        var fileSystem = new InMemoryFileSystem { [fileName] = Content(fileName, Net10Condition, "10.0.0", Net8Condition, "8.0.0") };
        var dependency = Parse(fileSystem, fileName).Last();
        fileSystem[fileName] = Content(fileName, Net10Condition, "10.0.0", Net8Condition, "8.0.5");

        // Act
        await WriteAsync(fileSystem, dependency, Package("A", 8, 0, 6), TestContext.Current.CancellationToken);

        // Assert
        Assert.Equal(Content(fileName, Net10Condition, "10.0.0", Net8Condition, "8.0.6"), fileSystem[fileName]);
    }

    [Theory]
    [InlineData(PropsFile)]
    [InlineData(ProjectFile)]
    public async Task Update_OnBranchWithDifferentOrder_ChangesTheSameDeclaration(string fileName)
    {
        // Arrange
        var fileSystem = new InMemoryFileSystem { [fileName] = Content(fileName, Net10Condition, "10.0.0", Net8Condition, "8.0.0") };
        var dependency = Parse(fileSystem, fileName).Last();
        fileSystem[fileName] = Content(fileName, Net8Condition, "8.0.0", Net10Condition, "10.0.0");

        // Act
        await WriteAsync(fileSystem, dependency, Package("A", 8, 0, 6), TestContext.Current.CancellationToken);

        // Assert
        Assert.Equal(Content(fileName, Net8Condition, "8.0.6", Net10Condition, "10.0.0"), fileSystem[fileName]);
    }

    [Fact]
    public async Task Update_DeclarationIsNotOnBranch_ChangesNothing()
    {
        // Arrange
        var fileSystem = new InMemoryFileSystem { [PropsFile] = Content(PropsFile, Net10Condition, "10.0.0", Net8Condition, "8.0.0") };
        var dependency = Parse(fileSystem, PropsFile).Last();
        var branchContent = Content(PropsFile, Net10Condition, "10.0.0", "'$(TargetFramework)' == 'net9.0'", "9.0.0");
        fileSystem[PropsFile] = branchContent;

        // Act
        var result = await WriteAsync(fileSystem, dependency, Package("A", 8, 0, 6), TestContext.Current.CancellationToken);

        // Assert
        Assert.Equal(ESetVersion.VersionNotSet, result);
        Assert.Equal(branchContent, fileSystem[PropsFile]);
    }

    [Theory]
    [InlineData(PropsFile, """<PackageVersion Update="A" Version="2.0.0" />""", """<PackageVersion Include="A" Version="1.0.0" />""")]
    [InlineData(ProjectFile, """<PackageReference Include="A" VersionOverride="2.0.0" />""", """<PackageReference Include="A" Version="1.0.0" />""")]
    public async Task Update_DeclarationAttributesChangedOnBranch_ChangesNothingAsync(string fileName, string original, string replacement)
    {
        // Arrange
        var fileSystem = new InMemoryFileSystem { [fileName] = $"<Project><ItemGroup>{original}</ItemGroup></Project>" };
        var dependency = Parse(fileSystem, fileName).Single();
        var branchContent = $"<Project><ItemGroup>{replacement}</ItemGroup></Project>";
        fileSystem[fileName] = branchContent;

        // Act
        var result = await WriteAsync(fileSystem, dependency, Package("A", 2, 1, 0), TestContext.Current.CancellationToken);

        // Assert
        Assert.Equal(ESetVersion.VersionNotSet, result);
        Assert.Equal(branchContent, fileSystem[fileName]);
    }

    [Theory]
    [InlineData(PropsFile, "PackageVersion", "Include")]
    [InlineData(PropsFile, "PackageVersion", "Update")]
    [InlineData(ProjectFile, "PackageReference", "Include")]
    [InlineData(ProjectFile, "PackageReference", "Update")]
    public async Task Update_ListOfPackages_ChangesOnlyTheSelectedPackageAsync(string fileName, string element, string attribute)
    {
        // Arrange
        const string condition = """Condition="'$(Configuration)' == 'Debug'" """;
        var fileSystem = new InMemoryFileSystem
        {
            [fileName] = ItemGroup($"""<{element} {attribute}="A; b;C;a" Version="1.0.0" {condition}/>"""),
        };
        var dependencies = Parse(fileSystem, fileName).ToList();

        // Act
        var firstResult = await WriteAsync(fileSystem, dependencies[1], Package("B", 2, 0, 0), TestContext.Current.CancellationToken);
        var contentAfterFirstUpdate = fileSystem[fileName];
        var secondResult = await WriteAsync(fileSystem, dependencies[0], Package("A", 3, 0, 0), TestContext.Current.CancellationToken);

        // Assert
        Assert.Equal(["A", "b", "C"], dependencies.Select(x => x.NugetPackage.GetPackageName()));
        Assert.All(dependencies, x => Assert.Equal(Package("A", 1, 0, 0).Version, x.NugetPackage.GetVersion()));
        Assert.Equal(ESetVersion.VersionSet, firstResult);
        Assert.Equal(
            ItemGroup(
                $"""<{element} {attribute}="b" Version="2.0.0" {condition}/>""",
                $"""<{element} {attribute}="A;C" Version="1.0.0" {condition}/>"""
            ),
            contentAfterFirstUpdate
        );
        Assert.Equal(ESetVersion.VersionSet, secondResult);
        Assert.Equal(
            ItemGroup(
                $"""<{element} {attribute}="b" Version="2.0.0" {condition}/>""",
                $"""<{element} {attribute}="A" Version="3.0.0" {condition}/>""",
                $"""<{element} {attribute}="C" Version="1.0.0" {condition}/>"""
            ),
            fileSystem[fileName]
        );
    }

    [Fact]
    public async Task Update_ListOfPackagesWithSameVersion_KeepsTheListAsync()
    {
        // Arrange
        var content = ItemGroup("""<PackageReference Include="A;B" Version="1.0.0" />""");
        var fileSystem = new InMemoryFileSystem { [ProjectFile] = content };
        var dependency = Parse(fileSystem, ProjectFile).First();

        // Act
        var result = await WriteAsync(fileSystem, dependency, Package("A", 1, 0, 0), TestContext.Current.CancellationToken);

        // Assert
        Assert.Equal(ESetVersion.VersionSet, result);
        Assert.Equal(content, fileSystem[ProjectFile]);
    }

    private static string ItemGroup(
        params IReadOnlyCollection<string> elements
    ) => $"<Project>\n  <ItemGroup>\n\n{string.Concat(elements.Select(x => $"    {x}\n"))}  </ItemGroup>\n</Project>";

    private static string Content(string fileName, string firstCondition, string firstVersion, string secondCondition, string secondVersion)
    {
        var element = fileName is PropsFile ? "PackageVersion" : "PackageReference";

        return $"""
                <Project>
                  <ItemGroup Condition="{firstCondition}">
                    <{element} Include="A" Version="{firstVersion}" />
                  </ItemGroup>
                  <ItemGroup Condition="{secondCondition}">
                    <{element} Include="A" Version="{secondVersion}" />
                  </ItemGroup>
                </Project>
                """.ReplaceLineEndings("\n");
    }

    private static IEnumerable<NugetDependency> Parse(InMemoryFileSystem fileSystem, string fileName)
    {
        var conditionResolver = new ConditionalTargetFrameworkResolver(NullLogger<ConditionalTargetFrameworkResolver>.Instance);

        return fileName is PropsFile
            ? new NugetDirectoryPackagesPropsParser(fileSystem, NullLogger<NugetDirectoryPackagesPropsParser>.Instance, conditionResolver).Parse(
                InMemoryFileSystem.RepositoryPath,
                new NugetFile(fileName, ENugetFileType.DirectoryPackagesProps),
                [new NugetTargetFramework("net8.0"), new NugetTargetFramework("net10.0")]
            )
            : new NugetCsprojParser(fileSystem, NullLogger<NugetCsprojParser>.Instance, conditionResolver).Parse(
                InMemoryFileSystem.RepositoryPath,
                new NugetFile(fileName, ENugetFileType.Csproj)
            );
    }

    private static Task<ESetVersion> WriteAsync(
        InMemoryFileSystem fileSystem, NugetDependency dependency, Package package, CancellationToken cancellationToken
    )
    {
        var updateCandidate = new NugetUpdateCandidate(
            dependency,
            new PossiblePackageVersion(
                new PackageVersionWithDependencySets(package.Version)
                {
                    DependencySets = new Dictionary<EPackageSource, IReadOnlyCollection<DependencySet>>(),
                },
                []
            )
        );
        var fullPath = dependency.NugetFile.GetFullPath(InMemoryFileSystem.RepositoryPath);
        var groupPackageVersions = new Dictionary<string, IDictionary<string, PackageVersion>>();

        return dependency.NugetFile.Type is ENugetFileType.DirectoryPackagesProps
            ? new NugetDirectoryPackagesPropsVersionWriter(fileSystem).TrySetVersionAsync(updateCandidate, fullPath, groupPackageVersions, cancellationToken)
            : new NugetCsprojVersionWriter(fileSystem).TrySetVersionAsync(updateCandidate, fullPath, groupPackageVersions, cancellationToken);
    }
}
