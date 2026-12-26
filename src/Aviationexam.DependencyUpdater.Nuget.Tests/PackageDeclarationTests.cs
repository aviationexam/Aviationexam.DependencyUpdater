using Aviationexam.DependencyUpdater.Common;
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
    [InlineData(PropsFile, "PackageVersion")]
    [InlineData(ProjectFile, "PackageReference")]
    public async Task Update_SingleUnconditionalDeclaration_ChangesVersion(string fileName, string element)
    {
        // Arrange
        string Xml(string version) => $"""<Project><ItemGroup><{element} Include="A" Version="{version}" /></ItemGroup></Project>""";
        var fileSystem = new InMemoryFileSystem { [fileName] = Xml("8.0.0") };
        var dependency = Assert.Single(Parse(fileSystem, fileName));

        // Act
        var result = await WriteAsync(fileSystem, dependency, Package("A", 8, 0, 6), TestContext.Current.CancellationToken);

        // Assert
        Assert.Equal(ESetVersion.VersionSet, result);
        Assert.Equal(Xml("8.0.6"), fileSystem[fileName]);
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
        fileSystem[fileName] = Content(fileName, Net10Condition, "10.0.0", Net8Condition, "8.0.5-preview.1");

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
                new Dictionary<string, IReadOnlyCollection<NugetTargetFramework>>(),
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
