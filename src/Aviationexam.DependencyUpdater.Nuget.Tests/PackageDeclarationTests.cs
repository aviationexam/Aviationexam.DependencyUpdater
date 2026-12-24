using Aviationexam.DependencyUpdater.Common;
using Aviationexam.DependencyUpdater.Nuget.Helpers;
using Aviationexam.DependencyUpdater.Nuget.Models;
using Aviationexam.DependencyUpdater.Nuget.Parsers;
using Aviationexam.DependencyUpdater.Nuget.Tests.Infrastructure;
using Aviationexam.DependencyUpdater.Nuget.Writers;
using Microsoft.Extensions.Logging.Abstractions;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Xunit;

namespace Aviationexam.DependencyUpdater.Nuget.Tests;

/// <summary>
/// Verifies that an update is written to the element it was parsed from.
/// </summary>
public sealed class PackageDeclarationTests
{
    private const string FileName = "Directory.Packages.props";

    [Theory]
    [InlineData("'$(MSBuildProjectName)' != 'Legacy'", "'$(MSBuildProjectName)' == 'Legacy'")]
    [InlineData("'$(TargetFramework)' == 'net8.0'", "'$(TargetFramework)' != 'net8.0'")]
    [InlineData("'$(TargetFramework)' == 'net10.0'", "'$(TargetFramework)' == 'net8.0'")]
    public async Task Update_ChangesOnlyItsOwnDeclaration(string firstCondition, string secondCondition)
    {
        // Arrange
        var fileSystem = new InMemoryFileSystem { [FileName] = Props(firstCondition, "10.0.0", secondCondition, "8.0.0") };
        var dependency = Parse(fileSystem).Last();

        // Act
        var result = await WriteAsync(fileSystem, dependency, "8.0.6");

        // Assert
        Assert.Equal(ESetVersion.VersionSet, result);
        Assert.Equal(Props(firstCondition, "10.0.0", secondCondition, "8.0.6"), fileSystem[FileName]);
    }

    [Fact]
    public async Task Update_OnBranchWithEarlierUpdate_ChangesTheSameDeclaration()
    {
        // Arrange
        const string first = "'$(TargetFramework)' == 'net10.0'";
        const string second = "'$(TargetFramework)' == 'net8.0'";
        var fileSystem = new InMemoryFileSystem { [FileName] = Props(first, "10.0.0", second, "8.0.0") };
        var dependency = Parse(fileSystem).Last();
        fileSystem[FileName] = Props(first, "10.0.0", second, "8.0.5");

        // Act
        await WriteAsync(fileSystem, dependency, "8.0.6");

        // Assert
        Assert.Equal(Props(first, "10.0.0", second, "8.0.6"), fileSystem[FileName]);
    }

    private static string Props(string firstCondition, string firstVersion, string secondCondition, string secondVersion) =>
        $"""
         <Project>
           <ItemGroup Condition="{firstCondition}">
             <PackageVersion Include="A" Version="{firstVersion}" />
           </ItemGroup>
           <ItemGroup Condition="{secondCondition}">
             <PackageVersion Include="A" Version="{secondVersion}" />
           </ItemGroup>
         </Project>
         """.ReplaceLineEndings("\n");

    private static IEnumerable<NugetDependency> Parse(InMemoryFileSystem fileSystem) => new NugetDirectoryPackagesPropsParser(
        fileSystem,
        NullLogger<NugetDirectoryPackagesPropsParser>.Instance,
        new ConditionalTargetFrameworkResolver(NullLogger<ConditionalTargetFrameworkResolver>.Instance)
    ).Parse(
        InMemoryFileSystem.RepositoryPath,
        new NugetFile(FileName, ENugetFileType.DirectoryPackagesProps),
        new Dictionary<string, IReadOnlyCollection<NugetTargetFramework>>(),
        [new NugetTargetFramework("net8.0"), new NugetTargetFramework("net10.0")]
    );

    private static Task<ESetVersion> WriteAsync(
        InMemoryFileSystem fileSystem, NugetDependency dependency, string version
    ) => new NugetDirectoryPackagesPropsVersionWriter(fileSystem).TrySetVersionAsync(
        new NugetUpdateCandidate(
            dependency,
            new PossiblePackageVersion(
                new PackageVersionWithDependencySets(InMemoryPackageFeed.Version(version))
                {
                    DependencySets = new Dictionary<EPackageSource, IReadOnlyCollection<DependencySet>>(),
                },
                []
            )
        ),
        $"{InMemoryFileSystem.RepositoryPath}/{FileName}",
        new Dictionary<string, IDictionary<string, PackageVersion>>(),
        TestContext.Current.CancellationToken
    );
}
